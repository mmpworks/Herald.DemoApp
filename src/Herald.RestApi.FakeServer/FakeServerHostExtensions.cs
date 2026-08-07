using System;
using Herald.RestApi.Auth.Bearer;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Endpoints;
using Herald.RestApi.FakeServer.Seeds;
using Herald.RestApi.FakeServer.Sse;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Host;
using Herald.RestApi.Host.Sse;
using Herald.RestApi.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Herald.RestApi.FakeServer;

/// <summary>
/// DI + endpoint helpers that compose the Herald.RestApi.Host reference server with the fake
/// server's demo defaults, sink catalog, draft store, edition-capabilities envelope, and the
/// synthetic SSE log feed.
/// </summary>
public static class FakeServerHostExtensions
{
    /// <summary>
    /// Registers the fake server's services in the supplied <see cref="IServiceCollection"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration callback.</param>
    public static IServiceCollection AddHeraldFakeServer(
        this IServiceCollection services,
        Action<FakeServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new FakeServerOptions();
        configure?.Invoke(options);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));

        // Auth: static-principal mode so the demo path doesn't need JWTs. Production hosts call
        // AddHeraldBearerAuth themselves and never load this package.
        services.AddHeraldBearerAuth(opts => opts.UseStaticPrincipal = true);

        // Host: the reference Host's Community service registration — every Community
        // Contracts interface wired to an in-memory double + Swagger + ProblemDetails.
        services.AddHeraldRestApiHost();

        // Enterprise surface (policy / audit / gate) is opt-out: the OSS DemoApp ships
        // without the Enterprise assemblies (scrubbed at pack), so it sets
        // EnableEnterpriseSurface=false and this branch — the only code path that
        // loads those assemblies — never runs.
        if (options.EnableEnterpriseSurface)
        {
            services.AddHeraldRestApiEnterpriseHost();
        }

        // Fake-server additions on top of the Host's wiring.
        services.TryAddSingleton<SinkCatalog>();
        services.TryAddSingleton<PipelineDraftStore>();
        services.TryAddSingleton<PipelineSinkInstanceStore>();
        // Edition envelope as a MUTABLE holder, not the immutable record. The server
        // always boots Community (no activation is the honest default — demo mode is a
        // watermark, not a paid edition). A successful activation swaps the held
        // envelope to the activated edition; GET /api/system/edition-capabilities and
        // the admin summary both read through the holder, so the activated edition
        // survives a reload of the same process and every tenant's edition reads the
        // activated label. The OSS default with no activation stays Community /
        // paidSurfacesAvailable:false.
        services.TryAddSingleton(_ => new EditionCapabilityState(EditionCapabilities.Community));

        // License activation (the OSS-safe ILicenseActivation seam) as a process-wide
        // singleton. The OSS host wires the WaitingLicenseActivation stub: it has no
        // verifier, so it can activate nothing and the server stays waiting — the honest
        // Community default. A paid host swaps this single registration for the engine
        // LicenseActivationService (which implements the SAME interface) and gets real
        // verification; every other line of host wiring is identical. No engine, no NSec,
        // no minter enters the OSS package because nothing here references MMP.Licensing.
        services.AddSingleton<MMP.Herald.Licensing.ILicenseActivation, WaitingLicenseActivation>();

        // NOTE: the OSS host installs no license-aware tenant admission policy. That gate
        // lives in the licensing engine (MMP.Licensing) and is a paid-host concern. The
        // OSS host is single-tenant: the seed tenant needs no admission gate, so there is
        // nothing to lock and no engine type to reference.

        // Version visibility + update availability. The feed owns its own HttpClient with
        // the configured per-request timeout; the advisor caches one answer for the process
        // lifetime. Both are fail-soft, so an offline demo box behaves like an online one
        // that happens to be current. See docs/design/version-visibility.md.
        services.TryAddSingleton<Versioning.INuGetVersionFeed>(sp =>
            new Versioning.NuGetFlatContainerFeed(
                sp.GetRequiredService<IOptions<FakeServerOptions>>().Value.UpdateCheck.Timeout));
        services.TryAddSingleton<Versioning.IVersionAdvisor>(sp => new Versioning.VersionAdvisor(
            feed: sp.GetRequiredService<Versioning.INuGetVersionFeed>(),
            options: sp.GetRequiredService<IOptions<FakeServerOptions>>().Value.UpdateCheck,
            coreVersion: Versioning.RunningVersions.HeraldCore,
            toolVersion: Versioning.RunningVersions.Tool));

        // HttpContextAccessor lets the broadcaster read the X-Herald-Origin-Tab header off the
        // ambient request so the SSE envelope can carry the originating SPA tab's token. Per
        // Jared wave-2 intent-confirmation amendment A1: the originating tab dedups self-echoes
        // by matching its own token against the inbound envelope, avoiding a redundant GET.
        services.AddHttpContextAccessor();

        // IPipelineConfigPersister is a shared service used by BOTH the pipeline-admin
        // decorator (after pipeline CRUD) and the live-viewer admin decorator (after
        // identity-touching live-viewer mutations). Registering as a singleton breaks the
        // would-be service-graph cycle between the two decorators — each depends on this
        // standalone surface, not on the other.
        services.AddSingleton<IPipelineConfigPersister>(sp =>
        {
            var environment = sp.GetRequiredService<IHostEnvironment>();
            var optionsValue = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<FakeServerOptions>>().Value;
            var bootstrapDir = PipelineConfigPaths.ResolveDataDirectory(
                environment.ContentRootPath,
                optionsValue.Demo.PipelineConfigDataDirectory);
            var storageOptions = StorageJsonOptions.ForStorage(
                sp.GetRequiredService<System.Text.Json.JsonSerializerOptions>());
            // Coordinator is resolved lazily so the persister + coordinator
            // graph can compose without a cycle: persister depends on
            // coordinator, coordinator depends on a Func<LivePipelineHost>,
            // LivePipelineHost depends on neither (it owns the live pipeline
            // and is driven entirely by IHostedService lifecycle).
            return new PipelineConfigPersister(
                store: sp.GetRequiredService<InMemoryTenantStore>(),
                dataDirectory: bootstrapDir,
                jsonOptions: storageOptions,
                logger: sp.GetRequiredService<ILogger<PipelineConfigPersister>>(),
                rebuildCoordinator: sp.GetService<IPipelineRebuildCoordinator>());
        });

        // --- Real Herald.OSS pipeline wiring -------------------------------
        //
        // The DemoApp's "real pipeline" architecture per
        // project_demoapp_real_pipeline_architecture (2026-05-23):
        //
        //   LogEventSource (Fake | Outside)
        //       │
        //       ▼
        //   LivePipelineHost — owns the live QuickLogResult; drains Source
        //       into the pipeline; rebuilt by the coordinator on bootstrap
        //       mutations that change runtime-relevant fields.
        //       │
        //       ├─► ConsoleSink
        //       └─► HttpJsonLogSink ─► POST /api/logs/sse-publish ─► SSE buffer
        //
        // PipelineRebuildCoordinator listens for bootstrap mutations through
        // the persister's optional callback; on a runtime-relevant diff it
        // builds a fresh QuickLogBuilder via PipelineBootstrapToBuilder and
        // hands it to LivePipelineHost.RebuildAsync (which calls
        // QuickLogResult.RebuildFrom -> HotReloadBootstrap.Reload -> the
        // SwappableLogger's atomic inner-pipeline swap).
        // ILogLevelRegistry — Herald.OSS's level registry is normally built
        // inside QuickLogBuilder.Build, but LogEventSource needs to resolve
        // level names at construction time. Seed the DI registry from the
        // seed pipeline's bootstrap so the NAMES that flow through Fake-mode
        // emissions match the NAMES the live pipeline registers via
        // PipelineBootstrapToBuilder.WithCustomLevel. Without this seeding the
        // DI registry carries Herald.OSS's short DisplayNames ("Info"/"Warn")
        // and the SSE wire shows those instead of the bootstrap NAMES
        // ("Information"/"Warning") the SPA's levelsByName lookup expects.
        //
        // Resolved lazily: the factory runs on first GetRequiredService call
        // which is when LogEventSource constructs, which happens after the
        // DemoSeedStartupApplier hosted-service has populated the seed
        // pipeline in InMemoryTenantStore.
        services.TryAddSingleton<MMP.Herald.Levels.ILogLevelRegistry>(sp =>
            SeedLogLevelRegistryFromBootstrap(sp));

        // The Fake/Outside source emits TENANT-tagged events so the live host routes
        // each to its tenant's pipeline. Seed the source's default tenant from the
        // configured seed tenant so the single-tenant DemoApp tags every Fake event for
        // the seed tenant (the N=1 case). A two-tenant proof overrides FakeTenants.
        //
        // Register as IOptions<LogEventSourceOptions> — NOT a bare LogEventSourceOptions —
        // because LogEventSource consumes IOptions<LogEventSourceOptions>. A bare singleton
        // is invisible to the options system: IOptions<LogEventSourceOptions> would then
        // resolve a DEFAULT-constructed instance whose SeedTenant is null, the source would
        // tag every Fake/Outside event for HeraldTenant.Default ("default"), and the live
        // host (which keys its only pipeline under the seed tenant "acme") would drop every
        // event at RouteOne's "no live pipeline" branch — a silent no-feed behind a green
        // health probe. Options.Create binds the populated instance to the interface the
        // consumer actually asks for. Resolved lazily so FakeServerOptions is fully
        // configured before SeedTenantId is read.
        services.TryAddSingleton<IOptions<LogEventSourceOptions>>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<FakeServerOptions>>().Value;
            return Microsoft.Extensions.Options.Options.Create(new LogEventSourceOptions
            {
                FakeMinInterval = opts.Demo.SyntheticLogFeedMinInterval,
                FakeMaxInterval = opts.Demo.SyntheticLogFeedMaxInterval,
                SeedTenant = MMP.Herald.Quick.HeraldTenant.Normalize(opts.Demo.SeedTenantId.Value),
                // OSS host is single-tenant: the seed tenant is the N=1 case, so no
                // round-robin tenant set. (The two-tenant Pro demo is a paid-host concern.)
                FakeTenants = null,
            });
        });
        services.TryAddSingleton<LogEventSource>();
        services.TryAddSingleton<ILogEventSource>(sp => sp.GetRequiredService<LogEventSource>());
        services.AddHostedService(sp => sp.GetRequiredService<LogEventSource>());

        // The live host runs ONE pipeline per tenant the source yields. The OSS host
        // brings up the single seed tenant from its stored bootstrap — the single-tenant
        // DemoApp, the tokenless first impression that must never break. (The two-tenant
        // gated Pro source is a paid-host concern and is not wired here.)
        services.TryAddSingleton<ILiveTenantSource>(sp =>
            ActivatorUtilities.CreateInstance<SeedLiveTenantSource>(sp));

        // Demo tagging: every emitted event carries the watermark when demo mode is in
        // effect (host demo-mode OR an active license that grants demo-watermark). The
        // source reads live license state so an activated IssuedDemo token turns tagging
        // on without a restart.
        services.TryAddSingleton<IDemoModeTagSource>(sp => new DemoModeTagSource(
            demoModeHost: sp.GetRequiredService<IOptions<FakeServerOptions>>().Value.EnableDemoMode,
            activation: sp.GetRequiredService<MMP.Herald.Licensing.ILicenseActivation>()));

        // Multi-format ingest (10 wire formats). The dispatcher sniffs the eight
        // JSON formats, accepts an explicit hint for the two TEXT formats, and
        // falls back to the Herald-native parser so the loopback + default
        // producer contract is untouched. The current-minimum-level provider
        // resolves OTLP's unspecified severity to the live pipeline floor.
        services.TryAddSingleton<Ingest.ICurrentMinimumLevelProvider, Ingest.BootstrapCurrentMinimumLevelProvider>();
        services.TryAddSingleton<Ingest.IngestDispatcher>(sp => new Ingest.IngestDispatcher(
            sp.GetRequiredService<MMP.Herald.Levels.ILogLevelRegistry>(),
            sp.GetRequiredService<Ingest.ICurrentMinimumLevelProvider>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Herald.RestApi.FakeServer.Ingest")));

        services.TryAddSingleton<LoopbackUrlState>();
        services.TryAddSingleton<LivePipelineHost>();
        services.AddHostedService(sp => sp.GetRequiredService<LivePipelineHost>());

        services.AddSingleton<IPipelineRebuildCoordinator>(sp =>
            new PipelineRebuildCoordinator(
                liveHostAccessor: sp.GetRequiredService<LivePipelineHost>,
                loopbackUrlAccessor: () => sp.GetRequiredService<LoopbackUrlState>().Get(),
                logger: sp.GetRequiredService<ILogger<PipelineRebuildCoordinator>>()));

        // Decorator chain for IPipelineAdminApi:
        //   JsonPersistingPipelineAdmin  ⟶  InMemoryPipelineAdmin (via host registration)
        // The pipeline-admin decorator persists Pipeline.ConfigJson to the bootstrap file
        // after every successful mutation. We hand-roll the decoration (rather than pull
        // in Scrutor) to stay consistent with the existing ILiveViewerAdminApi wiring and
        // to keep the package dependency surface minimal.
        services.Replace(ServiceDescriptor.Singleton<IPipelineAdminApi>(sp =>
        {
            var inner = new InMemoryPipelineAdmin(sp.GetRequiredService<InMemoryTenantStore>());
            return new JsonPersistingPipelineAdmin(
                inner: inner,
                persister: sp.GetRequiredService<IPipelineConfigPersister>(),
                // Same optional coordinator the persister gets: a pipeline delete
                // routes through it to tear down the tenant's live pipeline, symmetric
                // with a mutation rebuilding it.
                rebuildCoordinator: sp.GetService<IPipelineRebuildCoordinator>());
        }));

        // Decorator chain for ILiveViewerAdminApi:
        //   ConfigChangeBroadcaster (SSE)  ⟶  JsonPersistingLiveViewerAdmin (disk)  ⟶  InMemory (state)
        // The disk decorator now routes per Steve's rule 7 in the bootstrap/chrome split
        // memory doc: chrome-only writes for style/active, bootstrap mutations through
        // IPipelineConfigPersister for Create/Delete/Reorder/SetMin/SetFlightRecorder.
        services.Replace(ServiceDescriptor.Singleton<ILiveViewerAdminApi>(sp =>
        {
            var inMemoryStore = sp.GetRequiredService<InMemoryTenantStore>();
            var environment = sp.GetRequiredService<IHostEnvironment>();
            var wireJsonOptions = sp.GetRequiredService<System.Text.Json.JsonSerializerOptions>();
            var optionsValue = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<FakeServerOptions>>().Value;
            var chromeDirectory = LiveViewerStatePaths.ResolveDataDirectory(
                environment.ContentRootPath,
                optionsValue.Demo.LiveViewerDataDirectory);

            ILiveViewerAdminApi pipeline = new InMemoryLiveViewerAdmin(inMemoryStore);
            pipeline = new JsonPersistingLiveViewerAdmin(
                inner: pipeline,
                store: inMemoryStore,
                bootstrapPersister: sp.GetRequiredService<IPipelineConfigPersister>(),
                chromeDirectory: chromeDirectory,
                // Use storage-specific options so operator-typed dictionary keys in the
                // chrome file (level / category / enricher names) round-trip verbatim
                // without the wire layer's camelCase transform.
                jsonOptions: StorageJsonOptions.ForStorage(wireJsonOptions),
                logger: sp.GetRequiredService<ILogger<JsonPersistingLiveViewerAdmin>>());
            pipeline = new LiveViewerConfigChangeBroadcaster(
                inner: pipeline,
                buffer: sp.GetRequiredService<EventStreamBuffer>(),
                store: inMemoryStore,
                httpContextAccessor: sp.GetService<IHttpContextAccessor>());
            return pipeline;
        }));

        if (options.EnableDemoMode)
        {
            services.AddTransient<IStartupFilter, DemoPrincipalStartupFilter>();
            // 2026-05-24: SyntheticLogFeed retired. Its 7-level weighted-mix
            // generator moved into LogEventSource (Demo/LogEventSource.cs)
            // Fake mode, which now feeds the real Herald pipeline end-to-end
            // rather than pushing directly to the SSE buffer. The
            // DemoOptions.EnableSyntheticLogFeed flag is intentionally kept
            // (defaults to true) so existing test fixtures that set it to
            // false continue to compile; the flag itself is now a no-op
            // because the real pipeline replaces what the old feed provided.
            // Boot-time hosted-service ordering (registration order = StartAsync order):
            //   1. DemoSeedStartupApplier — lays down baseline tenants/pipelines with the
            //      seeded bootstrap (DefaultPipelineConfigJson) and the seeded chrome.
            //   2. PipelineConfigHydrator — overlays operator-saved bootstrap files on top,
            //      replacing Pipeline.ConfigJson where a disk file exists.
            //   3. LiveViewerStateHydrator — joins the (now-final) bootstrap with the chrome
            //      file, producing the in-memory wire LiveViewerState shape.
            services.AddHostedService<DemoSeedStartupApplier>();
        }

        // Pipeline-config hydrator runs after the seeder; chrome hydrator runs last.
        services.AddHostedService<PipelineConfigHydrator>();
        services.AddHostedService<LiveViewerStateHydrator>();

        return services;
    }

    /// <summary>
    /// Maps the fake server's endpoints — the Host's full surface plus the fake's additions
    /// (<c>/api/sinks</c>, <c>/api/system/edition-capabilities</c>, <c>/api/pipeline/catalog</c>,
    /// <c>/api/pipeline/{name}/publish</c>, <c>/api/logs/stream</c>).
    /// </summary>
    public static IEndpointRouteBuilder MapHeraldFakeServer(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Host endpoints first; the fake's additions either layer over them or extend them.
        app.MapHeraldRestApi();

        // Enterprise endpoints only when the surface is wired — see the
        // EnableEnterpriseSurface note in AddHeraldFakeServer. The options
        // singleton is registered there, so it is always resolvable here.
        var options = app.ServiceProvider
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<FakeServerOptions>>().Value;
        if (options.EnableEnterpriseSurface)
        {
            app.MapHeraldRestApiEnterprise();
        }

        // Fake-server additions.
        app.MapSinkCatalogEndpoints();
        app.MapEditionCapabilityEndpoints();
        // 2026-08-01: version visibility — GET /api/system/update-check reports the running
        // Herald.OSS + tool versions, whether newer ones are published, and the exact
        // update command. See VersionEndpoints for the per-route xmldoc.
        app.MapVersionEndpoints();
        // 2026-05-26: license-activation — POST /api/system/license/activate is
        // the waiting → activated transition the SPA calls with a client-submitted
        // token. Verifies via Jared's LicenseActivationService, seeds the process
        // cap-set + installs the tenant admission policy, maps failure to a 400
        // ProblemDetails. See LicenseActivationEndpoints for the per-route xmldoc.
        app.MapLicenseActivationEndpoints();
        app.MapPipelinePublishEndpoints();
        app.MapPipelineSinkInstanceEndpoints();
        app.MapLogStreamEndpoints();
        // 2026-05-23: dashboard-push — diagnostic mode PUT for the Live View Simulate pill.
        app.MapDiagnosticModeEndpoints();
        // 2026-05-23: dashboard-jsx push — warm-start snapshot for the Live Viewer JSX feed.
        app.MapRecentLogsEndpoints();
        // 2026-05-23: real-pipeline architecture — POST /api/logs/incoming for
        // external producers + POST /api/logs/sse-publish for the HttpJsonLogSink
        // loopback. See LogIngestEndpoints for the per-endpoint xmldoc.
        app.MapLogIngestEndpoints();
        // 2026-05-24: consolidated level-mutation contract — PUT /api/tenants/
        // {t}/pipelines/{p}/levels takes the full desired list + min-pointer in
        // one atomic request per project-level-mutation-wire-contract.
        app.MapConsolidatedLevelEndpoints();
        // 2026-05-24: sink-instance CRUD — POST/PUT/DELETE on
        // /api/tenants/{t}/pipelines/{p}/sinks/{sinkId?} for the SPA's
        // add-from-left-panel flow + GET /api/sinks/{kindKey}/config-schema.
        app.MapSinkMutationEndpoints();
        // 2026-05-24: programmable-logger catalog — GET /api/pipeline/loggers/catalog
        // returns the operator-addable logger kinds (FlightRecorder in Community;
        // CircuitBreaker/Retry/DurableBuffer/Fallback when Pro is loaded).
        app.MapLoggerCatalogEndpoints();
        // 2026-05-24: logger-instance CRUD — POST/DELETE on
        // /api/tenants/{t}/pipelines/{p}/loggers/{kind?} for the SPA's
        // drag-to-add and delete-from-chain flow on the Pipeline page.
        app.MapLoggerMutationEndpoints();
        // FINDING 1 (chaos pass): readable pipeline health so a build fault / crashed drain
        // is observable instead of a green control plane over a dead pipeline. Reads the
        // LivePipelineHost's own health snapshot; 503 when Faulted, 200 otherwise.
        app.MapPipelineHealthEndpoints();
        // 2026-05-26: Pro wave-3 admin-summary — GET /api/admin/tenants returns the RICH
        // per-tenant summary the admin SPA dashboard reads (id/name/edition/demoMode/
        // sinks[]/pipeline/health), composed server-side from the live host + tenant store
        // + bootstrap-sink codec + edition/demo state. The narrow Contracts Tenant DTO on
        // /api/tenants is left untouched (stable public contract); this is a FakeServer-local
        // summary DTO. See AdminTenantSummaryEndpoints for the composition + per-field xmldoc.
        app.MapAdminTenantSummaryEndpoints();

        return app;
    }

    /// <summary>
    /// Builds an <see cref="MMP.Herald.Levels.ILogLevelRegistry"/> seeded
    /// from the seed pipeline's bootstrap NAMES so the registry's
    /// <c>DisplayName</c>s match what the live pipeline registers via
    /// <see cref="Demo.PipelineBootstrapToBuilder"/>. Falls back to
    /// <see cref="MMP.Herald.Levels.LogLevelRegistry.CreateDefault"/> when
    /// the seed pipeline is not yet in the store (boot race before the
    /// hydrators ran) or when its config JSON is empty / malformed.
    /// </summary>
    /// <remarks>
    /// Each bootstrap NAME becomes a <see cref="MMP.Herald.Levels.LogLevel"/>
    /// with <c>Key = name.ToLowerInvariant()</c> and
    /// <c>DisplayName = name</c>. Mirrors the same translation
    /// <see cref="Demo.PipelineBootstrapToBuilder.NameToKey"/> applies, so
    /// the DI registry and the pipeline registry agree on every key while
    /// the wire carries the operator-facing display name.
    /// </remarks>
    private static MMP.Herald.Levels.ILogLevelRegistry SeedLogLevelRegistryFromBootstrap(
        IServiceProvider sp)
    {
        var store = sp.GetRequiredService<Herald.RestApi.Testing.InMemoryTenantStore>();
        var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<FakeServerOptions>>().Value;
        var jsonOptions = sp.GetRequiredService<System.Text.Json.JsonSerializerOptions>();

        // Primary: the operator's hydrated bootstrap (custom levels survive a restart).
        var bootstrap = ReadSeedBootstrapOrNull(store, options.Demo.SeedTenantId, options.Demo.SeedPipelineId, jsonOptions);

        // Fallback on the BOOT RACE: this registry is resolved when LogEventSource (a hosted
        // service registered BEFORE DemoSeedStartupApplier) constructs, so the store is still
        // empty here on the first resolve. The old fallback was LogLevelRegistry.CreateDefault(),
        // whose keys are the LONG canonical forms (information/warning/verbose) and which omits
        // Fatal entirely. But the live pipeline registers its levels via
        // PipelineBootstrapToBuilder.NameToKey — SHORT keys (info/warn/trace/fatal) — and the
        // http_json loopback sink emits those short keys as `level_key`. A DI registry on the
        // long-key set silently drops every loopback POST at LogEventJsonParser.GetByKeyOrNull,
        // so the live feed shows nothing even though the pipeline drained the event. Falling back
        // to the SAME seed constant the seeder itself parses (DemoSeeder.DefaultPipelineConfigJson)
        // keeps the DI registry's keys in lockstep with the pipeline's, regardless of hosted-
        // service start order. One literal is the source of truth for both halves.
        bootstrap ??= ParseDefaultSeedBootstrapOrNull(jsonOptions);
        if (bootstrap is null || bootstrap.Levels.Count == 0)
        {
            return MMP.Herald.Levels.LogLevelRegistry.CreateDefault();
        }

        return BuildRegistryFromLevelNames(bootstrap.Levels);
    }

    /// <summary>
    /// Builds a level registry from a bootstrap's level NAMES, mapping each through
    /// <see cref="Demo.PipelineBootstrapToBuilder.NameToKey"/> so the DI registry's keys match
    /// exactly what the live pipeline registers (and what the http_json sink emits as
    /// <c>level_key</c>). One mapping shared by the store-read path and the seed-constant fallback.
    /// </summary>
    private static MMP.Herald.Levels.LogLevelRegistry BuildRegistryFromLevelNames(
        System.Collections.Generic.IReadOnlyList<string> names)
    {
        var registry = new MMP.Herald.Levels.LogLevelRegistry();
        foreach (var name in names)
        {
            registry.Register(new MMP.Herald.Levels.LogLevel(
                Demo.PipelineBootstrapToBuilder.NameToKey(name), name));
        }
        return registry;
    }

    /// <summary>
    /// Parses the seed bootstrap constant (<see cref="Seeds.DemoSeeder.DefaultPipelineConfigJson"/>)
    /// into a normalized <see cref="Storage.PipelineBootstrap"/>. This is the boot-race fallback
    /// for the level registry: it does not touch the store, so it is correct before the seeder
    /// runs. Returns null only if the constant ever fails to parse (a compile-time-stable literal,
    /// so effectively never) — the caller then drops to <c>CreateDefault</c>.
    /// </summary>
    private static Storage.PipelineBootstrap? ParseDefaultSeedBootstrapOrNull(
        System.Text.Json.JsonSerializerOptions jsonOptions)
    {
        try
        {
            var raw = System.Text.Json.JsonSerializer.Deserialize<Storage.PipelineBootstrap>(
                Seeds.DemoSeeder.DefaultPipelineConfigJson, jsonOptions);
            return raw is null ? null : Storage.PipelineBootstrapNormalizer.Normalize(raw);
        }
        catch
        {
            return null;
        }
    }

    private static Herald.RestApi.FakeServer.Storage.PipelineBootstrap? ReadSeedBootstrapOrNull(
        Herald.RestApi.Testing.InMemoryTenantStore store,
        TenantId tenant,
        PipelineId pipeline,
        System.Text.Json.JsonSerializerOptions jsonOptions)
    {
        try
        {
            foreach (var p in store.SnapshotPipelines(tenant))
            {
                if (p.Id == pipeline && !string.IsNullOrWhiteSpace(p.ConfigJson))
                {
                    var raw = System.Text.Json.JsonSerializer.Deserialize<Herald.RestApi.FakeServer.Storage.PipelineBootstrap>(
                        p.ConfigJson, jsonOptions);
                    return raw is null
                        ? null
                        : Herald.RestApi.FakeServer.Storage.PipelineBootstrapNormalizer.Normalize(raw);
                }
            }
        }
        catch
        {
            // Boot race or malformed config — fall back to default registry.
        }
        return null;
    }
}

/// <summary>
/// Hosted service that runs the demo seeds + prints the safety banner the first time the host
/// starts. Idempotent: running twice does not duplicate state because the underlying stores
/// accept replace semantics for the seeded ids.
/// </summary>
internal sealed class DemoSeedStartupApplier : IHostedService
{
    private readonly InMemoryTenantStore _tenants;
    private readonly InMemoryComponents _components;
    private readonly SinkCatalog _sinks;
    private readonly PipelineSinkInstanceStore _sinkInstances;
    private readonly System.Text.Json.JsonSerializerOptions _jsonOptions;
    private readonly Microsoft.Extensions.Options.IOptions<FakeServerOptions> _options;
    private readonly Microsoft.Extensions.Logging.ILogger<DemoSeedStartupApplier> _logger;

    public DemoSeedStartupApplier(
        InMemoryTenantStore tenants,
        Herald.RestApi.IComponentsApi components,
        SinkCatalog sinks,
        PipelineSinkInstanceStore sinkInstances,
        System.Text.Json.JsonSerializerOptions jsonOptions,
        Microsoft.Extensions.Options.IOptions<FakeServerOptions> options,
        Microsoft.Extensions.Logging.ILogger<DemoSeedStartupApplier> logger)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(sinks);
        ArgumentNullException.ThrowIfNull(sinkInstances);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        if (components is not InMemoryComponents inMemory)
        {
            // The fake explicitly composes against the in-memory double. If a consumer swaps the
            // registration we don't have the RegisterKind surface; fail loudly rather than silently
            // drop the catalog seed.
            throw new InvalidOperationException(
                "AddHeraldFakeServer expects the IComponentsApi registration to be InMemoryComponents.");
        }

        _tenants = tenants;
        _components = inMemory;
        _sinks = sinks;
        _sinkInstances = sinkInstances;
        _jsonOptions = jsonOptions;
        _options = options;
        _logger = logger;
    }

    public System.Threading.Tasks.Task StartAsync(System.Threading.CancellationToken cancellationToken)
    {
        var opts = _options.Value;
        DemoSeeder.Apply(_tenants, _components, _sinks, _sinkInstances, opts.Demo);

        // OSS host: single seed tenant only. The two-tenant Pro seed is a paid-host
        // concern (it depends on the licensing engine's multi-tenant gate) and is not
        // applied here.

        if (opts.Demo.PrintStartupBanner)
        {
            PrintBanner(opts);
        }

        return System.Threading.Tasks.Task.CompletedTask;
    }

    public System.Threading.Tasks.Task StopAsync(System.Threading.CancellationToken cancellationToken) =>
        System.Threading.Tasks.Task.CompletedTask;

    private void PrintBanner(FakeServerOptions opts)
    {
        const string Bar = "----------------------------------------------------------------------";
        _logger.LogInformation(Bar);
        _logger.LogInformation("Herald.RestApi.FakeServer running in DEMO MODE");
        _logger.LogInformation("  Tenant seeded:    {Tenant}", opts.Demo.SeedTenantId.Value);
        _logger.LogInformation("  Pipeline seeded:  {Pipeline}", opts.Demo.SeedPipelineId.Value);
        _logger.LogInformation("  Synthetic feed:   {State}", opts.Demo.EnableSyntheticLogFeed ? "ON" : "OFF");
        _logger.LogInformation("  Authentication:   OFF (static admin principal)");
        _logger.LogInformation("  Persistence:      Live Viewer state -> {Dir}", "data/live-viewer");
        _logger.LogInformation("  Real data:        NONE");
        _logger.LogInformation(Bar);
    }
}
