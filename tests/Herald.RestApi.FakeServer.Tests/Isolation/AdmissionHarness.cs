using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer;
using Herald.RestApi.FakeServer.Demo;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMP.Herald.Events;

namespace Herald.RestApi.FakeServer.Tests.Isolation;

/// <summary>
/// A focused harness for the admission-gate tests. Brings up the seed tenant PLUS two
/// additional non-seed tenants, so a test can assert which of them the admission policy
/// admitted under the live capability state. The seed tenant is configurable so the host
/// treats it as always-admissible (the demo's own tenant).
/// </summary>
internal sealed class AdmissionHarness : IAsyncDisposable
{
    public const string CompanyA = "company-a";
    public const string CompanyB = "company-b";

    private readonly LivePipelineHost _host;
    private readonly StartedLifetime _lifetime;
    private readonly LoopbackUrlState _loopbackUrlState;
    private readonly TwoTenantLiveSource _tenantSource;

    private AdmissionHarness(
        LivePipelineHost host,
        StartedLifetime lifetime,
        LoopbackUrlState loopbackUrlState,
        TwoTenantLiveSource tenantSource)
    {
        _host = host;
        _lifetime = lifetime;
        _loopbackUrlState = loopbackUrlState;
        _tenantSource = tenantSource;
    }

    public LivePipelineHost Host => _host;

    /// <summary>
    /// A real coordinator over this harness's live host + resolved loopback, so an
    /// admission test can drive the coordinator and confirm a non-admitted tenant's
    /// mutation reports success=false (no live pipeline to rebuild) rather than being
    /// silently applied.
    /// </summary>
    public IPipelineRebuildCoordinator NewCoordinator() =>
        new PipelineRebuildCoordinator(
            liveHostAccessor: () => _host,
            loopbackUrlAccessor: () => _loopbackUrlState.Get(),
            logger: NullLogger<PipelineRebuildCoordinator>.Instance);

    /// <summary>The bootstrap a tenant resolves to — the mutation input the coordinator diffs.</summary>
    public Herald.RestApi.FakeServer.Storage.PipelineBootstrap BootstrapFor(string tenant) =>
        System.Linq.Enumerable.Single(
            _tenantSource.Resolve(_loopbackUrlState.Get()!),
            s => s.Tenant == MMP.Herald.Quick.HeraldTenant.Normalize(tenant)).Bootstrap;

    public static async Task<AdmissionHarness> StartAsync(string seedTenant)
    {
        // Three tenants: the seed (always admissible) + two additional (license-gated).
        var tenantSource = new TwoTenantLiveSource(
            new (string, string, ILoggerBridge?)[]
            {
                (seedTenant, $"{seedTenant}-sink", null),
                (CompanyA, "company-a-audit", null),
                (CompanyB, "company-b-archive", null),
            });

        var options = Options.Create(new FakeServerOptions
        {
            EnableDemoMode = true,
            Demo = new DemoOptions { SeedTenantId = new(seedTenant) },
        });

        var lifetime = new StartedLifetime();
        var loopbackUrlState = new LoopbackUrlState();
        var host = new LivePipelineHost(
            server: new FakeBoundServer(port: 5998),
            source: new SilentSource(),
            tenantSource: tenantSource,
            demoTagSource: new InactiveTagSource(),
            loopbackUrlState: loopbackUrlState,
            options: options,
            lifetime: lifetime,
            logger: NullLogger<LivePipelineHost>.Instance);

        await host.StartAsync(CancellationToken.None).ConfigureAwait(false);
        lifetime.FireStarted();
        await host.WaitUntilReadyAsync().ConfigureAwait(false);
        return new AdmissionHarness(host, lifetime, loopbackUrlState, tenantSource);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _host.DisposeAsync().ConfigureAwait(false);
    }

    // --- Test doubles -----------------------------------------------------

    private sealed class SilentSource : ILogEventSource
    {
        private readonly Channel<TenantLogEvent> _channel =
            Channel.CreateUnbounded<TenantLogEvent>(new UnboundedChannelOptions { SingleReader = true });
        public ChannelReader<TenantLogEvent> Reader => _channel.Reader;
        public bool EnqueueOutside(string tenant, LogEvent logEvent) =>
            _channel.Writer.TryWrite(new TenantLogEvent(tenant, logEvent));
    }

    private sealed class InactiveTagSource : IDemoModeTagSource
    {
        public DemoModeTagger Current => DemoModeTagger.Inactive;
    }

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

    private sealed class StartedLifetime : IHostApplicationLifetime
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
