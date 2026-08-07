using System;
using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Storage;
using MMP.Herald;
using MMP.Herald.Quick;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// An <see cref="ILoggerBridge"/> attaches an extra observing/destination sink to a
/// tenant's pipeline at build time. Production attaches a real named sink; the
/// isolation tests attach a per-tenant capture sink. Either way the bridge is the
/// per-tenant leaf on the shared topology.
/// </summary>
internal interface ILoggerBridge
{
    /// <summary>The <see cref="ILogger"/> to bridge into the tenant's fan-out.</summary>
    ILogger AsLogger();
}

/// <summary>
/// The W2b two-tenant proof source: brings up Company A + Company B over the SAME
/// shared bootstrap topology, each with its OWN distinct named sink leaf. The shared
/// part — levels, enrichers, strategy, fan-out — is one bootstrap literal; the
/// per-tenant part is the named sink. Distinct sink instances are projected through
/// <see cref="BootstrapSinkCodec"/> so there is no second hand-rolled literal (the
/// DemoSeeder already learned that lesson).
/// </summary>
/// <remarks>
/// Each spec carries an optional bridge sink the host attaches after the bootstrap
/// translation. The isolation tests pass a <see cref="PerTenantControllableSink"/>
/// bridge so the test reads exactly what each tenant's pipeline routed; production
/// would pass the tenant's real destination (or none, letting the named bootstrap
/// sink stand alone).
/// </remarks>
internal sealed class TwoTenantLiveSource : ILiveTenantSource
{
    private readonly IReadOnlyList<(string Tenant, string SinkName, ILoggerBridge? Bridge)> _tenants;

    public TwoTenantLiveSource(IReadOnlyList<(string Tenant, string SinkName, ILoggerBridge? Bridge)> tenants)
    {
        _tenants = tenants ?? throw new ArgumentNullException(nameof(tenants));
    }

    public IReadOnlyList<LiveTenantSpec> Resolve(string loopbackUrl)
    {
        var specs = new List<LiveTenantSpec>(_tenants.Count);
        foreach (var (tenant, sinkName, bridge) in _tenants)
        {
            // No bridge (production / HTTP path): the bootstrap carries the tenant's distinct
            // text-file sink PLUS a tenant-attributed loopback so its events show on the live
            // feed tagged with this tenant. A bridge (isolation tests) reads the capture sink
            // directly, so the loopback would just be noise — skip it there.
            var withLoopback = bridge is null;
            var bootstrap = SharedBootstrapWithNamedSink(sinkName, HeraldTenant.Normalize(tenant), withLoopback);
            specs.Add(new LiveTenantSpec(tenant, bootstrap, ConfigureBridge(bridge)));
        }
        return specs;
    }

    /// <summary>
    /// Builds a tenant's bootstrap: the SHARED topology (levels / enrichers / fan-out)
    /// plus that tenant's DISTINCT named text-file sink. The sink instances are projected
    /// through <see cref="BootstrapSinkCodec"/> so the bootstrap sinks[] is the codec's
    /// canonical shape — one crossing, no divergent literal.
    /// </summary>
    /// <param name="sinkName">The tenant's distinct audit/archive sink name.</param>
    /// <param name="tenant">The normalized tenant id — baked into the loopback URL so the SSE feed attributes this tenant's events to it.</param>
    /// <param name="withLoopback">
    /// True to also add a tenant-attributed http_json loopback sink (the HTTP-observable feed).
    /// The isolation-test path (capture-sink bridge) passes false — it reads the capture sink
    /// directly and does not need the loopback.
    /// </param>
    /// <remarks>
    /// Shared with the store seed for the Pro two-tenant demo: the seeder stores the SAME
    /// per-company bootstrap so <c>GET /api/admin/tenants</c> projects the same distinct
    /// sink the live pipeline actually wired — one shape, the store view and the live view
    /// agree.
    /// </remarks>
    internal static PipelineBootstrap SharedBootstrapWithNamedSink(
        string sinkName, string tenant, bool withLoopback)
    {
        var instances = new List<SinkInstance> { FileSinkInstance(sinkName) };
        if (withLoopback)
        {
            instances.Add(LoopbackSinkInstance(tenant));
        }

        return new PipelineBootstrap
        {
            Sinks = BootstrapSinkCodec.ToBootstrapArray(instances),
            Levels = SharedLevels,
            MinimumLevel = "Verbose", // floor low so the tests' events always pass the level gate
            Categories = Array.Empty<string>(),
            Enrichers = SharedEnrichers,
            Loggers = new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true },
            },
        };
    }

    // The tenant's DISTINCT destination — a text-file audit/archive sink. This is the sink
    // the admin summary shows as the company's own, and the one that makes A's events reach
    // only A's file and B's only B's.
    private static SinkInstance FileSinkInstance(string sinkName) =>
        new(
            Id: sinkName,
            Name: sinkName,
            Kind: "sink",
            SinkKind: "herald.text-file",
            Icon: "file",
            Tier: "Community",
            RunState: BootstrapSinkCodec.Live,
            TestMode: false,
            Domain: "io",
            Scope: "tenant",
            Customised: true,
            Registered: true,
            Status: "loaded",
            Summary: "per-tenant audit sink",
            PerSecond: 0,
            PackageId: "Herald.Sinks.File",
            PackageVersion: null,
            Fields: new[] { new SinkInstanceField("path", "text", "path", $"{sinkName}.log") });

    // The tenant-attributed loopback sink: POSTs each rendered event to the SSE-publish
    // endpoint with ?tenant= baked in, so the live feed attributes this tenant's events to
    // it. {loopback} resolves to the bound origin at build time; the tenant is known now and
    // baked directly into the URL (the wiring substitutes only {loopback}).
    private static SinkInstance LoopbackSinkInstance(string tenant) =>
        new(
            Id: $"{tenant}-live-feed",
            Name: $"{tenant}-live-feed",
            Kind: "sink",
            SinkKind: "http_json",
            Icon: "globe",
            Tier: "Community",
            RunState: BootstrapSinkCodec.Live,
            TestMode: false,
            Domain: "observability",
            Scope: "tenant",
            Customised: true,
            Registered: true,
            Status: "loaded",
            Summary: "per-tenant live feed",
            PerSecond: 0,
            PackageId: "Herald.Sinks.HttpJson",
            PackageVersion: null,
            Fields: new[]
            {
                new SinkInstanceField(
                    "url", "text", "url",
                    $"{LoopbackUrlState.Token}/api/logs/sse-publish?tenant={tenant}&pipeline=default"),
            });

    private static Action<QuickLogBuilder>? ConfigureBridge(ILoggerBridge? bridge)
    {
        if (bridge is null)
        {
            return null;
        }
        // A bridge is an OBSERVER (the isolation tests' capture sink). Pin a synchronous
        // strategy so the observer captures deterministically the moment an event is
        // dispatched — the default async-drain step otherwise makes capture depend on a
        // thread-pool worker, which flakes under the full parallel test suite. Minimal
        // keeps Swappable (so hot-reload / RebuildFrom still works for M2.3 / M2.4) and the
        // fan-out, just without the async queue between dispatch and the sink.
        return builder =>
        {
            builder.WithPipelineStrategy(MMP.Herald.Configuration.PipelineStrategy.Minimal());
            builder.WithBridge(bridge.AsLogger());
        };
    }

    // The shared topology — IDENTICAL across both tenants. This is the "one shared
    // pipeline" claim made structural: same levels, same enrichers, same fan-out.
    private static readonly string[] SharedLevels =
        { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" };

    private static readonly string[] SharedEnrichers =
        { "MachineNameLogEnricher", "ProcessIdLogEnricher", "ThreadIdLogEnricher" };
}
