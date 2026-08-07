using System;
using System.Collections.Generic;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Herald.Sinks.HttpJson.Providers;

namespace Herald.RestApi.FakeServer.Seeds;

/// <summary>
/// Applies demo-mode seeds to the in-memory stores. Idempotent — running it twice produces the
/// same state because the underlying stores accept replace semantics on duplicate ids.
/// </summary>
/// <remarks>
/// <para>
/// What gets seeded:
/// </para>
/// <list type="bullet">
///   <item><description>The configurable seed tenant (default <c>"acme"</c>) plus its default pipeline and sink instances.</description></item>
///   <item><description>A small loaded-sink catalog: <c>herald.console</c>, <c>herald.text-file</c>, <c>herald.json-file</c>, <c>herald.otlp</c>, <c>http_json</c>.</description></item>
///   <item><description>One advertised sink (<c>MMP.Herald.Sinks.Datadog</c>) so the install-dialog flow has a target.</description></item>
///   <item><description>Component-catalog entries for every loaded sink plus a representative enricher and filter.</description></item>
///   <item><description>Four configured sink INSTANCES per seeded pipeline (console loaded, live-feed http_json loaded, text-file loaded, Datadog advertised) so the Dashboard's <c>pipelineEditStore.sinks</c> hydrates against a realistic mix — and so the operator can SEE the HTTP sink that feeds the live view.</description></item>
///   <item><description>Per-pipeline Live Viewer state — Serilog's six levels (Fatal, Error, Warning, Information, Debug, Verbose), zero categories (Herald.OSS ships none; the viewer's Categories panel fills from the live feed), and the live-viewer enricher panel as the FIELD expansion of the seven Core enricher classes (machine_name / process_id / thread_id / correlation_id active; the rest inactive). The bootstrap enrichers[] keeps the CLASS names that drive execution; the panel keys on the emitted field.</description></item>
/// </list>
/// </remarks>
public static class DemoSeeder
{
    /// <summary>
    /// Seeds the supplied stores with the demo-mode defaults.
    /// </summary>
    public static void Apply(
        InMemoryTenantStore tenants,
        InMemoryComponents components,
        SinkCatalog sinks,
        PipelineSinkInstanceStore sinkInstances,
        DemoOptions options)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(sinks);
        ArgumentNullException.ThrowIfNull(sinkInstances);
        ArgumentNullException.ThrowIfNull(options);

        var seedTime = DateTimeOffset.UtcNow;

        // Catalog must be populated BEFORE instances are seeded so BootstrapSinkCodec
        // can resolve Registered + Status from the live catalog at seed time. The old
        // ordering (catalog after) left every seeded instance with Status="advertised"
        // and Registered=false, which was wrong for console and live-feed.
        SeedSinkCatalog(sinks);

        SeedTenantPipelineAndSinks(
            tenants,
            sinkInstances,
            sinks,
            options.SeedTenantId,
            options.SeedTenantDisplayName,
            options.SeedPipelineId,
            options.SeedPipelineDisplayName,
            seedTime);

        SeedComponentCatalog(components);
    }

    /// <summary>
    /// Seeds the two Pro companies (Company A + Company B) into the store so
    /// <c>GET /api/admin/tenants</c> lists them with their DISTINCT sinks. Each company's
    /// pipeline carries the SAME per-tenant bootstrap the live <see cref="Demo.TwoTenantLiveSource"/>
    /// builds — one shape, the store view and the live view agree on the sink leaf.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The companies are seeded in the WAITING state: present in the store (so the admin
    /// summary lists them with their sinks), but the live host has NOT yet built their
    /// pipelines (they are gated on the multi-tenant grant). The summary's <c>live</c> flag
    /// therefore reads false until activation brings them up — the honest answer.
    /// </para>
    /// <para>
    /// No-op unless <see cref="DemoOptions.LiveSource"/> is
    /// <see cref="DemoLiveSource.TwoTenantPro"/>. The single-tenant demo seeds only its seed
    /// tenant via <see cref="Apply"/>.
    /// </para>
    /// </remarks>
    public static void SeedProTenants(
        InMemoryTenantStore tenants,
        SinkCatalog sinks,
        PipelineSinkInstanceStore sinkInstances,
        DemoOptions options,
        System.Text.Json.JsonSerializerOptions storageJsonOptions)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        ArgumentNullException.ThrowIfNull(sinks);
        ArgumentNullException.ThrowIfNull(sinkInstances);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(storageJsonOptions);

        if (options.LiveSource != DemoLiveSource.TwoTenantPro)
        {
            return;
        }

        // Catalog first so the codec resolves Registered + Status when the instance
        // read-model is derived (same ordering Apply uses for the seed tenant).
        SeedSinkCatalog(sinks);

        var seedTime = DateTimeOffset.UtcNow;
        SeedOneProTenant(tenants, sinkInstances, sinks, options.ProTenants.CompanyA, storageJsonOptions, seedTime);
        SeedOneProTenant(tenants, sinkInstances, sinks, options.ProTenants.CompanyB, storageJsonOptions, seedTime);
    }

    private static void SeedOneProTenant(
        InMemoryTenantStore tenants,
        PipelineSinkInstanceStore sinkInstances,
        SinkCatalog catalog,
        ProTenantSpec company,
        System.Text.Json.JsonSerializerOptions storageJsonOptions,
        DateTimeOffset seedTime)
    {
        var tenantId = new TenantId(company.TenantId);
        var pipelineId = new PipelineId("default");

        // The SAME per-company bootstrap the live source builds: shared topology + this
        // company's distinct named sink + its tenant-attributed loopback. One shape — the
        // store view and the live view cannot disagree on the sink leaves.
        var bootstrap = Demo.TwoTenantLiveSource.SharedBootstrapWithNamedSink(
                company.SinkName, MMP.Herald.Quick.HeraldTenant.Normalize(company.TenantId), withLoopback: true)
            with { Name = pipelineId.Value };
        var configJson = System.Text.Json.JsonSerializer.Serialize(bootstrap, storageJsonOptions);

        tenants.SeedTenant(tenantId, company.DisplayName, seedTime);
        tenants.SeedPipeline(
            tenantId, pipelineId, company.DisplayName + " Pipeline",
            PipelineStatus.Running, configJson, seedTime);

        // Sink-instance read-model derived from the SAME bootstrap sinks[] — one literal in,
        // the instance view out, identical to the seed-tenant path.
        SeedSinkInstancesFromConfig(sinkInstances, catalog, tenantId, pipelineId, configJson);

        // Live-viewer state: project the Pro tenant's OWN bootstrap NAME arrays into the
        // in-memory PipelineLiveViewerState — the same step the seed tenant gets via
        // SeedLiveViewerState. Without this the Pro tenants' live-viewer state stays empty
        // (the seed-tenant-only seed never ran for them), so GET /levels read an empty list
        // and the per-tenant Live Viewer hydrated with 0 entries. The LiveViewerStateHydrator's
        // no-chrome path only re-points min-level / flight-recorder; it does NOT rebuild the
        // level/category/enricher lists, so the lists must be seeded HERE for a non-seed tenant
        // to hydrate with its bootstrap levels.
        SeedLiveViewerStateFromBootstrap(tenants, tenantId, pipelineId, bootstrap);
    }

    /// <summary>
    /// Projects a pipeline's BOOTSTRAP NAME arrays into the in-memory
    /// <see cref="Testing.PipelineLiveViewerState"/> levels / categories / enrichers. Used
    /// for tenants whose live-viewer state is not hand-seeded by the seed-tenant path
    /// (the Pro companies). Mirrors <see cref="SeedLiveViewerState"/>'s shape but reads
    /// identity off the bootstrap so the store view and the bootstrap can never disagree.
    /// </summary>
    /// <remarks>
    /// Levels carry 1-based priority by array order (index + 1), default grey style; the
    /// operator restyles later via the chrome path. Enrichers expand the bootstrap CLASS
    /// names to their emitted FIELD names through the single <see cref="Demo.EnricherFieldMap"/>
    /// expansion — the same bridge the seed path and the hydrator use — so the panel keys
    /// on the wire field-name end to end. The minimum-level pointer resolves to the named
    /// level's 1-based priority, or the last (most-verbose) level when the name is absent.
    /// </remarks>
    private static void SeedLiveViewerStateFromBootstrap(
        InMemoryTenantStore tenants,
        TenantId tenantId,
        PipelineId pipelineId,
        PipelineBootstrap bootstrap)
    {
        var levels = BuildLevelsFromNames(bootstrap.Levels);
        var enrichers = BuildEnrichersFromClassNames(bootstrap.Enrichers);
        var minPriority = ResolveMinPriority(bootstrap.Levels, bootstrap.MinimumLevel);

        tenants.SeedLiveViewerState(tenantId, pipelineId, seed =>
        {
            seed.WithLevels(levels);
            // Categories: the bootstrap ships none for the Pro demo; project whatever it
            // carries (empty today) so the panel matches the bootstrap exactly.
            seed.WithCategories(BuildCategoriesFromNames(bootstrap.Categories));
            seed.WithEnrichers(enrichers);
            if (minPriority is int p)
            {
                seed.WithMinLevelPriority(p);
            }
            // FlightRecorder is not armed for the Pro seed — loggers[] is the sole source of
            // truth and the shared bootstrap ships only the fan-out marker.
        });
    }

    private static LevelDto[] BuildLevelsFromNames(IReadOnlyList<string> names)
    {
        var dtos = new LevelDto[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            dtos[i] = new LevelDto(new LevelId(name), name, i + 1, DefaultSeedLevelStyle);
        }
        return dtos;
    }

    private static CategoryDto[] BuildCategoriesFromNames(IReadOnlyList<string> names)
    {
        var dtos = new CategoryDto[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            dtos[i] = new CategoryDto(
                new CategoryId(name), name,
                new CategoryStyle("#A3A3A3", null, false, false, false, false),
                Active: false);
        }
        return dtos;
    }

    private static EnricherDto[] BuildEnrichersFromClassNames(IReadOnlyList<string> classNames)
    {
        var fields = Demo.EnricherFieldMap.ExpandClasses(classNames);
        var dtos = new EnricherDto[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            dtos[i] = new EnricherDto(
                new EnricherId(field.WireKey),
                field.WireKey,
                new EnricherStyle(field.DefaultColor, null, false, false, false, false),
                Active: field.ActiveByDefault);
        }
        return dtos;
    }

    /// <summary>
    /// Resolves the 1-based priority of the bootstrap's minimumLevel name pointer, or the
    /// last (most-verbose) level when the pointer is null / absent from the level list.
    /// Returns null only when the level list itself is empty (no floor to point at).
    /// </summary>
    private static int? ResolveMinPriority(IReadOnlyList<string> levels, string? minimumLevel)
    {
        if (levels.Count == 0)
        {
            return null;
        }
        for (var i = 0; i < levels.Count; i++)
        {
            if (string.Equals(levels[i], minimumLevel, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }
        return levels.Count; // most-permissive fallback: the last level
    }

    private static readonly LevelStyle DefaultSeedLevelStyle =
        new("#A3A3A3", Bg: null, Bold: false, Italic: false, Underline: false, Strike: false);

    private static void SeedSinkInstancesFromConfig(
        PipelineSinkInstanceStore store, SinkCatalog catalog,
        TenantId tenantId, PipelineId pipelineId, string configJson)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(configJson);
        System.Text.Json.JsonElement? sinks =
            doc.RootElement.TryGetProperty("sinks", out var s) ? s.Clone() : null;
        store.Replace(tenantId, pipelineId, BootstrapSinkCodec.ToInstances(sinks, catalog));
    }

    private static void SeedTenantPipelineAndSinks(
        InMemoryTenantStore tenants,
        PipelineSinkInstanceStore sinkInstances,
        SinkCatalog catalog,
        TenantId tenantId,
        string tenantDisplayName,
        PipelineId pipelineId,
        string pipelineDisplayName,
        DateTimeOffset seedTime)
    {
        tenants.SeedTenant(tenantId, tenantDisplayName, seedTime);
        tenants.SeedPipeline(
            tenantId,
            pipelineId,
            pipelineDisplayName,
            PipelineStatus.Running,
            DefaultPipelineConfigJson,
            seedTime);
        // SINK INSTANCES ARE A READ-MODEL of the authoritative bootstrap sinks[].
        // Project the seed bootstrap through the ONE codec so the instance store and the
        // bootstrap can never disagree on day zero — one literal in (DefaultPipelineConfigJson),
        // two views out. (Replaces the old independent 4-instance SeedSinkInstances literal,
        // which diverged from the 2-sink bootstrap and got app-log/datadog wired on first click.)
        SeedSinkInstancesFromBootstrap(sinkInstances, catalog, tenantId, pipelineId);
        SeedLiveViewerState(tenants, tenantId, pipelineId);
    }

    /// <summary>
    /// Derives the seed sink-instance read-model from the authoritative bootstrap sinks[].
    /// The bootstrap (<see cref="DefaultPipelineConfigJson"/>) is the single source; the
    /// codec projects it into instances. No independent instance literal exists anymore, so
    /// the two views are structurally identical at seed time.
    /// </summary>
    private static void SeedSinkInstancesFromBootstrap(
        PipelineSinkInstanceStore store, SinkCatalog catalog, TenantId tenantId, PipelineId pipelineId)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(DefaultPipelineConfigJson);
        var root = doc.RootElement;
        System.Text.Json.JsonElement? sinks = root.TryGetProperty("sinks", out var s) ? s.Clone() : null;
        var instances = BootstrapSinkCodec.ToInstances(sinks, catalog);
        store.Replace(tenantId, pipelineId, instances);
    }

    /// <summary>
    /// Seeds the per-pipeline Live Viewer state with the six Serilog level NAMES, zero
    /// categories, and the seven Core built-in enricher NAMES. Per the
    /// project-pipeline-json-bootstrap-chrome-split memory rule: the seed populates
    /// <see cref="Testing.PipelineLiveViewerState"/> with the wire-compatible identity
    /// (the NAME is the identity — <c>LevelId(name)</c>) and per-name style chrome.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The seeded NAMES use canonical capitalization (Fatal / Error / Warning / Information /
    /// Debug / Verbose) so the demo feed's emitted wire severities match exactly. This is
    /// Serilog's level set and nothing else — Herald.OSS ships no custom level.
    /// </para>
    /// <para>
    /// The <see cref="Storage.LiveViewerStateHydrator"/> runs AFTER this seeder and may
    /// REBUILD the in-memory wire state by joining the bootstrap with the chrome file on
    /// disk. The seed here populates both halves consistently — the in-memory DTOs AND
    /// the <c>Pipeline.ConfigJson</c> bootstrap shape (<see cref="DefaultPipelineConfigJson"/>)
    /// — so the hydrator's join produces the same demo state without requiring a first-boot
    /// disk write.
    /// </para>
    /// </remarks>
    private static void SeedLiveViewerState(
        InMemoryTenantStore tenants,
        TenantId tenantId,
        PipelineId pipelineId)
    {
        tenants.SeedLiveViewerState(tenantId, pipelineId, seed =>
        {
            foreach (var level in DefaultLevels)
            {
                seed.AddLevel(level);
            }
            foreach (var category in DefaultCategories)
            {
                seed.AddCategory(category);
            }
            foreach (var enricher in DefaultEnrichers)
            {
                seed.AddEnricher(enricher);
            }
            // 3 = Warning (1-based). Sensible operator default and matches the
            // memory-doc example bootstrap.
            seed.WithMinLevelPriority(3);
            // FlightRecorder is NOT armed here. loggers[] is the SOLE source of truth for
            // FR presence (the default bootstrap ships no FR entry), so the seed must not
            // arm an FR pointer into the live-viewer state - doing so made the SPA show a
            // phantom FR and let a later FR PATCH re-create the chain entry, so removing fr
            // never stuck. The operator adds FR from the catalog; only then does an entry
            // exist for arm/disarm + the level pointer to act on.
        });
    }

    /// <summary>
    /// The six default levels — Serilog's level set and nothing else. NAMES match the
    /// wire severity exactly. Canonical capitalization (Fatal, Error, Warning,
    /// Information, Debug, Verbose) so the demo feed's emissions and operator-typed PATCH
    /// targets resolve cleanly. The <c>LevelId</c> value IS the name per the NAME-bound
    /// identity rule. This is exactly what Herald.OSS ships — there is no custom level.
    /// </summary>
    private static readonly LevelDto[] DefaultLevels =
    {
        new(new LevelId("Fatal"),       "Fatal",       1, Style("#FF4D4D", bold: true)),
        new(new LevelId("Error"),       "Error",       2, Style("#FF6B6B")),
        new(new LevelId("Warning"),     "Warning",     3, Style("#FFD166")),
        new(new LevelId("Information"), "Information", 4, Style("#7DD3FC")),
        new(new LevelId("Debug"),       "Debug",       5, Style("#A3A3A3")),
        new(new LevelId("Verbose"),     "Verbose",     6, Style("#6B7280", italic: true)),
    };

    /// <summary>
    /// No default categories — Herald.OSS ships none. Category is an application-chosen
    /// topic field that Herald.OSS passes through; it does not seed a starter set. The
    /// viewer's Categories panel populates dynamically from whatever categories actually
    /// arrive on the live feed, so the operator sees the real topics in their stream
    /// rather than a fabricated demo list.
    /// </summary>
    private static readonly CategoryDto[] DefaultCategories = { };

    /// <summary>
    /// The live-viewer enricher panel, keyed by the emitted FIELD-name (snake_case),
    /// NOT by the Core class name. This is the deliberate two-space identity model:
    /// the bootstrap <c>enrichers[]</c> array (see <see cref="DefaultPipelineConfigJson"/>)
    /// lists the Core CLASS names because that is what drives execution
    /// (EnricherKindRegistry.Reconstruct + the drain), while THIS list is the chrome +
    /// tint surface and is keyed by the snake field each class emits. A class can emit
    /// several fields (ProcessId -> process_id + process_name; ThreadId -> thread_id +
    /// is_thread_pool_thread; ServiceIdentity -> four), so the panel is per-FIELD. The
    /// snake key here equals the SSE envelope enrichers{} key (see
    /// <see cref="Demo.EnricherFieldMap"/>) which equals the SPA tint-match id - one id,
    /// no divergence, end to end.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Active defaults: the system-tags trio (machine_name / process_id / thread_id) and
    /// correlation_id are Active=true because they produce REAL values on the synthetic
    /// feed with zero or honest ambient context (the drain opens a real CorrelationScope
    /// per event). The companions (process_name / is_thread_pool_thread) and the
    /// context-dependent fields (trace_id / span_id / service_*) default inactive: they
    /// have no honest ambient state on the demo feed and would render blank, so the
    /// operator activates them once their app supplies the context.
    /// </para>
    /// <para>
    /// Scope note: the fields here are emitted by the auto-registered Core built-ins only.
    /// Game enrichers (BuildInfo / Player / Scene / Session) and the Compliance
    /// SequenceNumberEnricher live under Addons and require an explicit Register() call, so
    /// they are NOT part of the out-of-box Core set and are not seeded here.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The Core enricher CLASS names the bootstrap enrichers[] array lists. These drive
    /// EXECUTION (EnricherKindRegistry.Reconstruct + the drain). The live-viewer panel is
    /// the FIELD expansion of these classes (see <see cref="DefaultEnrichers"/>).
    /// </summary>
    private static readonly string[] CoreEnricherClasses =
    {
        "ServiceIdentityEnricher", "CorrelationIdEnricher", "ActivityEnricher",
        "MachineNameLogEnricher", "ProcessIdLogEnricher", "ThreadIdLogEnricher",
        "ExceptionDetailEnricher",
    };

    /// <summary>
    /// The live-viewer enricher panel, keyed by emitted FIELD-name (snake_case), derived
    /// from <see cref="CoreEnricherClasses"/> via the single class-to-field expansion in
    /// <see cref="Demo.EnricherFieldMap"/>. Color + active come from that map, so the seed
    /// path and the hydrator's chrome-join path produce the identical panel - one id, one
    /// expansion, no drift. ExceptionDetailEnricher contributes no field (it writes
    /// exception.* properties only on demand), so it is in the bootstrap class list but
    /// not in the panel.
    /// </summary>
    private static readonly EnricherDto[] DefaultEnrichers = BuildDefaultEnrichers();

    private static EnricherDto[] BuildDefaultEnrichers()
    {
        var fields = Demo.EnricherFieldMap.ExpandClasses(CoreEnricherClasses);
        var dtos = new EnricherDto[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            dtos[i] = new EnricherDto(
                new EnricherId(field.WireKey),
                field.WireKey,
                new EnricherStyle(field.DefaultColor, null, false, false, false, false),
                Active: field.ActiveByDefault);
        }
        return dtos;
    }

    private static LevelStyle Style(string color, bool bold = false, bool italic = false) =>
        new(color, Bg: null, Bold: bold, Italic: italic, Underline: false, Strike: false);

    /// <summary>
    /// The default pipeline BOOTSTRAP — the QuickLogBuilder-producible JSON document at the
    /// heart of the bootstrap-vs-chrome split. Per the
    /// project-pipeline-json-bootstrap-chrome-split memory rule, the bootstrap stores
    /// NAMES (never slugs, never priority numbers) for levels / categories / enrichers
    /// and uses a level NAME pointer for <c>minimumLevel</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shape here mirrors the <see cref="DefaultLevels"/> / <see cref="DefaultCategories"/>
    /// / <see cref="DefaultEnrichers"/> seeds exactly — the in-memory
    /// <c>PipelineLiveViewerState</c> and the bootstrap MUST agree at seed time so the
    /// <see cref="Storage.LiveViewerStateHydrator"/>'s boot-time join produces the demo's
    /// six-level / zero-category / field-expanded-enricher state without requiring an on-disk file.
    /// </para>
    /// <para>
    /// <b>Loggers shape</b>: the SPA chain renders ONLY from the <c>loggers</c> array — there
    /// is no derive-from-sinks path — so the default ships a single <c>fanOut</c> entry with
    /// kind <see cref="Storage.LoggerKinds.FanOut"/> and name <c>"Fan-Out (Sinks)"</c> to draw
    /// the terminal Fan-Out step. The entry is a chain-view marker only: the real fan-out is
    /// structural (Core builds the SafeCompositeLogger from the configured sinks), so
    /// <see cref="Demo.PipelineBootstrapToBuilder"/> skips it on the documented <c>fanOut</c>
    /// arm — no second composite, no fault.
    /// </para>
    /// <para>
    /// <b>FlightRecorder</b>: the FR is NOT in the default chain. It stays a Community catalog
    /// step (kind <c>flightRecorder</c>), so the operator can add it from the components rail;
    /// the catalog reports it <c>linked: false</c> until it appears in <c>loggers[]</c>. When
    /// added, the SPA gates its button on the entry's presence and an <c>enabled: false</c>
    /// disarm keeps the entry so the operator's level pick survives the toggle.
    /// </para>
    /// <para>
    /// <b>Sink run-state</b>: each sink entry carries an <c>enabled</c> boolean. The seed
    /// ships console + live-feed as <c>enabled: true</c> so the out-of-box demo flows data
    /// through both on first boot — the live feed depends on the http_json sink, so a
    /// disabled live-feed would take the live view dark. Toggling Live/Disabled in the SPA
    /// flips this boolean and <see cref="Demo.PipelineBootstrapToBuilder"/> skips wiring any
    /// sink whose <c>enabled</c> is false. An entry with no <c>enabled</c> field reads as
    /// enabled (back-compat with bootstrap files written before this field existed).
    /// </para>
    /// <para>
    /// The Pipeline JSON tab in the Dashboard surfaces this exact shape under
    /// <c>bootstrap.config</c>. An operator hand-editing this string + restarting the host
    /// reconfigures the pipeline; the chrome file (if present) re-overlays its styles on
    /// the new identity.
    /// </para>
    /// </remarks>
    public const string DefaultPipelineConfigJson = """
        {
          "name": "default",
          "buffer": {
            "kind": "memory",
            "capacity": 1024
          },
          "sinks": [
            {
              "kind": "herald.console",
              "name": "console",
              "runState": "live",
              "enabled": true
            },
            {
              "kind": "http_json",
              "name": "live-feed",
              "runState": "live",
              "enabled": true,
              "config": {
                "url": "{loopback}/api/logs/sse-publish"
              }
            }
          ],
          "levels": ["Fatal", "Error", "Warning", "Information", "Debug", "Verbose"],
          "minimumLevel": "Warning",
          "categories": [],
          "enrichers": ["ServiceIdentityEnricher", "CorrelationIdEnricher", "ActivityEnricher", "MachineNameLogEnricher", "ProcessIdLogEnricher", "ThreadIdLogEnricher", "ExceptionDetailEnricher"],
          "loggers": [
            {
              "kind": "fanOut",
              "name": "Fan-Out (Sinks)",
              "enabled": true
            }
          ]
        }
        """;

    private static void SeedComponentCatalog(InMemoryComponents components)
    {
        components.RegisterKind(
            kind: "herald.console",
            registry: ComponentRegistry.Sink,
            displayName: "Console",
            description: "Writes log events to stdout in human-readable form.",
            schemaJson: """{"type":"object","properties":{"useColor":{"type":"boolean","default":true}}}""");

        components.RegisterKind(
            kind: "herald.text-file",
            registry: ComponentRegistry.Sink,
            displayName: "Text File",
            description: "Appends log events to a rolling text file.",
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"rollEvery":{"type":"string","enum":["day","hour","never"]}}}""");

        components.RegisterKind(
            kind: "herald.json-file",
            registry: ComponentRegistry.Sink,
            displayName: "JSON File",
            description: "Appends log events as newline-delimited JSON.",
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"}}}""");

        components.RegisterKind(
            kind: "herald.otlp",
            registry: ComponentRegistry.Sink,
            displayName: "OTLP Exporter",
            description: "Exports log events via OpenTelemetry Protocol over HTTP.",
            schemaJson: """{"type":"object","properties":{"endpoint":{"type":"string","format":"uri"}}}""");

        // The HTTP JSON sink is what feeds the DemoApp's live view: it POSTs each
        // rendered event to the loopback SSE-publish endpoint. It is a real,
        // first-class catalog kind so the operator can see it in the Sinks tab and
        // understand WHY the live feed works. The kind string is the bare Herald.OSS
        // sink-kind (http_json) — that is what Build() maps to WithHttpJsonSink.
        components.RegisterKind(
            kind: HttpJsonSinkProvider.KindKey,
            registry: ComponentRegistry.Sink,
            displayName: "HTTP JSON",
            description: "POSTs rendered log events as JSON to an HTTP endpoint. Feeds the DemoApp live view via the loopback SSE-publish endpoint.",
            schemaJson: """{"type":"object","properties":{"url":{"type":"string","format":"uri"}}}""");

        components.RegisterKind(
            kind: "herald.timestamp",
            registry: ComponentRegistry.Enricher,
            displayName: "Timestamp",
            description: "Stamps the UTC arrival time on every log event.",
            schemaJson: """{"type":"object","properties":{"format":{"type":"string"}}}""");

        components.RegisterKind(
            kind: "herald.level-filter",
            registry: ComponentRegistry.Filter,
            displayName: "Level Filter",
            description: "Drops events below the configured minimum severity.",
            schemaJson: """{"type":"object","properties":{"minimumLevel":{"type":"string"}}}""");
    }

    private static void SeedSinkCatalog(SinkCatalog sinks)
    {
        // The loaded set: the provider assemblies the DemoApp host actually ships and can
        // build. Package ids are the real published Herald.Sinks.* names (the File / Otlp /
        // HttpJson packages); console ships in Herald.OSS Core, not a sink package. The
        // earlier MMP.Herald.Sinks.* prefixes were wrong (the wave-3 harvest established the
        // published ids carry NO MMP. prefix) and are corrected here.
        sinks.RegisterLoaded(new SinkCatalogEntry(
            KindKey: "herald.console",
            DisplayName: "Console",
            MinimumEdition: "Community",
            PackageId: "Herald.OSS",
            CapabilityYaml: "category: io\nsync: true",
            FormSchema: """{"type":"object","properties":{"useColor":{"type":"boolean"}}}"""));

        sinks.RegisterLoaded(new SinkCatalogEntry(
            KindKey: "herald.text-file",
            DisplayName: "Text File",
            MinimumEdition: "Community",
            PackageId: "Herald.Sinks.File",
            CapabilityYaml: "category: io\nsync: false",
            FormSchema: """{"type":"object","properties":{"path":{"type":"string"}}}"""));

        sinks.RegisterLoaded(new SinkCatalogEntry(
            KindKey: "herald.json-file",
            DisplayName: "JSON File",
            MinimumEdition: "Community",
            PackageId: "Herald.Sinks.File",
            CapabilityYaml: "category: io\nsync: false",
            FormSchema: """{"type":"object","properties":{"path":{"type":"string"}}}"""));

        sinks.RegisterLoaded(new SinkCatalogEntry(
            KindKey: "herald.otlp",
            DisplayName: "OTLP Exporter",
            MinimumEdition: "Community",
            PackageId: "Herald.Sinks.Otlp",
            CapabilityYaml: "category: observability\nsync: false",
            FormSchema: """{"type":"object","properties":{"endpoint":{"type":"string"}}}"""));

        // HTTP JSON sink — the honest source of the DemoApp live feed. Loaded (the
        // provider assembly ships with the DemoApp), so the operator can see it,
        // add it, and edit its target URL. The seed pipeline wires this kind at the
        // {loopback} token; Build() resolves the token to the bound SSE endpoint.
        sinks.RegisterLoaded(new SinkCatalogEntry(
            KindKey: HttpJsonSinkProvider.KindKey,
            DisplayName: "HTTP JSON",
            MinimumEdition: "Community",
            PackageId: "Herald.Sinks.HttpJson",
            CapabilityYaml: "category: observability\nsync: false",
            FormSchema: """{"type":"object","properties":{"url":{"type":"string"}}}"""));

        // The advertised set: the remaining 80+ sinks the host knows about but does not
        // ship a provider for. Populated from the embedded, CI-validated manifest (all 86
        // real sinks, each kindKeys[] expanded so multi-kind packages register every kind).
        // Any manifest kind already registered as loaded above is skipped — a loaded kind is
        // never also advertised. After this, GET /api/sinks?include=loaded,advertised returns
        // the full catalog.
        SeedAdvertisedSinksFromManifest(sinks);
    }

    /// <summary>
    /// Reads the embedded sink manifest and registers each kind the host does not already
    /// have loaded as an advertised <see cref="SinkCatalogEntry"/>. The manifest's
    /// <c>kindKeys[]</c> drives multi-kind packages (File → text_file + json_file; Otlp →
    /// otlp_json + otlp_protobuf + protobuf_file) so one package advertises every kind it
    /// provides. Each kind's package id + install hint come straight from the manifest, so the
    /// catalog stays in lockstep with the harvested source of truth.
    /// </summary>
    private static void SeedAdvertisedSinksFromManifest(SinkCatalog sinks)
    {
        // Skip the kinds already loaded so a loaded kind is never double-listed as advertised.
        // The manifest publishes the bare OSS kinds (http_json, text_file, json_file,
        // otlp_json); the loaded console/file/otlp catalog entries use the herald.* catalog
        // kinds, so the overlap to skip is the bare kinds the manifest carries that this host
        // builds (http_json + the File/Otlp kinds wired by PipelineBootstrapToBuilder).
        var loadedKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            HttpJsonSinkProvider.KindKey, // http_json
            "text_file", "json_file",     // File package (loaded)
            "otlp_json",                  // Otlp package (the json exporter is loaded)
        };

        foreach (var sink in SinkManifest.Load())
        {
            foreach (var kindKey in sink.KindKeys)
            {
                if (string.IsNullOrWhiteSpace(kindKey) || loadedKinds.Contains(kindKey))
                {
                    continue;
                }

                sinks.RegisterAdvertised(new SinkCatalogEntry(
                    KindKey: kindKey,
                    DisplayName: sink.DisplayName,
                    MinimumEdition: string.IsNullOrWhiteSpace(sink.MinimumEdition) ? "Community" : sink.MinimumEdition,
                    PackageId: sink.PackageId,
                    InstallHint: string.IsNullOrWhiteSpace(sink.InstallHint)
                        ? $"dotnet add package {sink.PackageId}"
                        : sink.InstallHint));
            }
        }
    }
}
