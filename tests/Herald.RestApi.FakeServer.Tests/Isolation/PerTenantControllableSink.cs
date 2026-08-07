using System;
using System.Collections.Generic;
using System.Linq;
using Herald.RestApi.FakeServer.Demo;
using MMP.Herald;
using MMP.Herald.Events;

namespace Herald.RestApi.FakeServer.Tests.Isolation;

/// <summary>
/// A per-tenant capture sink: an <see cref="ILogger"/> the test bridges into a
/// tenant's live pipeline so it records exactly what that tenant's pipeline routed.
/// This is the load-bearing fixture for the M2 isolation chapter — every isolation
/// claim is "what landed in tenant A's sink vs tenant B's sink," and that is what
/// this sink lets a test read.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a real bridge, not a stub.</b> Wired via <c>QuickLogBuilder.WithBridge</c>
/// the sink becomes a genuine sink in the tenant's fan-out, so it sees the events the
/// real routing + drain delivered — not a hand-fed list. An event that cross-routed
/// would show up in the WRONG tenant's sink, which is precisely what M2.1 must catch.
/// </para>
/// <para>
/// <b>Thread-safe.</b> The drain dispatches from a background loop; tests read from the
/// test thread. Every access locks the same gate, and the read helpers return snapshots
/// so a test never enumerates a list the drain is mutating.
/// </para>
/// </remarks>
internal sealed class PerTenantControllableSink : ILogger, ILoggerBridge
{
    private readonly object _sync = new();
    private readonly List<LogEvent> _received = new();

    public PerTenantControllableSink(string tenant)
    {
        Tenant = tenant ?? throw new ArgumentNullException(nameof(tenant));
    }

    /// <summary>The tenant this sink belongs to — for clear assertion messages.</summary>
    public string Tenant { get; }

    /// <summary>This sink IS the bridge — it bridges itself into the tenant's fan-out.</summary>
    public ILogger AsLogger() => this;

    /// <summary>How many events this tenant's pipeline routed here.</summary>
    public int Count
    {
        get { lock (_sync) { return _received.Count; } }
    }

    /// <summary>A snapshot of every event received, in arrival order.</summary>
    public IReadOnlyList<LogEvent> Received
    {
        get { lock (_sync) { return _received.ToArray(); } }
    }

    public void Log(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        lock (_sync) { _received.Add(logEvent); }
    }

    /// <summary>Clears the capture so a test can assert on events after a specific point.</summary>
    public void Clear()
    {
        lock (_sync) { _received.Clear(); }
    }

    /// <summary>
    /// True when EVERY received event carries the demo watermark pair
    /// (<c>LicenseTier=Demo</c> + a <c>LicenseDemoSource</c>). The demo-tagging
    /// requirement is "every emitted event," so this asserts the universal, not the
    /// existential.
    /// </summary>
    public bool AllCarryDemoWatermark(string demoSource)
    {
        lock (_sync)
        {
            if (_received.Count == 0)
            {
                return false;
            }
            return _received.All(e => HasProperty(e, "LicenseTier", "Demo")
                                      && HasProperty(e, "LicenseDemoSource", demoSource));
        }
    }

    /// <summary>True when NO received event carries the demo watermark (the non-demo path).</summary>
    public bool NoneCarryDemoWatermark()
    {
        lock (_sync)
        {
            return _received.All(e => e.GetProperty("LicenseTier") is null);
        }
    }

    private static bool HasProperty(LogEvent e, string name, string expected) =>
        e.GetProperty(name) is { } prop
        && string.Equals(prop.Value?.ToString(), expected, StringComparison.Ordinal);
}
