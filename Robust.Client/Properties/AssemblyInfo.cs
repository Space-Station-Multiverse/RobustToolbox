using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Robust.UnitTesting")]
[assembly: InternalsVisibleTo("Robust.Client.WebView")]
[assembly: InternalsVisibleTo("Robust.Lite")]
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]
[assembly: InternalsVisibleTo("Robust.Benchmarks")]
[assembly: InternalsVisibleTo("Robust.Client.Tests")]
[assembly: InternalsVisibleTo("Robust.Client.IntegrationTests")]
[assembly: InternalsVisibleTo("Robust.Shared.IntegrationTests")]
// Browser (WASM) web client — an out-of-tree consumer of engine internals (implements
// IClyde/IClydeInternal and related graphics types). See WebClient/ in the content repo.
[assembly: InternalsVisibleTo("SSMV.WebClient")]

#if NET5_0_OR_GREATER
[module: SkipLocalsInit]
#endif
