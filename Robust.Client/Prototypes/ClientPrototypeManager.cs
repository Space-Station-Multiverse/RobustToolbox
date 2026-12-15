using System;
using System.Collections.Generic;
using System.Diagnostics;
using Robust.Client.Timing;
using Robust.Shared.IoC;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Robust.Client.Prototypes
{
    public sealed partial class ClientPrototypeManager : PrototypeManager
    {
        [Dependency] private INetManager _netManager = default!;
#if TOOLS
        [Dependency] private IClientGameTiming _timing = default!;
#endif
        [Dependency] private IGameControllerInternal _controller = default!;
        [Dependency] private IReloadManager _reload = default!;

        public override void Initialize()
        {
            base.Initialize();

            _netManager.RegisterNetMessage<MsgReloadPrototypes>(accept: NetMessageAccept.Server);

            _reload.Register("/Prototypes", "*.yml");
            _reload.OnChanged += ReloadPrototypeQueue;
        }

        public override void LoadDefaultPrototypes(Dictionary<Type, HashSet<string>>? changed = null)
        {
            // Web prototype-baking: if the content pack ships a pre-parsed "/prototypes.baked", absorb
            // it instead of parsing the prototype YAML (the slowest step of the web load, ~20s). The
            // downstream extract/merge/instantiate pipeline is unchanged, so this is safe to add and
            // upstreamable (desktop packs without the file simply parse YAML as before).
            if (changed == null)
            {
                try
                {
                    if (Resources.TryContentFileRead("/prototypes.baked", out var bakedStream))
                    {
                        using (bakedStream)
                        {
                            var buf = new byte[bakedStream.Length];
                            bakedStream.ReadExactly(buf);
                            PrototypeBaking.SetBakedData(buf);
                        }

                        System.Console.WriteLine($"[baking] loaded {PrototypeBaking.BakedDocuments?.Count ?? 0} baked prototype files");
                    }
                }
                catch (Exception e)
                {
                    System.Console.WriteLine($"[baking] failed to load baked prototypes, falling back to YAML: {e.Message}");
                    PrototypeBaking.BakedDocuments = null;
                }
            }

            LoadDirectory(new("/EnginePrototypes/"), changed: changed);
            LoadDirectory(_controller.Options.PrototypeDirectory, changed: changed);
            ResolveResults();
        }

        private void ReloadPrototypeQueue(ResPath file)
        {
            if (file.Extension != "yml")
                return;

#if TOOLS
            var sw = Stopwatch.StartNew();

            var msg = new MsgReloadPrototypes
            {
                Paths = [file]
            };
            _netManager.ClientSendMessage(msg);

            // Reloading prototypes modifies entities. This currently causes some state management debug asserts to
            // fail. To avoid this, we set `IGameTiming.ApplyingState` to true, even though this isn't really applying a
            // server state.
            using var _ = _timing.StartStateApplicationArea();
            ReloadPrototypes([file]);

            Sawmill.Info($"Reloaded prototypes in {sw.ElapsedMilliseconds} ms");
#endif
        }
    }
}
