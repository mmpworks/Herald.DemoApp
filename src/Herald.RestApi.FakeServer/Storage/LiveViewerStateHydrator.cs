using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi;
using Herald.RestApi.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Hosted service that reconstructs the in-memory Live Viewer wire state by joining the
/// per-pipeline BOOTSTRAP (already hydrated by <see cref="PipelineConfigHydrator"/>)
/// with the per-pipeline CHROME overlay on disk. The reconstructed
/// <see cref="PipelineLiveViewerState"/> carries the wire-compatible
/// <see cref="LevelDto"/> / <see cref="CategoryDto"/> / <see cref="EnricherDto"/>
/// shape the SPA already consumes — Option A from the bootstrap/chrome split brief.
/// </summary>
/// <remarks>
/// <para>
/// <b>Boot ordering:</b> this hydrator MUST run AFTER both <see cref="DemoSeedStartupApplier"/>
/// and <see cref="PipelineConfigHydrator"/>. The seeder lays down the baseline bootstrap;
/// the pipeline-config hydrator overlays any operator-saved bootstrap on top; THIS
/// hydrator then reads the resulting in-memory <see cref="Pipeline.ConfigJson"/> as the
/// source of truth for identity + order, and overlays chrome styles from
/// <see cref="LiveViewerStateFile"/>.
/// </para>
/// <para>
/// <b>Missing chrome file = defaults render:</b> when no chrome file exists for a
/// hydrated pipeline, the wire state still hydrates fully — every level / category /
/// enricher comes through with a default style and active flag. This honors the
/// memory rule "LiveViewer is OPTIONAL."
/// </para>
/// <para>
/// <b>Dead chrome entries = silently ignored:</b> a chrome entry whose name does not
/// appear in the bootstrap is preserved on disk (the operator might restore the
/// matching bootstrap entry later) but does not contribute to the wire state.
/// </para>
/// </remarks>
internal sealed class LiveViewerStateHydrator : IHostedService
{
    private readonly InMemoryTenantStore _store;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly IOptions<FakeServerOptions> _options;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<LiveViewerStateHydrator> _logger;

    public LiveViewerStateHydrator(
        InMemoryTenantStore store,
        JsonSerializerOptions jsonOptions,
        IOptions<FakeServerOptions> options,
        IHostEnvironment environment,
        ILogger<LiveViewerStateHydrator> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        // Wrap with storage-specific options so name-keyed dictionary KEYS in the
        // chrome file round-trip verbatim (the wire options would camelCase them and
        // break the NAME-bound identity match against the bootstrap on lookup).
        _jsonOptions = StorageJsonOptions.ForStorage(jsonOptions);
        _options = options;
        _environment = environment;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var chromeDirectory = LiveViewerStatePaths.ResolveDataDirectory(
            _environment.ContentRootPath,
            _options.Value.Demo.LiveViewerDataDirectory);

        var chromeIndex = ReadAllChromeFiles(chromeDirectory);

        // Iterate every (tenant, pipeline) the seeder + pipeline-config hydrator have
        // already populated. The bootstrap is the source of truth for identity; the
        // chrome map is a per-name overlay applied where it matches.
        var hydrated = 0;
        foreach (var tenant in _store.Snapshot())
        {
            foreach (var pipeline in _store.SnapshotPipelines(tenant.Id))
            {
                var key = (tenant.Id, pipeline.Id);
                var chrome = chromeIndex.TryGetValue(key, out var found) ? found : null;
                HydratePipelineState(tenant.Id, pipeline, chrome);
                hydrated++;
            }
        }

        _logger.LogInformation(
            "Live Viewer hydrator joined bootstrap + chrome for {Count} pipeline(s). "
            + "Chrome source: {Directory}.",
            hydrated, chromeDirectory);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Reads every chrome file on disk into a (tenant, pipeline) → chrome map. Files that
    /// fail validation are logged + skipped, not allowed to fail the host startup.
    /// </summary>
    private Dictionary<(TenantId, PipelineId), LiveViewerStateFile> ReadAllChromeFiles(string chromeDirectory)
    {
        var result = new Dictionary<(TenantId, PipelineId), LiveViewerStateFile>();
        if (!Directory.Exists(chromeDirectory))
        {
            _logger.LogInformation(
                "Live Viewer chrome directory '{Directory}' does not exist; rendering defaults.",
                chromeDirectory);
            return result;
        }

        foreach (var tenantDir in Directory.EnumerateDirectories(chromeDirectory))
        {
            var tenantSegment = Path.GetFileName(tenantDir);
            if (!IsSafeIdSegment(tenantSegment, "tenant", tenantDir))
            {
                continue;
            }
            var tenantId = new TenantId(tenantSegment);
            foreach (var file in Directory.EnumerateFiles(tenantDir, "*" + LiveViewerStatePaths.FileExtension))
            {
                var pipelineSegment = Path.GetFileNameWithoutExtension(file);
                if (!IsSafeIdSegment(pipelineSegment, "pipeline", file))
                {
                    continue;
                }
                var pipelineId = new PipelineId(pipelineSegment);

                var envelope = ReadChromeEnvelope(file);
                if (envelope is null || !ValidateChromeEnvelope(envelope, tenantId, pipelineId, file))
                {
                    continue;
                }
                result[(tenantId, pipelineId)] = envelope;
            }
        }
        return result;
    }

    private LiveViewerStateFile? ReadChromeEnvelope(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            return JsonSerializer.Deserialize<LiveViewerStateFile>(stream, _jsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex,
                "Live Viewer chrome at '{Path}' could not be deserialized; preserving file on disk + falling back to defaults.",
                filePath);
            return null;
        }
    }

    private bool ValidateChromeEnvelope(
        LiveViewerStateFile envelope, TenantId tenantId, PipelineId pipelineId, string filePath)
    {
        if (envelope.SchemaVersion != LiveViewerStateFile.CurrentSchemaVersion)
        {
            _logger.LogWarning(
                "Live Viewer chrome at '{Path}' has unsupported schemaVersion {Version}; preserving file + falling back to defaults.",
                filePath, envelope.SchemaVersion);
            return false;
        }
        if (envelope.TenantId != tenantId || envelope.PipelineId != pipelineId)
        {
            _logger.LogWarning(
                "Live Viewer chrome at '{Path}' has path/payload id mismatch ({PathT}/{PathP} vs {PayT}/{PayP}); preserving file + falling back to defaults.",
                filePath, tenantId.Value, pipelineId.Value, envelope.TenantId.Value, envelope.PipelineId.Value);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Joins the pipeline's bootstrap with its chrome overlay and seeds the in-memory
    /// <see cref="PipelineLiveViewerState"/>. The seeded DTOs use names verbatim — the
    /// strongly-typed ids carry the raw operator-typed string per the NAME-bound rule.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>No-chrome-file disposition:</b> when <paramref name="chrome"/> is null we skip
    /// the in-memory state replacement entirely. The DemoSeeder has already populated
    /// <see cref="Testing.PipelineLiveViewerState"/> with seed colors + active flags
    /// that match the seeded bootstrap; overwriting that with default-grey would visibly
    /// flatten the demo's first-boot experience for no benefit. The disk authority only
    /// asserts itself when an operator has actually styled the pipeline. The min-level
    /// and flight-recorder POINTERS still flow from the bootstrap because those affect
    /// pipeline behavior, not chrome.
    /// </para>
    /// </remarks>
    private void HydratePipelineState(TenantId tenantId, Pipeline pipeline, LiveViewerStateFile? chrome)
    {
        var bootstrap = ParseBootstrap(pipeline.ConfigJson);
        var minLevelPriority = ResolveMinLevelPriority(bootstrap, pipeline);
        var flightRecorderPriority = ResolveFlightRecorderPriority(bootstrap, pipeline);

        var flightRecorderEnabled = ResolveFlightRecorderEnabled(bootstrap);

        // loggers[] is the SOLE source of truth for FR presence. Present iff a
        // flightRecorder logger entry exists; the SPA shows the pill iff present. When
        // absent we do NOT arm a pointer - that phantom arming was what made a removed fr
        // reappear. Priority falls back only so the wire carries a sane number when
        // present-but-thresholdless; it is meaningless when not present.
        var flightRecorderPresent = PipelineBootstrapNormalizer.FindFlightRecorder(bootstrap.Loggers) is not null;

        if (chrome is null)
        {
            // Seed-only path: only update the bootstrap-derived pointers. The seeded
            // levels / categories / enrichers + their styles stay intact.
            _store.SeedLiveViewerState(tenantId, pipeline.Id, seed =>
            {
                seed.WithMinLevelPriority(minLevelPriority);
                seed.WithFlightRecorderPresent(flightRecorderPresent);
                seed.WithFlightRecorder(
                    priority: flightRecorderPriority ?? minLevelPriority ?? 1,
                    enabled: flightRecorderPresent && flightRecorderEnabled);
            });
            return;
        }

        // Disk-authoritative path: rebuild the wire DTOs by joining bootstrap NAMES
        // with chrome styles. This is what happens after the operator has styled
        // (or hand-edited) the chrome file.
        var levels = BuildLevels(bootstrap.Levels, chrome.Levels);
        var categories = BuildCategories(bootstrap.Categories, chrome.Categories);
        var enrichers = BuildEnrichers(bootstrap.Enrichers, chrome.Enrichers);

        _store.SeedLiveViewerState(tenantId, pipeline.Id, seed =>
        {
            seed.WithLevels(levels);
            seed.WithLevelsETag(chrome.LevelsETag);
            seed.WithCategories(categories);
            seed.WithCategoriesETag(chrome.CategoriesETag);
            seed.WithEnrichers(enrichers);
            seed.WithEnrichersETag(chrome.EnrichersETag);
            seed.WithMinLevelPriority(minLevelPriority);
            seed.WithFlightRecorderPresent(flightRecorderPresent);
            seed.WithFlightRecorder(
                priority: flightRecorderPriority ?? minLevelPriority ?? 1,
                enabled: flightRecorderPresent && flightRecorderEnabled);
        });
    }

    /// <summary>
    /// Builds the wire <see cref="LevelDto"/> list. Priority = index + 1 (1-based). Style
    /// from chrome[name] when present; otherwise a sensible default that the SPA renders
    /// without complaint.
    /// </summary>
    private static List<LevelDto> BuildLevels(
        IReadOnlyList<string> bootstrapLevels,
        Dictionary<string, LevelChrome>? chrome)
    {
        var dtos = new List<LevelDto>(bootstrapLevels.Count);
        for (var i = 0; i < bootstrapLevels.Count; i++)
        {
            var name = bootstrapLevels[i];
            var style = chrome is not null && chrome.TryGetValue(name, out var entry)
                ? entry.Style
                : DefaultLevelStyle;
            dtos.Add(new LevelDto(new LevelId(name), name, i + 1, style));
        }
        return dtos;
    }

    private static List<CategoryDto> BuildCategories(
        IReadOnlyList<string> bootstrapNames,
        Dictionary<string, CategoryChrome>? chrome)
    {
        var dtos = new List<CategoryDto>(bootstrapNames.Count);
        foreach (var name in bootstrapNames)
        {
            var entry = chrome is not null && chrome.TryGetValue(name, out var found)
                ? found
                : new CategoryChrome(DefaultCategoryStyle, Active: false);
            dtos.Add(new CategoryDto(new CategoryId(name), name, entry.Style, entry.Active));
        }
        return dtos;
    }

    /// <summary>
    /// Builds the wire <see cref="EnricherDto"/> list by EXPANDING the bootstrap's
    /// enricher CLASS names into the emitted FIELD names (via the single
    /// <see cref="Demo.EnricherFieldMap"/> expansion), then joining each field against
    /// the chrome map keyed by that field name. This is the two-identity-space bridge:
    /// the bootstrap lists classes (what runs); the panel + chrome + tint key on the
    /// emitted field. The expansion here is the SAME one the seed uses, so the seed path
    /// and this chrome-join path produce the identical panel - one id, no divergence.
    /// </summary>
    /// <remarks>
    /// Default style/active for a field with no chrome entry come from the field map (so a
    /// freshly-added enricher field gets its default color, per the chrome-persistence
    /// model). A chrome entry that matches a field name overrides both - that is the
    /// operator's persisted color + active flag round-tripping back.
    /// </remarks>
    private static List<EnricherDto> BuildEnrichers(
        IReadOnlyList<string> bootstrapClassNames,
        Dictionary<string, EnricherChrome>? chrome)
    {
        var dtos = new List<EnricherDto>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        // (a) Core-backed fields: expand the bootstrap CLASS names to their emitted
        // field-names (the single class-to-field bridge), styled from chrome when the
        // operator has set a color/active, else the field-map default.
        foreach (var field in Demo.EnricherFieldMap.ExpandClasses(bootstrapClassNames))
        {
            if (chrome is not null && chrome.TryGetValue(field.WireKey, out var found))
            {
                dtos.Add(new EnricherDto(new EnricherId(field.WireKey), field.WireKey, found.Style, found.Active));
            }
            else
            {
                var style = new EnricherStyle(field.DefaultColor, null, false, false, false, false);
                dtos.Add(new EnricherDto(new EnricherId(field.WireKey), field.WireKey, style, field.ActiveByDefault));
            }
            emitted.Add(field.WireKey);
        }

        // (b) Chrome-only tint enrichers: operator-added inline-token enrichers
        // (invoice_id, order_id) have NO backing Core class, so they never appear in
        // bootstrap.enrichers[] and the class expansion above skips them. They live ONLY
        // in chrome. Replay them from the chrome file so an operator-added tint enricher
        // and its color/active survive a restart. id === name === the field-name.
        if (chrome is not null)
        {
            foreach (var pair in chrome)
            {
                if (emitted.Contains(pair.Key)) continue; // already covered by a Core field
                dtos.Add(new EnricherDto(new EnricherId(pair.Key), pair.Key, pair.Value.Style, pair.Value.Active));
            }
        }

        return dtos;
    }

    /// <summary>
    /// Resolves the wire <c>MinLevelPriority</c> from the bootstrap's name pointer.
    /// Returns null when the pointer is null or names a level not in the bootstrap's
    /// level list — the latter degrades to "no floor" with a warning log rather than
    /// failing hydration.
    /// </summary>
    private int? ResolveMinLevelPriority(PipelineBootstrap bootstrap, Pipeline pipeline)
    {
        if (string.IsNullOrWhiteSpace(bootstrap.MinimumLevel))
        {
            return null;
        }
        var idx = bootstrap.Levels.ToList().IndexOf(bootstrap.MinimumLevel);
        if (idx < 0)
        {
            _logger.LogWarning(
                "Bootstrap minimumLevel '{Name}' does not match any level on {Tenant}/{Pipeline}; treating as 'no floor'.",
                bootstrap.MinimumLevel, pipeline.TenantId.Value, pipeline.Id.Value);
            return null;
        }
        return idx + 1;
    }

    private int? ResolveFlightRecorderPriority(PipelineBootstrap bootstrap, Pipeline pipeline)
    {
        // After the flight-recorder-becomes-logger migration the FR threshold lives in
        // the loggers array, not the bootstrap root. The persister always normalizes
        // legacy root fields into the loggers entry before this code sees the bootstrap;
        // a pure-legacy bootstrap that somehow reaches here would fall through to null
        // and the wire state would render "no FR pointer" — same disposition as a
        // pipeline that was never configured with one.
        var fr = PipelineBootstrapNormalizer.FindFlightRecorder(bootstrap.Loggers);
        if (fr is null)
        {
            return null; // no FR entry -> no FR pointer on the wire
        }
        // FR floor is OPTIONAL. When present but unset, it defaults to the LAST (most
        // verbose) level so FR captures everything for forensic autopsy. Priority is
        // 1-based with the last level = Levels.Count.
        if (string.IsNullOrWhiteSpace(fr.MinimumLevel))
        {
            return bootstrap.Levels.Count > 0 ? bootstrap.Levels.Count : null;
        }
        var idx = bootstrap.Levels.ToList().IndexOf(fr.MinimumLevel);
        if (idx < 0)
        {
            _logger.LogWarning(
                "Bootstrap flightRecorder minimumLevel '{Name}' does not match any level on {Tenant}/{Pipeline}; defaulting to most-verbose level.",
                fr.MinimumLevel, pipeline.TenantId.Value, pipeline.Id.Value);
            return bootstrap.Levels.Count > 0 ? bootstrap.Levels.Count : null;
        }
        return idx + 1;
    }

    /// <summary>
    /// Returns the flight-recorder armed state. Reads the loggers-array entry's
    /// <see cref="LoggerEntry.Enabled"/> field when present, defaulting to false when
    /// the pipeline has no flight-recorder configured at all. The presence of the
    /// loggers-array entry — not this flag — is what controls whether the SPA shows
    /// the FR button at all (per the project_flight_recorder_becomes_logger memory rule).
    /// </summary>
    private static bool ResolveFlightRecorderEnabled(PipelineBootstrap bootstrap)
    {
        var fr = PipelineBootstrapNormalizer.FindFlightRecorder(bootstrap.Loggers);
        return fr?.Enabled ?? false;
    }

    private PipelineBootstrap ParseBootstrap(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return new PipelineBootstrap();
        }
        try
        {
            return JsonSerializer.Deserialize<PipelineBootstrap>(configJson, _jsonOptions)
                ?? new PipelineBootstrap();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex,
                "Pipeline configJson did not parse as a bootstrap document; treating as empty.");
            return new PipelineBootstrap();
        }
    }

    private bool IsSafeIdSegment(string segment, string segmentKind, string filePath)
    {
        try
        {
            LiveViewerStatePaths.RequireSafeId(segment, segmentKind);
            return true;
        }
        catch (ValidationException ex)
        {
            _logger.LogWarning(
                "Skipping '{Path}': {SegmentKind} segment '{Segment}' is not a safe id ({Message}).",
                filePath, segmentKind, segment, ex.Message);
            return false;
        }
    }

    // Default styles applied when no chrome entry matches a bootstrap name. Chosen to
    // be readable on the SPA's dark theme without competing with operator-set colors.
    private static readonly LevelStyle DefaultLevelStyle =
        new("#A0A0A0", Bg: null, Bold: false, Italic: false, Underline: false, Strike: false);

    private static readonly CategoryStyle DefaultCategoryStyle =
        new("#A0A0A0", Bg: null, Bold: false, Italic: false, Underline: false, Strike: false);

    private static readonly EnricherStyle DefaultEnricherStyle =
        new("#A0A0A0", Bg: null, Bold: false, Italic: false, Underline: false, Strike: false);
}
