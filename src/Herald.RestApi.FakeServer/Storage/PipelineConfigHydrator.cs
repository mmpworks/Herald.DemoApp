using System;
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
/// Hosted service that reads per-pipeline BOOTSTRAP JSON files from disk into the
/// in-memory store at host startup. Sibling to <see cref="LiveViewerStateHydrator"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Boot ordering:</b> ASP.NET Core runs <c>IHostedService.StartAsync</c> in the order
/// services are registered. The fake-server composition registers:
/// </para>
/// <list type="number">
///   <item><description><see cref="DemoSeedStartupApplier"/> first — seeds the baseline
///     tenants / pipelines / configs.</description></item>
///   <item><description>This hydrator second — overlays operator-saved bootstrap files
///     on top of the seeded defaults. The seeder's <c>SeedPipeline</c> replaces the
///     pipeline record cleanly; this hydrator's <c>SeedPipeline</c> with the on-disk
///     ConfigJson takes precedence for any pipeline an operator has touched.</description></item>
///   <item><description><see cref="LiveViewerStateHydrator"/> third — overlays the chrome
///     entries, joining each entry against the bootstrap's level / category / enricher
///     name arrays to reconstruct the wire <see cref="LiveViewerState"/> shape.</description></item>
/// </list>
/// <para>
/// <b>Validation discipline:</b> the hydrator refuses files whose schema version is
/// unknown, whose embedded ids disagree with the path, or whose JSON is malformed.
/// A rejected file is left on disk (so a future binary can read it) and a loud log
/// line names the file + reason — same defensive posture as
/// <see cref="LiveViewerStateHydrator"/>.
/// </para>
/// </remarks>
internal sealed class PipelineConfigHydrator : IHostedService
{
    // Safety bounds applied to hand-edited bootstrap files. Generous for legitimate use
    // and tight enough to prevent a malicious JSON from DoS-ing the SPA at render time.
    // The numbers mirror the live-viewer hydrator's bounds because the SPA renders both
    // sets of tokens in tight chips and pays the same per-token cost.
    private const int MaxLevelsPerPipeline = 50;
    private const int MaxCategoriesPerPipeline = 100;
    private const int MaxEnrichersPerPipeline = 100;
    private const int MaxNameLength = 128;

    private readonly InMemoryTenantStore _store;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly IOptions<FakeServerOptions> _options;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<PipelineConfigHydrator> _logger;

    public PipelineConfigHydrator(
        InMemoryTenantStore store,
        JsonSerializerOptions jsonOptions,
        IOptions<FakeServerOptions> options,
        IHostEnvironment environment,
        ILogger<PipelineConfigHydrator> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        // Wrap with storage-specific options so name-keyed dictionary KEYs round-trip
        // verbatim — the wire options camelCase dictionary keys, which would break the
        // NAME-bound identity rule for the chrome side and is undesirable on read-back
        // here too for any future name-keyed bootstrap-side maps.
        _jsonOptions = StorageJsonOptions.ForStorage(jsonOptions);
        _options = options;
        _environment = environment;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var dataDirectory = PipelineConfigPaths.ResolveDataDirectory(
            _environment.ContentRootPath,
            _options.Value.Demo.PipelineConfigDataDirectory);

        if (!Directory.Exists(dataDirectory))
        {
            _logger.LogInformation(
                "Pipeline bootstrap directory '{Directory}' does not exist; nothing to hydrate. "
                + "DemoSeeder defaults will apply.",
                dataDirectory);
            return Task.CompletedTask;
        }

        var loaded = 0;
        var skipped = 0;
        foreach (var tenantDir in Directory.EnumerateDirectories(dataDirectory))
        {
            var tenantSegment = Path.GetFileName(tenantDir);
            if (!IsSafeIdSegment(tenantSegment, "tenant", tenantDir))
            {
                skipped++;
                continue;
            }
            var tenantId = new TenantId(tenantSegment);

            foreach (var file in Directory.EnumerateFiles(tenantDir, "*" + PipelineConfigPaths.FileExtension))
            {
                var pipelineSegment = Path.GetFileNameWithoutExtension(file);
                if (!IsSafeIdSegment(pipelineSegment, "pipeline", file))
                {
                    skipped++;
                    continue;
                }
                var pipelineId = new PipelineId(pipelineSegment);

                if (TryHydrateOne(file, tenantId, pipelineId))
                {
                    loaded++;
                }
                else
                {
                    skipped++;
                }
            }
        }

        _logger.LogInformation(
            "Pipeline bootstrap hydrator finished: {Loaded} file(s) applied, {Skipped} skipped. Source: {Directory}",
            loaded, skipped, dataDirectory);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Reads, validates, and applies a single file. Returns false on any failure; a false
    /// return logs the reason at warning level so the operator can diagnose.
    /// </summary>
    private bool TryHydrateOne(string filePath, TenantId tenantId, PipelineId pipelineId)
    {
        PipelineConfigFile? envelope = ReadEnvelope(filePath);
        if (envelope is null)
        {
            return false;
        }
        if (!ValidateEnvelope(envelope, tenantId, pipelineId, out var reason))
        {
            _logger.LogWarning(
                "Pipeline bootstrap at '{Path}' failed validation: {Reason}. "
                + "Preserving file on disk + falling back to defaults.",
                filePath, reason);
            return false;
        }

        // Normalize the bootstrap before round-tripping. A pre-migration on-disk file
        // carries legacy flight-recorder root fields; the normalizer hoists them into
        // the canonical loggers array so downstream readers (LiveViewerStateHydrator +
        // the persister's mutator path + any SPA GET) see one shape, not two.
        var normalized = PipelineBootstrapNormalizer.Normalize(envelope.Config);
        // Round-trip the normalized bootstrap to JSON so Pipeline.ConfigJson carries the
        // post-migration shape even before the next persist writes back to disk.
        var configJson = JsonSerializer.Serialize(normalized, _jsonOptions);
        if (!_store.ContainsTenant(tenantId))
        {
            _store.SeedTenant(tenantId, displayName: tenantId.Value);
        }
        _store.SeedPipeline(
            tenantId,
            pipelineId,
            displayName: string.IsNullOrWhiteSpace(envelope.DisplayName) ? pipelineId.Value : envelope.DisplayName,
            configJson: configJson);
        _logger.LogInformation(
            "Pipeline bootstrap hydrated for {Tenant}/{Pipeline} from '{Path}' (saved {SavedAt}).",
            tenantId.Value, pipelineId.Value, filePath, envelope.SavedAt);
        return true;
    }

    private PipelineConfigFile? ReadEnvelope(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            return JsonSerializer.Deserialize<PipelineConfigFile>(stream, _jsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex,
                "Pipeline bootstrap at '{Path}' could not be deserialized; preserving file on disk + falling back to defaults.",
                filePath);
            return null;
        }
    }

    /// <summary>
    /// Validates the envelope shape: schema version known, ids match the path, and the
    /// bootstrap's NAME arrays stay within safety bounds. The validator does NOT verify
    /// that <see cref="PipelineBootstrap.MinimumLevel"/> points at a real level — that
    /// check runs at hydrate-time inside <see cref="LiveViewerStateHydrator"/> where it
    /// can degrade to a warning + null pointer instead of rejecting the whole file.
    /// </summary>
    private static bool ValidateEnvelope(
        PipelineConfigFile envelope,
        TenantId tenantId,
        PipelineId pipelineId,
        out string reason)
    {
        if (envelope.SchemaVersion != PipelineConfigFile.CurrentSchemaVersion)
        {
            reason = $"schemaVersion {envelope.SchemaVersion} is not supported (expected {PipelineConfigFile.CurrentSchemaVersion})";
            return false;
        }
        if (envelope.TenantId != tenantId || envelope.PipelineId != pipelineId)
        {
            reason = $"path encodes {tenantId.Value}/{pipelineId.Value} but payload encodes {envelope.TenantId.Value}/{envelope.PipelineId.Value}";
            return false;
        }
        var config = envelope.Config;
        if (config.Levels.Count > MaxLevelsPerPipeline)
        {
            reason = $"levels count {config.Levels.Count} exceeds cap {MaxLevelsPerPipeline}";
            return false;
        }
        if (config.Categories.Count > MaxCategoriesPerPipeline)
        {
            reason = $"categories count {config.Categories.Count} exceeds cap {MaxCategoriesPerPipeline}";
            return false;
        }
        if (config.Enrichers.Count > MaxEnrichersPerPipeline)
        {
            reason = $"enrichers count {config.Enrichers.Count} exceeds cap {MaxEnrichersPerPipeline}";
            return false;
        }
        if (HasBlankOrOversizedName(config.Levels, "level", MaxNameLength, out reason)
            || HasBlankOrOversizedName(config.Categories, "category", MaxNameLength, out reason)
            || HasBlankOrOversizedName(config.Enrichers, "enricher", MaxNameLength, out reason))
        {
            return false;
        }
        if (config.Levels.Distinct(StringComparer.Ordinal).Count() != config.Levels.Count)
        {
            reason = "duplicate level names in bootstrap";
            return false;
        }
        if (config.Categories.Distinct(StringComparer.Ordinal).Count() != config.Categories.Count)
        {
            reason = "duplicate category names in bootstrap";
            return false;
        }
        if (config.Enrichers.Distinct(StringComparer.Ordinal).Count() != config.Enrichers.Count)
        {
            reason = "duplicate enricher names in bootstrap";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    private static bool HasBlankOrOversizedName(
        System.Collections.Generic.IReadOnlyList<string> names,
        string kind,
        int maxLength,
        out string reason)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > maxLength)
            {
                reason = $"{kind} name length is out of range (1..{maxLength})";
                return true;
            }
        }
        reason = string.Empty;
        return false;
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
}
