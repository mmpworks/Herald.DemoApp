using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMP.Herald.Enrichers;
using MMP.Herald.Events;
using MMP.Herald.Pipeline;
using MMP.Herald.Quick;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Owns the live Herald.OSS pipelines for the DemoApp — one per tenant. Builds the
/// pipelines on host bind, drains the <see cref="LogEventSource"/> output, routes each
/// event to its tenant's pipeline, and exposes per-tenant <see cref="RebuildAsync(string, PipelineBootstrapToBuilder.BuildResult, CancellationToken)"/>
/// for the orchestrator to call when an SPA-driven config change requires a runtime swap.
/// </summary>
/// <remarks>
/// <para>
/// <b>One shared pipeline shape, per-tenant sinks.</b> Each tenant's pipeline is built
/// from the SAME bootstrap topology (levels / enrichers / strategy / fan-out) with that
/// tenant's OWN named-sink set. The shared part is the config identity; the per-tenant
/// part is the sink leaf. Routing is the isolation boundary — an event tagged for tenant
/// A is dispatched only into A's pipeline, so A's events reach only A's sinks.
/// </para>
/// <para>
/// <b>Startup ordering.</b> The pipelines cannot be constructed until the host binds a
/// port — the http_json loopback sink's URL embeds the bound port so its POST hits this
/// same process. <see cref="IServer"/> surfaces <see cref="IServerAddressesFeature"/>
/// after the host's <c>StartAsync</c> binds; we resolve the address inside the
/// <see cref="IHostApplicationLifetime.ApplicationStarted"/> callback, which fires after
/// binding.
/// </para>
/// <para>
/// <b>Admission firing.</b> Each non-default tenant's pipeline is built inside a
/// <see cref="HeraldTenantScope.Push(string)"/> so the registration path runs the
/// installed <see cref="HeraldTenant.TenantAdmissionPolicy"/>. A waiting server (empty
/// cap-set) rejects a non-default tenant there; once a multi-tenant token activates, the
/// same already-installed policy admits it. The default tenant is always admissible.
/// </para>
/// <para>
/// <b>Hot-swap mechanism.</b> Herald.OSS's <c>QuickLogResult.RebuildFrom</c> swaps the
/// inner pipeline behind the <c>SwappableLogger</c> without changing the entry-point
/// <see cref="StructuredLogger"/> reference, so the drain holds each tenant's logger
/// across rebuilds.
/// </para>
/// </remarks>
internal sealed class LivePipelineHost : IHostedService, IAsyncDisposable
{
    private readonly IServer _server;
    private readonly ILogEventSource _source;
    private readonly ILiveTenantSource _tenantSource;
    private readonly IDemoModeTagSource _demoTagSource;
    private readonly LoopbackUrlState _loopbackUrlState;
    private readonly IOptions<FakeServerOptions> _options;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<LivePipelineHost> _logger;

    // Tenants that never need a multi-tenant grant beyond the default + seed (which are
    // always covered). Empty in production — only the default + seed are always-admissible.
    // The routing isolation tests add their tenants here so admission (a separate concern,
    // tested in MultiTenantAdmissionTests) does not gate a pure routing assertion that
    // races a sibling test's global-policy mutation.
    private readonly HashSet<string> _extraAlwaysAdmissible;

    // The per-tenant live pipelines, keyed by normalized tenant id. Concurrent so a
    // rebuild (coordinator thread) and the drain (background loop) read/replace entries
    // without a coarse lock. A tenant absent from the map has no live pipeline — the
    // drain logs-and-drops events for it rather than throwing.
    private readonly ConcurrentDictionary<string, TenantPipeline> _tenants =
        new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _drainCts;
    private Task? _drainLoop;

    // Serialises bring-up so two near-simultaneous activations can't both pass the
    // already-live check and double-build the same tenant (which would orphan one
    // pipeline). Activation is a single request per session in practice; the gate is
    // cheap insurance that keeps the bring-up Predictable under a racing client.
    private readonly System.Threading.SemaphoreSlim _bringUpGate = new(1, 1);

    // Test-only: when true, StartAsync does NOT spin the background drain loop, so an
    // isolation test pumps routing deterministically on its own thread via
    // DrainAvailableForTest. Off in production — the background loop is the real path.
    private bool _manualDrainForTest;

    // Pipeline build is deferred to ApplicationStarted (Kestrel binds addresses AFTER
    // every IHostedService.StartAsync returns). The drain awaits this gate so it never
    // dispatches against an empty tenant map; RebuildAsync awaits it for symmetry.
    private readonly TaskCompletionSource _pipelinesReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Process-wide build health: Faulted when the whole build threw or the drain crashed.
    // Per-tenant health lives on each TenantPipeline; the aggregate snapshot folds them.
    private volatile PipelineHealthState _hostHealth = PipelineHealthState.Building;
    private volatile string? _hostHealthDetail;

    public LivePipelineHost(
        IServer server,
        ILogEventSource source,
        ILiveTenantSource tenantSource,
        IDemoModeTagSource demoTagSource,
        LoopbackUrlState loopbackUrlState,
        IOptions<FakeServerOptions> options,
        IHostApplicationLifetime lifetime,
        ILogger<LivePipelineHost> logger,
        IEnumerable<string>? extraAlwaysAdmissibleTenants = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _tenantSource = tenantSource ?? throw new ArgumentNullException(nameof(tenantSource));
        _demoTagSource = demoTagSource ?? throw new ArgumentNullException(nameof(demoTagSource));
        _loopbackUrlState = loopbackUrlState ?? throw new ArgumentNullException(nameof(loopbackUrlState));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _extraAlwaysAdmissible = extraAlwaysAdmissibleTenants is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(
                extraAlwaysAdmissibleTenants.Select(HeraldTenant.Normalize),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The seed tenant's entry-point logger, for callers (tests, single-tenant
    /// diagnostics) that want the default pipeline. Null before the build lands or when
    /// the seed tenant did not come up.
    /// </summary>
    public StructuredLogger? Logger =>
        _tenants.TryGetValue(SeedTenant, out var tp) ? tp.Logger : null;

    /// <summary>The live entry-point logger for a specific tenant, or null when that tenant has no pipeline.</summary>
    public StructuredLogger? LoggerFor(string tenant) =>
        _tenants.TryGetValue(HeraldTenant.Normalize(tenant), out var tp) ? tp.Logger : null;

    /// <summary>The tenants with a live pipeline right now.</summary>
    public IReadOnlyCollection<string> LiveTenants => _tenants.Keys.ToArray();

    /// <summary>
    /// The aggregate health snapshot. Host-level Faulted wins; otherwise the worst
    /// per-tenant state (Degraded over Healthy), with the unavailable sinks folded across
    /// tenants so a probe sees one answer for the whole host.
    /// </summary>
    public PipelineHealthSnapshot HealthSnapshot
    {
        get
        {
            if (_hostHealth == PipelineHealthState.Faulted)
            {
                return new(PipelineHealthState.Faulted, _hostHealthDetail, Array.Empty<SkippedSink>());
            }
            return FoldTenantHealth();
        }
    }

    /// <summary>
    /// Awaits the deferred build gate — completes once <see cref="BuildPipelinesAfterBind"/>
    /// has finished (or skipped). Lets a caller that fired the bind callback synchronise
    /// against the build before exercising routing.
    /// </summary>
    public Task WaitUntilReadyAsync() => _pipelinesReady.Task;

    /// <summary>The health snapshot for one tenant, or Building when that tenant has no live pipeline yet.</summary>
    public PipelineHealthSnapshot HealthSnapshotFor(string tenant) =>
        _tenants.TryGetValue(HeraldTenant.Normalize(tenant), out var tp)
            ? tp.HealthSnapshot
            : new(PipelineHealthState.Building, "no live pipeline for tenant", Array.Empty<SkippedSink>());

    private string SeedTenant => HeraldTenant.Normalize(_options.Value.Demo.SeedTenantId.Value);

    /// <summary>
    /// Rebuilds the SEED tenant's pipeline. Back-compat overload for the existing
    /// coordinator call site; delegates to the tenant-aware overload.
    /// </summary>
    public Task<bool> RebuildAsync(PipelineBootstrapToBuilder.BuildResult built, CancellationToken ct) =>
        RebuildAsync(SeedTenant, built, ct);

    /// <summary>
    /// Rebuilds a specific tenant's pipeline and atomically swaps it in. Returns false
    /// when the tenant has no live pipeline (build skipped, or tenant never came up).
    /// </summary>
    public async Task<bool> RebuildAsync(
        string tenant, PipelineBootstrapToBuilder.BuildResult built, CancellationToken ct)
    {
        await _pipelinesReady.Task.WaitAsync(ct).ConfigureAwait(false);
        if (!_tenants.TryGetValue(HeraldTenant.Normalize(tenant), out var tp))
        {
            return false;
        }
        return tp.RebuildFrom(built);
    }

    /// <summary>
    /// Re-attempts the source's tenants that are NOT yet live, building each one whose
    /// admission now passes. This is the activation → tenants-come-live wiring: a server
    /// that booted WAITING skips its gated tenants at <see cref="BuildPipelinesAfterBind"/>;
    /// once a <c>multi-tenant</c> token activates and seeds the cap-set, the activation
    /// endpoint calls this so the already-admissible-now tenants build, their per-tenant
    /// pipelines come up, and their sinks attach — without a restart.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Idempotent and isolation-safe. A tenant already live is left untouched (its running
    /// pipeline is not rebuilt). A tenant still gated (no grant) stays skipped, fail-closed —
    /// the same <see cref="HeraldLicenseException"/> swallow the boot path uses. Re-running
    /// after a second activation is a no-op for tenants that came up the first time.
    /// </para>
    /// <para>
    /// Returns the tenants that came live on THIS call (empty when nothing changed), so the
    /// activation endpoint can report what the token unlocked. Awaits the build gate first so
    /// an activation that races the deferred boot build still sees a populated map.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<string>> BringUpPendingTenantsAsync(CancellationToken ct = default)
    {
        await _pipelinesReady.Task.WaitAsync(ct).ConfigureAwait(false);

        var loopbackUrl = _loopbackUrlState.Get();
        if (loopbackUrl is null)
        {
            // No bound port (TestServer with no address feature). The boot build was
            // skipped too, so there is nothing to bring up. Honest empty answer.
            return Array.Empty<string>();
        }

        // Serialise so two racing activations don't both build the same tenant.
        await _bringUpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var broughtUp = new List<string>();
            foreach (var spec in _tenantSource.Resolve(loopbackUrl))
            {
                if (_tenants.ContainsKey(spec.Tenant))
                {
                    continue; // Already live — never rebuild a running tenant from a bring-up.
                }
                if (TryBuildTenant(spec, loopbackUrl))
                {
                    broughtUp.Add(spec.Tenant);
                }
            }
            return broughtUp;
        }
        finally
        {
            _bringUpGate.Release();
        }
    }

    /// <summary>
    /// Cascade-removes a tenant's live pipeline: drops it from the routing map so no
    /// further event reaches it, then disposes its pipeline (flush + release). The other
    /// tenants are untouched — their map entries and pipelines keep running. Returns false
    /// when the tenant had no live pipeline. An event drained for the removed tenant after
    /// this is dropped, never cross-routed.
    /// </summary>
    public async Task<bool> RemoveTenantAsync(string tenant)
    {
        if (!_tenants.TryRemove(HeraldTenant.Normalize(tenant), out var tp))
        {
            return false;
        }
        await tp.DisposeAsync().ConfigureAwait(false);
        _logger.LogInformation("Tenant '{Tenant}' pipeline removed (cascade).", tp.Tenant);
        return true;
    }

    // --- IHostedService ---------------------------------------------------

    /// <summary>
    /// Test-only: suppress the background drain loop so an isolation test owns routing via
    /// <see cref="DrainAvailableForTest"/>. Call before <see cref="StartAsync"/>. Keeps the
    /// timing-sensitive isolation assertions off the contended thread pool without changing
    /// the production path (which always runs the background loop).
    /// </summary>
    internal void UseManualDrainForTest() => _manualDrainForTest = true;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_manualDrainForTest)
        {
            _drainLoop = Task.Run(() => RunDrainLoopAsync(_drainCts.Token), _drainCts.Token);
        }
        _lifetime.ApplicationStarted.Register(BuildPipelinesAfterBind);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs once on <see cref="IHostApplicationLifetime.ApplicationStarted"/>: resolves
    /// the bound port, publishes the loopback URL, then builds one pipeline per tenant the
    /// <see cref="ILiveTenantSource"/> yields. Releases the drain gate when done.
    /// </summary>
    private void BuildPipelinesAfterBind()
    {
        try
        {
            var boundPort = TryResolveBoundPort();
            if (boundPort is null)
            {
                _logger.LogDebug("LivePipelineHost: no bound port (TestServer?); pipeline build skipped.");
                _pipelinesReady.TrySetResult();
                return;
            }

            var loopbackUrl = $"http://localhost:{boundPort}/api/logs/sse-publish";
            _loopbackUrlState.Set(loopbackUrl);
            _logger.LogInformation(
                "LivePipelineHost building live pipelines; http_json loopback -> {LoopbackUrl}.", loopbackUrl);

            BuildAllTenants(loopbackUrl);
            _hostHealth = PipelineHealthState.Healthy;
            _pipelinesReady.TrySetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LivePipelineHost failed to build live pipelines after host bind.");
            _hostHealth = PipelineHealthState.Faulted;
            _hostHealthDetail = $"initial build threw: {ex.Message}";
            _pipelinesReady.TrySetException(ex);
        }
    }

    /// <summary>
    /// Builds each tenant's pipeline inside that tenant's scope so the admission policy
    /// fires per tenant. A single tenant that fails admission (waiting server, no
    /// multi-tenant grant) is logged and skipped — the other tenants still come up, and
    /// the rejection is the correct fail-closed behaviour, not a host fault.
    /// </summary>
    private void BuildAllTenants(string loopbackUrl)
    {
        foreach (var spec in _tenantSource.Resolve(loopbackUrl))
        {
            TryBuildTenant(spec, loopbackUrl);
        }
    }

    /// <summary>
    /// Builds one tenant's pipeline, swallowing a license rejection as a fail-closed skip.
    /// Shared by the boot build (<see cref="BuildAllTenants"/>) and the activation-driven
    /// <see cref="BringUpPendingTenantsAsync"/> so both paths admit, build, and skip-on-reject
    /// identically. Returns true when the tenant came live, false when admission rejected it.
    /// </summary>
    private bool TryBuildTenant(LiveTenantSpec spec, string loopbackUrl)
    {
        try
        {
            BuildOneTenant(spec, loopbackUrl);
            return true;
        }
        catch (MMP.Herald.Licensing.HeraldLicenseException)
        {
            // Fail-closed: a non-default tenant the active license does not admit is
            // skipped, not fatal. This is the WAITING-state lock working as designed —
            // the tenant comes up later when a matching token activates and the bring-up
            // re-attempts it.
            _logger.LogWarning(
                "Tenant '{Tenant}' was not admitted (license does not grant multi-tenant); skipping its pipeline.",
                spec.Tenant);
            return false;
        }
    }

    private void BuildOneTenant(LiveTenantSpec spec, string loopbackUrl)
    {
        using (HeraldTenantScope.Push(spec.Tenant))
        {
            // Admission. The seed tenant is the demo's OWN single tenant — the N=1 the
            // IssuedDemo SKU grants — so it is always admissible without a multi-tenant
            // grant, exactly like HeraldTenant.Default. That keeps the out-of-box demo
            // alive on a waiting server. ADDITIONAL non-default tenants (Company A / B)
            // are the genuine multi-tenant case: they fire the gate FIRST, before any
            // pipeline resource is built, so a waiting server rejects them cheaply and
            // leak-free instead of allocating a pipeline it must immediately tear down.
            if (!IsAlwaysAdmissible(spec.Tenant))
            {
                HeraldTenant.TenantAdmissionPolicy(spec.Tenant);
            }

            var built = PipelineBootstrapToBuilder.BuildWithEnrichers(
                spec.Bootstrap, loopbackUrl, builderName: $"herald-demo-{spec.Tenant}", logger: _logger);
            spec.ConfigureBuilder?.Invoke(built.Builder);

            var tenantPipeline = TenantPipeline.Create(spec.Tenant, built);
            _tenants[spec.Tenant] = tenantPipeline;
            _logger.LogInformation(
                "Live pipeline up for tenant '{Tenant}' ({Health}).",
                spec.Tenant, tenantPipeline.HealthSnapshot.State);
        }
    }

    /// <summary>
    /// True when a tenant never needs a multi-tenant grant: the default tenant and the
    /// demo's OWN seed tenant. These are the N=1 cases the IssuedDemo SKU covers; only
    /// tenants BEYOND them are the genuine multi-tenant proof that fires the gate.
    /// </summary>
    private bool IsAlwaysAdmissible(string normalizedTenant) =>
        HeraldTenant.IsDefault(normalizedTenant)
        || string.Equals(normalizedTenant, SeedTenant, StringComparison.OrdinalIgnoreCase)
        || _extraAlwaysAdmissible.Contains(normalizedTenant);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _drainCts?.Cancel();
        if (_drainLoop is not null)
        {
            try
            {
                await _drainLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* expected on shutdown */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LivePipelineHost drain exited with an exception.");
            }
        }

        await DisposeAllTenantsAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _drainCts?.Dispose();
        _drainCts = null;
        _bringUpGate.Dispose();
        await DisposeAllTenantsAsync().ConfigureAwait(false);
    }

    private async Task DisposeAllTenantsAsync()
    {
        foreach (var key in _tenants.Keys.ToArray())
        {
            if (_tenants.TryRemove(key, out var tp))
            {
                await tp.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // --- Drain loop -------------------------------------------------------

    /// <summary>
    /// Reads tenant-tagged events from the Source and routes each into its tenant's
    /// pipeline. The shared demo tagger stamps the watermark before routing, so every
    /// event — both tenants — carries it. An event for a tenant with no live pipeline is
    /// logged once and dropped (it never cross-routes to another tenant). An unexpected
    /// exception is logged and the loop exits, surfacing as host Faulted.
    /// </summary>
    private async Task RunDrainLoopAsync(CancellationToken token)
    {
        try
        {
            await _pipelinesReady.Task.WaitAsync(token).ConfigureAwait(false);

            await foreach (var item in _source.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                RouteOne(item);
            }
        }
        catch (OperationCanceledException) { /* expected on shutdown */ }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LivePipelineHost drain loop crashed; pipelines will stop receiving events.");
            _hostHealth = PipelineHealthState.Faulted;
            _hostHealthDetail = $"drain loop crashed: {ex.Message}";
        }
    }

    /// <summary>
    /// Synchronously drains every event currently available on the source, routing each
    /// through the SAME <see cref="RouteOne"/> path the background loop uses. Test-only
    /// seam: lets an isolation test pump routing on its own thread so its assertions do
    /// not depend on the background drain getting a thread-pool slice under a contended
    /// parallel suite. Returns the number of events routed.
    /// </summary>
    internal int DrainAvailableForTest()
    {
        var routed = 0;
        while (_source.Reader.TryRead(out var item))
        {
            RouteOne(item);
            routed++;
        }
        return routed;
    }

    /// <summary>
    /// Routes one tenant-tagged event. Tag the watermark first (shared tagger, both
    /// tenants identical), resolve the tenant's pipeline, then dispatch through that
    /// pipeline's drain transforms. A dispatch fault on one tenant marks THAT tenant
    /// faulted without taking down the drain for the others.
    /// </summary>
    private void RouteOne(TenantLogEvent item)
    {
        var tenant = HeraldTenant.Normalize(item.Tenant);
        if (!_tenants.TryGetValue(tenant, out var tp))
        {
            // No live pipeline for this tenant (not admitted, or removed). Drop — never
            // cross-route to another tenant's pipeline. Debug so a misconfigured feed is
            // visible without flooding the console.
            _logger.LogDebug("Drained event for tenant '{Tenant}' has no live pipeline; dropping.", tenant);
            return;
        }

        var tagged = _demoTagSource.Current.Tag(item.Event);
        try
        {
            tp.DispatchDrained(tagged, evt => EnrichForDrain(tp, evt));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispatch into tenant '{Tenant}' pipeline failed.", tenant);
            tp.MarkFaulted($"dispatch threw: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs the tenant's enricher chain on a drained event under a real per-event
    /// <see cref="CorrelationScope"/> keyed off the event id, so CorrelationIdEnricher
    /// reads a genuine per-event id. A null/empty correlation id skips the scope. When the
    /// chain is NullLogEnricher the enrich is a cheap no-op.
    /// </summary>
    private static LogEvent EnrichForDrain(TenantPipeline tp, LogEvent logEvent)
    {
        var enricher = tp.CurrentEnricher;
        var correlationId = BuildCorrelationId(logEvent.EventId);
        if (string.IsNullOrEmpty(correlationId))
        {
            return DrainEnricher.Enrich(logEvent, enricher);
        }
        using (CorrelationScope.Begin(correlationId))
        {
            return DrainEnricher.Enrich(logEvent, enricher);
        }
    }

    private static string? BuildCorrelationId(LogEventId? eventId)
    {
        if (eventId is not { } id)
        {
            return null;
        }
        return string.IsNullOrEmpty(id.Name)
            ? id.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : id.Name + "-" + id.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // --- Health folding ---------------------------------------------------

    /// <summary>
    /// Folds every tenant's health into one host answer. Building when no tenant is up;
    /// Degraded (with the union of unavailable sinks) when any tenant is degraded or
    /// faulted; Healthy when all tenants are healthy.
    /// </summary>
    private PipelineHealthSnapshot FoldTenantHealth()
    {
        var pipelines = _tenants.Values.ToArray();
        if (pipelines.Length == 0)
        {
            return new(PipelineHealthState.Building, _hostHealthDetail, Array.Empty<SkippedSink>());
        }

        var worst = PipelineHealthState.Healthy;
        var unavailable = new List<SkippedSink>();
        string? detail = null;
        foreach (var p in pipelines)
        {
            var snap = p.HealthSnapshot;
            unavailable.AddRange(snap.UnavailableSinks);
            if (snap.State > worst)
            {
                worst = snap.State;
                detail = $"tenant '{p.Tenant}': {snap.Detail}";
            }
        }
        return new(worst, detail, unavailable);
    }

    // --- Helpers ----------------------------------------------------------

    private int? TryResolveBoundPort()
    {
        var addresses = _server.Features.Get<IServerAddressesFeature>();
        var first = addresses?.Addresses.FirstOrDefault();
        if (first is null)
        {
            return null;
        }
        var uri = new Uri(first.Replace("*", "localhost", StringComparison.Ordinal));
        return uri.Port;
    }
}

/// <summary>
/// The live pipeline's readable health. <see cref="Building"/> before the deferred build
/// runs; <see cref="Healthy"/> when every requested live sink wired and the drain runs;
/// <see cref="Degraded"/> when the pipeline is up but one or more LIVE sinks could not be
/// wired; <see cref="Faulted"/> when the whole build threw or the drain crashed.
/// </summary>
internal enum PipelineHealthState
{
    Building,
    Healthy,
    Degraded,
    Faulted,
}

/// <summary>
/// An immutable snapshot of the live pipeline's health for a health probe / diagnostics
/// endpoint. Carries the state, an operator-facing detail, and the live sinks the build
/// could not wire (empty when Healthy).
/// </summary>
internal sealed record PipelineHealthSnapshot(
    PipelineHealthState State,
    string? Detail,
    IReadOnlyList<SkippedSink> UnavailableSinks);

/// <summary>Small read-model helpers for build diagnostics.</summary>
internal static class SkippedSinkSummaryExtensions
{
    /// <summary>Renders each skipped sink as "name (kind: reason)" for an operator log line.</summary>
    public static IReadOnlyList<string> ConvertAllToSummary(this IReadOnlyList<SkippedSink> skipped)
    {
        var result = new List<string>(skipped.Count);
        foreach (var s in skipped)
        {
            result.Add($"{s.Name} ({s.Kind}: {s.Reason})");
        }
        return result;
    }
}
