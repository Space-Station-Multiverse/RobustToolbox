using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Robust.Server.ServerStatus;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;

namespace Robust.Server.Network.Transfer;

/// <summary>
/// Additive WebSocket game-channel endpoint (web client networking).
///
/// The browser cannot open the engine's raw UDP (Lidgren) game socket, so the game channel must
/// ride over WebSocket. This endpoint is the server half of that pipe: it accepts a browser's
/// WebSocket at <see cref="GameApiUrl"/> (default <c>/api/game</c>) and transparently relays UDP
/// datagrams to/from the real game server socket on the same host (<c>net.port</c>).
///
/// The web client runs the real NetManager/Lidgren in the browser (only its socket is shimmed to
/// the WebSocket), so the full game protocol — handshake, encryption, messages, game states — is
/// spoken unchanged: the game server sees a completely normal UDP client from this relay right up
/// until the relay's source address. This is what makes the port playable without reimplementing
/// any protocol.
/// </summary>
internal static class ServerGameWebSocket
{
    public const string GameApiUrl = "/api/game";

    private static ISawmill _sawmill = default!;
    private static int _gamePort = 1212;
    private static bool _trustXRealIp;
    private static INetManager? _netManager;

    /// <summary>Raised when a game client connects (transport integration point).</summary>
    public static event Action? ClientConnected;

    /// <summary>Raised per received binary frame from the browser (transport integration point).</summary>
    public static event Action<byte[]>? OnClientMessage;

    /// <summary>Raised when a game client disconnects (transport integration point).</summary>
    public static event Action? ClientDisconnected;

    /// <summary>Registers the handler on a StatusHost. Call from server startup (see ServerTransferManager.Initialize).
    /// Reads configuration on the server thread (the WS handler runs on a pool thread with no IoC context).</summary>
    public static void Register(IStatusHost statusHost, ISawmill sawmill, INetManager? netManager = null)
    {
        _sawmill = sawmill;
        _netManager = netManager;
        try
        {
            var cfg = IoCManager.Resolve<IConfigurationManager>();
            _gamePort = cfg.GetCVar(Robust.Shared.CVars.NetPort);
            _trustXRealIp = cfg.GetCVar(Robust.Shared.CVars.NetTrustXRealIp);
        }
        catch
        {
            _gamePort = 1212;
            _trustXRealIp = false;
        }

        statusHost.AddHandler(GameHandleRequest);
    }

    private static async Task<bool> GameHandleRequest(IStatusHandlerContext context)
    {
        if (context.Url.AbsolutePath != GameApiUrl)
            return false;

        if (!context.IsWebSocketRequest)
        {
            _sawmill.Verbose("game WS request failed: not a websocket request");
            await context.RespondErrorAsync(HttpStatusCode.BadRequest);
            return true;
        }

        WebSocket socket;
        try
        {
            socket = await context.AcceptWebSocketAsync();
        }
        catch (Exception e)
        {
            _sawmill.Warning($"game WS accept failed: {e.Message}");
            return true;
        }

        // Relay: browser WS <-> real game UDP on this host.
        // Bind the relay socket explicitly to IPv4 loopback (deterministic, no dual-stack ambiguity):
        // the game server's replies to this relay come back on this exact socket. Use connectionless
        // send/receive (no Connect) so the relay forwards whatever arrives from the game port.
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var gameEpoch = new IPEndPoint(IPAddress.Loopback, _gamePort);
        var relayEndPoint = (IPEndPoint)udp.Client.LocalEndPoint!;
        udp.Client.ReceiveBufferSize = 1 << 20;
        udp.Client.SendBufferSize = 1 << 20;

        // The game server only sees the relay's loopback UDP endpoint. Register the real browser
        // endpoint here so NetChannel/connection logs/bans expose the client, not 127.0.0.1.
        var clientEndPoint = GetClientEndPoint(context);
        ProxyEndPointRegistry.Set(relayEndPoint, clientEndPoint);

        _sawmill.Debug($"Game WebSocket client connected, relaying to UDP {gameEpoch} (relay endpoint {relayEndPoint}, client {clientEndPoint})");
        ClientConnected?.Invoke();

        using var cts = new CancellationTokenSource();

        var relayToWs = Task.Run(async () =>
        {
            var buf = new byte[1024 * 64];
            try
            {
                // Per-frame relay logging is Verbose (not Debug): at the default info/debug sawmill
                // levels this hot loop would otherwise spam one line per game-state datagram.
                while (!cts.IsCancellationRequested)
                {
                    var result = await udp.ReceiveAsync(cts.Token);
                    if (result.Buffer.Length == 0)
                        continue;

                    // Only relay datagrams that actually come from the game server.
                    if (!Equals(result.RemoteEndPoint, gameEpoch))
                        continue;

                    _sawmill.Verbose($"udp->ws frame {result.Buffer.Length} bytes: {Convert.ToHexString(result.Buffer, 0, Math.Min(32, result.Buffer.Length))}");
                    await SendAsync(socket, result.Buffer, result.Buffer.Length, cts.Token);
                }
            }
            catch
            {
                // socket closed / cancelled
            }
        }, cts.Token);

        try
        {
            var buffer = new byte[1024 * 64];
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                    break;
                }

                var size = result.Count;
                if (size == 0)
                    continue;

                var frame = new byte[size];
                Array.Copy(buffer, frame, size);
                OnClientMessage?.Invoke(frame);
                // Verbose (see the note above): one greeting frame per connected client is fine, but a
                // full round of game-state datagrams would drown the console at Debug.
                _sawmill.Verbose($"ws->udp frame {frame.Length} bytes: {Convert.ToHexString(frame, 0, Math.Min(64, frame.Length))}");
                await udp.SendAsync(frame, frame.Length, gameEpoch);
            }
        }
        catch (Exception e)
        {
            _sawmill.Debug($"game WS ended: {e.Message}");
        }
            finally
            {
                cts.Cancel();
                try
                {
                    await relayToWs;
                }
                catch
                {
                    // ignore
                }

                ProxyEndPointRegistry.Remove(relayEndPoint);
                // Actively drop the game connection for this browser: the browser is gone (or its
                // WebSocket is gone), so leaving the NetChannel open just keeps a ghost player
                // "InGame" until Lidgren's (hopefully sane) net timeout. Find the channel that
                // belongs to this relay's client and disconnect it.
                DisconnectClientChannel(clientEndPoint);
                ClientDisconnected?.Invoke();
                socket.Dispose();
            }

        return true;
    }

    private static void DisconnectClientChannel(IPEndPoint clientEndPoint)
    {
        if (_netManager is not IServerNetManager serverNet)
            return;

        try
        {
            // Snapshot the channel list. The relay runs on a status-host pool thread while the game
            // server mutates its channel table on the main thread, so guard against a concurrent
            // modification; a miss is fine because Lidgren's net timeout is the backstop.
            var match = default(INetChannel);
            foreach (var channel in serverNet.Channels)
            {
                if (Equals(channel.RemoteEndPoint, clientEndPoint))
                {
                    match = channel;
                    break;
                }
            }

            if (match != null)
            {
                _sawmill.Debug($"Game WebSocket client {clientEndPoint} closed; disconnecting its game channel {match}.");
                serverNet.DisconnectChannel(match, "WebSocket closed");
            }
        }
        catch (Exception e)
        {
            _sawmill.Debug($"Failed to disconnect game channel for closed WebSocket client {clientEndPoint}: {e.Message}");
        }
    }

    private static IPEndPoint GetClientEndPoint(IStatusHandlerContext context)
    {
        var remote = context.RemoteEndPoint;

        // Trust a forwarded X-Real-IP whenever the request came from a reverse proxy on this host
        // (loopback). A real remote browser can never fake a loopback source, so a local proxy's
        // X-Real-IP is always trustworthy; this is what lets a same-box Tools/serve.py proxy present
        // the browser's actual address instead of 127.0.0.1. net.trust_x_real_ip still gates trust
        // for NON-loopback (remote proxy / direct) connections.
        var trustHeader = _trustXRealIp || IPAddress.IsLoopback(remote.Address);
        if (!trustHeader)
            return remote;

        if (!context.RequestHeaders.TryGetValue("X-Real-IP", out var values))
            return remote;

        var text = values.ToString();
        var comma = text.IndexOf(',');
        if (comma >= 0)
            text = text[..comma];

        return IPAddress.TryParse(text.Trim(), out var address)
            ? new IPEndPoint(address, remote.Port)
            : remote;
    }

    private static async Task SendAsync(WebSocket socket, byte[] data, int length, CancellationToken token)
    {
        if (socket.State != WebSocketState.Open)
            return;

        if (length == data.Length)
        {
            await socket.SendAsync(data, WebSocketMessageType.Binary, endOfMessage: true, token);
        }
        else
        {
            await socket.SendAsync(data.AsMemory(0, length), WebSocketMessageType.Binary, endOfMessage: true, token);
        }
    }
}
