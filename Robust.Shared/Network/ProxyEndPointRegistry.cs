using System.Collections.Generic;
using System.Net;

namespace Robust.Shared.Network;

/// <summary>
/// Maps the transport endpoint a connection actually arrives from (for example the local UDP
/// relay used by the browser WebSocket transport) to the real client endpoint observed by the
/// server's HTTP/WebSocket front end. The game networking code consults this when exposing/logging
/// <see cref="INetChannel.RemoteEndPoint"/> so IP bans, connection logs and admin panels see the
/// browser's address rather than 127.0.0.1.
/// </summary>
public static class ProxyEndPointRegistry
{
    private static readonly object Lock = new();
    private static readonly Dictionary<IPEndPoint, IPEndPoint> Map = new();

    public static void Set(IPEndPoint transportEndPoint, IPEndPoint realEndPoint)
    {
        lock (Lock)
        {
            Map[transportEndPoint] = realEndPoint;
        }
    }

    public static void Remove(IPEndPoint transportEndPoint)
    {
        lock (Lock)
        {
            Map.Remove(transportEndPoint);
        }
    }

    public static bool TryGet(IPEndPoint transportEndPoint, out IPEndPoint realEndPoint)
    {
        lock (Lock)
        {
            return Map.TryGetValue(transportEndPoint, out realEndPoint!);
        }
    }
}
