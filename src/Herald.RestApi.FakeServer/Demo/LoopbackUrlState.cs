using System;
using System.Threading;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Shared state holder for the HTTP-sink loopback URL the
/// <see cref="LivePipelineHost"/> binds at startup. Decouples the
/// coordinator (which constructs new builders for runtime rebuilds) from the
/// host (which is the only component that can resolve the bound port).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a separate class.</b> The coordinator + the live host both need
/// the loopback URL, but the coordinator may construct before the host's
/// <c>StartAsync</c> runs (DI graph order is not StartAsync order). A shared
/// state singleton lets both wire against a stable surface; the coordinator
/// reads through <c>Func&lt;string&gt;</c> so the value is fetched at
/// rebuild time, not at construction time.
/// </para>
/// <para>
/// <b>Concurrency.</b> Written exactly once during host start; read once per
/// rebuild. The single <see cref="Volatile.Write(ref string?, string?)"/>
/// publication is paired with a <see cref="Volatile.Read(ref string?)"/> on
/// the read side so the publication is observed across cores.
/// </para>
/// </remarks>
internal sealed class LoopbackUrlState
{
    /// <summary>
    /// The placeholder a seeded or operator-saved HTTP sink stores in place of the
    /// runtime-bound origin. The seed is static, but the bound port is not known until
    /// Kestrel binds; the token lets the stored sink config stay honest and portable.
    /// <see cref="PipelineBootstrapToBuilder"/> replaces this token with the resolved
    /// loopback origin at build time, so the same stored value survives publish and
    /// re-resolves against the new port on restart.
    /// </summary>
    /// <remarks>
    /// The operator sees <c>{loopback}/api/logs/sse-publish</c> in the SPA, which tells
    /// the truth: the host fills in the bound origin at runtime. No hidden hardcode.
    /// </remarks>
    public const string Token = "{loopback}";

    private string? _url;

    /// <summary>
    /// Returns the loopback URL once <see cref="LivePipelineHost"/> has
    /// resolved the bound port. Throws when called before StartAsync — that
    /// would indicate a coordinator dispatched a rebuild before the host
    /// started, which the DI ordering should prevent.
    /// </summary>
    /// <summary>
    /// Returns the loopback URL, or null when <see cref="LivePipelineHost"/>
    /// skipped the build (TestServer environments with no bound addresses).
    /// Callers check for null and skip the rebuild path gracefully.
    /// </summary>
    public string? Get() => Volatile.Read(ref _url);

    /// <summary>
    /// Called once by <see cref="LivePipelineHost.StartAsync"/> after the
    /// bound port is known.
    /// </summary>
    public void Set(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        Volatile.Write(ref _url, url);
    }
}
