using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Quick;

namespace Herald.RestApi.FakeServer.Tests.Isolation;

/// <summary>
/// Drives the REAL <see cref="LivePipelineHost"/> per-tenant routing for the M2
/// isolation chapter, without the HTTP/TestServer stack. It wires a fake bound
/// server (so the deferred build runs), a controllable source the test pushes
/// tenant-tagged events into, and an <see cref="ILiveTenantSource"/> that brings up
/// Company A + Company B over the SAME shared bootstrap — each with its own
/// <see cref="PerTenantControllableSink"/> bridge. Every isolation claim is read off
/// those two capture sinks.
/// </summary>
/// <remarks>
/// The harness exercises the genuine routing path: the host's drain reads the
/// channel, tags the watermark, resolves the tenant, and dispatches into that
/// tenant's pipeline. A cross-routed event lands in the wrong capture sink — exactly
/// what M2.1 must catch — so the test reads real behaviour, not a stub.
/// </remarks>
internal sealed class MultiTenantHarness : IAsyncDisposable
{
    public const string CompanyA = "company-a";
    public const string CompanyB = "company-b";

    private readonly LivePipelineHost _host;
    private readonly TestLogEventSource _source;
    private readonly StartedLifetime _lifetime;
    private readonly RecordingTagSource _tagSource;
    private readonly LoopbackUrlState _loopbackUrlState;

    private MultiTenantHarness(
        LivePipelineHost host,
        TestLogEventSource source,
        StartedLifetime lifetime,
        RecordingTagSource tagSource,
        LoopbackUrlState loopbackUrlState,
        PerTenantControllableSink sinkA,
        PerTenantControllableSink sinkB,
        TwoTenantLiveSource tenantSource)
    {
        _host = host;
        _source = source;
        _lifetime = lifetime;
        _tagSource = tagSource;
        _loopbackUrlState = loopbackUrlState;
        SinkA = sinkA;
        SinkB = sinkB;
        TenantSource = tenantSource;
    }

    public PerTenantControllableSink SinkA { get; }
    public PerTenantControllableSink SinkB { get; }
    public TwoTenantLiveSource TenantSource { get; }
    public LivePipelineHost Host => _host;

    /// <summary>
    /// A real <see cref="PipelineRebuildCoordinator"/> wired over this harness's live
    /// host + resolved loopback URL. Lets a test drive the coordinator's tenant-aware
    /// dispatch (OnBootstrapMutatedAsync / OnPipelineDeletedAsync) against the same two
    /// live pipelines the isolation tests route into — so the coordinator's routing is
    /// read off real host effects, not a stub.
    /// </summary>
    public IPipelineRebuildCoordinator NewCoordinator() =>
        new PipelineRebuildCoordinator(
            liveHostAccessor: () => _host,
            loopbackUrlAccessor: () => _loopbackUrlState.Get(),
            logger: NullLogger<PipelineRebuildCoordinator>.Instance);

    /// <summary>The bootstrap a tenant's spec resolves to — the input a config mutation diffs against.</summary>
    public Herald.RestApi.FakeServer.Storage.PipelineBootstrap BootstrapFor(string tenant) =>
        TenantSource.Resolve(_loopbackUrlState.Get()!).Single(s => s.Tenant == HeraldTenant.Normalize(tenant)).Bootstrap;

    /// <summary>
    /// Builds the harness with Company A + B over a shared bootstrap. <paramref name="demoActive"/>
    /// controls whether the demo watermark is stamped (M2 demo-tagging assertion).
    /// </summary>
    public static async Task<MultiTenantHarness> StartAsync(bool demoActive = true)
    {
        var sinkA = new PerTenantControllableSink(CompanyA);
        var sinkB = new PerTenantControllableSink(CompanyB);
        // Unique sink names per harness so parallel test classes don't contend on the
        // same relative file-sink path (the codec-projected named leaf writes {name}.log).
        var run = Guid.NewGuid().ToString("N").Substring(0, 8);
        var tenantSource = new TwoTenantLiveSource(
            new (string, string, ILoggerBridge?)[]
            {
                (CompanyA, $"company-a-audit-{run}", sinkA),
                (CompanyB, $"company-b-archive-{run}", sinkB),
            });

        var source = new TestLogEventSource();
        var lifetime = new StartedLifetime();
        var tagSource = new RecordingTagSource(demoActive);
        var loopbackUrlState = new LoopbackUrlState();
        var options = Options.Create(new FakeServerOptions { EnableDemoMode = true });

        // These are ROUTING tests, not admission tests. Mark both tenants always-admissible
        // so the routing assertions are independent of whatever global admission policy a
        // sibling test class (chaos hosts install the license-aware policy at boot) racily
        // set — admission is exercised on its own in MultiTenantAdmissionTests.
        var host = new LivePipelineHost(
            server: new FakeBoundServer(port: 5999),
            source: source,
            tenantSource: tenantSource,
            demoTagSource: tagSource,
            loopbackUrlState: loopbackUrlState,
            options: options,
            lifetime: lifetime,
            logger: NullLogger<LivePipelineHost>.Instance,
            extraAlwaysAdmissibleTenants: new[] { CompanyA, CompanyB });

        // Manual drain: this test owns routing via DrainAvailableForTest so its
        // timing-sensitive isolation assertions never wait on the background loop getting a
        // thread-pool slice under the contended parallel suite. The routing path exercised
        // is identical — DrainAvailableForTest calls the SAME RouteOne the loop does.
        host.UseManualDrainForTest();
        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        lifetime.FireStarted();
        await host.WaitUntilReadyAsync().ConfigureAwait(false);

        return new MultiTenantHarness(host, source, lifetime, tagSource, loopbackUrlState, sinkA, sinkB, tenantSource);
    }

    /// <summary>Pushes an event for a tenant and pumps routing synchronously so capture has settled.</summary>
    public Task PushAsync(string tenant, string message, string level = "Error")
    {
        _source.Push(tenant, MakeEvent(message, level));
        _host.DrainAvailableForTest();
        return Task.CompletedTask;
    }

    /// <summary>Pushes an event without pumping (for concurrency tests that pump explicitly).</summary>
    public void PushNoWait(string tenant, string message, string level = "Error") =>
        _source.Push(tenant, MakeEvent(message, level));

    /// <summary>Pumps any pending pushed events through routing; returns the number routed.</summary>
    public int Pump() => _host.DrainAvailableForTest();

    /// <summary>
    /// Pumps pending events until the two capture sinks have together received at least
    /// <paramref name="total"/> events. With a synchronous (Minimal) strategy each pump
    /// delivers immediately, so this settles in one pass; the loop covers any event still
    /// queued from a concurrent push.
    /// </summary>
    public async Task WaitForTotalAsync(int total, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            _host.DrainAvailableForTest();
            if (SinkA.Count + SinkB.Count >= total)
            {
                return;
            }
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"Capture sinks reached {SinkA.Count + SinkB.Count}/{total} before the {timeoutMs}ms deadline.");
            }
            await Task.Delay(15).ConfigureAwait(false);
        }
    }

    public string DemoSourceName => RecordingTagSource.SourceName;

    private static LogEvent MakeEvent(string message, string level) =>
        new(
            TimeUtc: DateTimeOffset.UtcNow,
            Level: new LogLevel(level.ToLowerInvariant(), level),
            Category: LogCategory.None,
            MessageTemplate: message,
            Message: message,
            Properties: LogEvent.EmptyProperties,
            Context: LogEvent.EmptyContext,
            EventId: new LogEventId(Environment.TickCount, "test"),
            CausedBy: null,
            GenSource: null);

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _host.DisposeAsync().ConfigureAwait(false);
    }

    // --- Test doubles -----------------------------------------------------

    /// <summary>A controllable source the test pushes tenant-tagged events into.</summary>
    private sealed class TestLogEventSource : ILogEventSource
    {
        private readonly Channel<TenantLogEvent> _channel =
            Channel.CreateUnbounded<TenantLogEvent>(new UnboundedChannelOptions { SingleReader = true });

        public ChannelReader<TenantLogEvent> Reader => _channel.Reader;

        public bool EnqueueOutside(string tenant, LogEvent logEvent) =>
            _channel.Writer.TryWrite(new TenantLogEvent(tenant, logEvent));

        public void Push(string tenant, LogEvent logEvent) =>
            _channel.Writer.TryWrite(new TenantLogEvent(tenant, logEvent));
    }

    /// <summary>A fake <see cref="IServer"/> that reports a bound address so the deferred build runs.</summary>
    private sealed class FakeBoundServer : IServer
    {
        private readonly FeatureCollection _features = new();

        public FakeBoundServer(int port)
        {
            var addresses = new ServerAddressesFeature();
            addresses.Addresses.Add($"http://localhost:{port}");
            _features.Set<IServerAddressesFeature>(addresses);
        }

        public IFeatureCollection Features => _features;
        public void Dispose() { }
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>A tag source the test flips on/off, stamping the IssuedDemo watermark when active.</summary>
    private sealed class RecordingTagSource : IDemoModeTagSource
    {
        public const string SourceName = "IssuedDemo";
        private readonly DemoModeTagger _tagger;
        public RecordingTagSource(bool active) =>
            _tagger = active
                // DemoModeTagger.For now takes the demo-source NAME string (the OSS-safe
                // seam carries the name, not the engine DemoModeSource enum). SourceName is
                // already "IssuedDemo", matching DemoModeTagger.IssuedDemoSource.
                ? DemoModeTagger.For(SourceName)
                : DemoModeTagger.Inactive;
        public DemoModeTagger Current => _tagger;
    }

    /// <summary>
    /// A lifetime whose <see cref="ApplicationStarted"/> the test fires explicitly, so the
    /// host's deferred build runs deterministically without a real Kestrel bind.
    /// </summary>
    private sealed class StartedLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;

        public void FireStarted() => _started.Cancel();
        public void StopApplication() => _stopping.Cancel();
    }
}
