using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi;
using Herald.RestApi.Testing;
using Microsoft.Extensions.Logging;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Decorator over <see cref="ILiveViewerAdminApi"/> that persists per-pipeline state
/// across the BOOTSTRAP file and the CHROME file per the
/// project-pipeline-json-bootstrap-chrome-split memory rule. Sibling to
/// <see cref="JsonPersistingPipelineAdmin"/> on the pipeline-admin surface.
/// </summary>
/// <remarks>
/// <para>
/// <b>Decorator order:</b> outermost is <c>LiveViewerConfigChangeBroadcaster</c> (SSE),
/// middle is this class (disk persistence), innermost is <c>InMemoryLiveViewerAdmin</c>
/// (state). The SSE broadcast fires only after the inner mutation succeeds AND the disk
/// write completes; a peer that immediately fetches the live-viewer state sees the same
/// values the disk records.
/// </para>
/// <para>
/// <b>Mutation routing</b> (Steve's rule 7 from the memory doc):
/// </para>
/// <list type="bullet">
///   <item><description><b>PATCH style</b> on level / category / enricher → CHROME file only.
///     <b>PATCH active</b> on category / enricher → CHROME file only.
///     <b>PATCH enricher config</b> → CHROME file only.</description></item>
///   <item><description><b>POST / DELETE / Reorder</b> on level / category / enricher →
///     BOTH files. Bootstrap gets the name array updated (add / remove / reorder);
///     chrome gets the matching entry added / preserved-as-dead-data / no-op.</description></item>
///   <item><description><b>PATCH min-level</b>, <b>PATCH flight-recorder</b> → BOOTSTRAP only.
///     Wire still uses a priority NUMBER (SPA contract); this decorator translates the
///     priority back to the bootstrap level NAME at write time.</description></item>
/// </list>
/// <para>
/// <b>Read pass-through:</b> <see cref="GetAsync"/> goes straight to the inner admin —
/// the in-memory state is already the join the SPA expects.
/// </para>
/// <para>
/// <b>Failure mode:</b> a persistence I/O exception is treated as a hard fault — the
/// inner mutation has already advanced the in-memory state, but the disk now lags.
/// We log loudly and re-throw; the SPA's optimistic-update machinery rolls back, the
/// next hydrate GET reflects the real in-memory state, and a follow-up restart re-reads
/// disk (which is now behind in-memory until the operator re-triggers the mutation).
/// </para>
/// </remarks>
internal sealed class JsonPersistingLiveViewerAdmin : ILiveViewerAdminApi
{
    private readonly ILiveViewerAdminApi _inner;
    private readonly InMemoryTenantStore _store;
    private readonly IPipelineConfigPersister _bootstrapPersister;
    private readonly string _chromeDirectory;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<JsonPersistingLiveViewerAdmin> _logger;
    private readonly TimeProvider _clock;

    // Per-pipeline gate around the chrome file. Distinct from the persister's
    // bootstrap gate — chrome writes and bootstrap writes are independent on-disk
    // resources; serializing them together would create false contention for
    // mutations that touch only one side (e.g. SetLevelStyle, SetMinLevel).
    private readonly ConcurrentDictionary<(TenantId, PipelineId), SemaphoreSlim> _chromeGates = new();

    public JsonPersistingLiveViewerAdmin(
        ILiveViewerAdminApi inner,
        InMemoryTenantStore store,
        IPipelineConfigPersister bootstrapPersister,
        string chromeDirectory,
        JsonSerializerOptions jsonOptions,
        ILogger<JsonPersistingLiveViewerAdmin> logger,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(bootstrapPersister);
        ArgumentException.ThrowIfNullOrWhiteSpace(chromeDirectory);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(logger);
        _inner = inner;
        _store = store;
        _bootstrapPersister = bootstrapPersister;
        _chromeDirectory = chromeDirectory;
        _jsonOptions = jsonOptions;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    // --- Read pass-through ------------------------------------------------

    /// <inheritdoc/>
    public Task<LiveViewerState> GetAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
        => _inner.GetAsync(tenantId, pipelineId, ct);

    // --- Chrome-only mutations -------------------------------------------

    /// <inheritdoc/>
    public Task<Pipeline> SetLevelStyleAsync(
        TenantId tenantId, PipelineId pipelineId, LevelId levelId,
        UpdateLevelStyleRequest request, CancellationToken ct) =>
        AfterInnerWriteChromeOnly(tenantId, pipelineId, ct,
            () => _inner.SetLevelStyleAsync(tenantId, pipelineId, levelId, request, ct));

    /// <inheritdoc/>
    public Task<Pipeline> SetCategoryStyleAsync(
        TenantId tenantId, PipelineId pipelineId, CategoryId categoryId,
        UpdateCategoryStyleRequest request, CancellationToken ct) =>
        AfterInnerWriteChromeOnly(tenantId, pipelineId, ct,
            () => _inner.SetCategoryStyleAsync(tenantId, pipelineId, categoryId, request, ct));

    /// <inheritdoc/>
    public Task<Pipeline> SetCategoryActiveAsync(
        TenantId tenantId, PipelineId pipelineId, CategoryId categoryId,
        SetCategoryActiveRequest request, CancellationToken ct) =>
        AfterInnerWriteChromeOnly(tenantId, pipelineId, ct,
            () => _inner.SetCategoryActiveAsync(tenantId, pipelineId, categoryId, request, ct));

    /// <inheritdoc/>
    public Task<Pipeline> SetEnricherStyleAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        UpdateEnricherStyleRequest request, CancellationToken ct) =>
        AfterInnerWriteChromeOnly(tenantId, pipelineId, ct,
            () => _inner.SetEnricherStyleAsync(tenantId, pipelineId, enricherId, request, ct));

    /// <inheritdoc/>
    public Task<Pipeline> SetEnricherActiveAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        SetEnricherActiveRequest request, CancellationToken ct) =>
        AfterInnerWriteChromeOnly(tenantId, pipelineId, ct,
            () => _inner.SetEnricherActiveAsync(tenantId, pipelineId, enricherId, request, ct));

    /// <inheritdoc/>
    public Task<Pipeline> SetEnricherConfigAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        UpdateEnricherConfigRequest request, CancellationToken ct) =>
        AfterInnerWriteChromeOnly(tenantId, pipelineId, ct,
            () => _inner.SetEnricherConfigAsync(tenantId, pipelineId, enricherId, request, ct));

    // --- Bootstrap-only mutations ----------------------------------------

    /// <inheritdoc/>
    public async Task<Pipeline> SetMinLevelAsync(
        TenantId tenantId, PipelineId pipelineId,
        SetMinLevelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.SetMinLevelAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        var levelName = ResolveLevelNameAt(tenantId, pipelineId, request.Priority);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            // Set the new min pointer AND re-clamp the FR floor so it never sits ABOVE
            // the new min. Raising the min past the FR marker would otherwise leave the
            // FR floor more severe than the filter; we clamp it down to == min (a valid
            // position). Only acts when an FR entry is present.
            current => ReclampFlightRecorderFloorBelowMin(current with { MinimumLevel = levelName }, levelName),
            ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <summary>
    /// Keeps the flight-recorder floor at or below the minimum filter (never above it).
    /// The bootstrap's <c>Levels</c> array is ordered most-severe-first, so "at or below
    /// min in severity" means an index &gt;= the min's index. When raising the min would
    /// leave the FR floor ABOVE min (a more-severe index than min), the floor is clamped
    /// DOWN to the same level as min. Sitting at the same level as min is valid - and is
    /// the only option when min is the most-verbose level, since there is nowhere below
    /// it. No-op when no FR entry exists or the floor is already at-or-below min.
    /// </summary>
    private static PipelineBootstrap ReclampFlightRecorderFloorBelowMin(
        PipelineBootstrap current, string? minLevelName)
    {
        var fr = PipelineBootstrapNormalizer.FindFlightRecorder(current.Loggers);
        if (fr is null || string.IsNullOrWhiteSpace(minLevelName))
        {
            return current;
        }

        var levels = current.Levels;
        var minIndex = IndexOfOrdinal(levels, minLevelName);
        if (minIndex < 0)
        {
            return current; // min name not in the level list; nothing to clamp against
        }

        var frIndex = string.IsNullOrWhiteSpace(fr.MinimumLevel)
            ? levels.Count - 1   // absent floor defaults to most-verbose (last) level
            : IndexOfOrdinal(levels, fr.MinimumLevel);

        // Floor already at or below min (same or later index = same or more verbose) ->
        // nothing to do. Only clamp when the floor sits ABOVE min (earlier index = more
        // severe), which a min raise can cause.
        if (frIndex >= minIndex)
        {
            return current;
        }

        // Clamp the floor down to the same level as min. == min is a valid FR position;
        // the floor stays armed (the operator's intent to record survives a min raise).
        return ReplaceFlightRecorder(current, fr, levels[minIndex]);
    }

    private static PipelineBootstrap ReplaceFlightRecorder(
        PipelineBootstrap current, LoggerEntry fr, string newFloorName)
    {
        var rewritten = new List<LoggerEntry>(current.Loggers.Count);
        foreach (var entry in current.Loggers)
        {
            rewritten.Add(ReferenceEquals(entry, fr)
                ? entry with { MinimumLevel = newFloorName }
                : entry);
        }
        return current with { Loggers = rewritten };
    }

    private static int IndexOfOrdinal(IReadOnlyList<string> names, string target)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], target, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> SetFlightRecorderAsync(
        TenantId tenantId, PipelineId pipelineId,
        SetFlightRecorderRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.SetFlightRecorderAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        var levelName = ResolveLevelNameAt(tenantId, pipelineId, request.Priority);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => UpsertFlightRecorderLogger(current, levelName, request.Enabled),
            ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <summary>
    /// Upserts the flight-recorder entry in the bootstrap's loggers array. Preserves
    /// the entry's <see cref="LoggerEntry.BufferSize"/> + <see cref="LoggerEntry.TriggerLevel"/>
    /// across PATCHes that only change the threshold or armed flag — the SPA-driven
    /// SetFlightRecorderAsync surface only carries the two SPA-relevant fields, so a
    /// straight overwrite would silently revert Pro-tier customisations the operator
    /// applied via the JSON-config / programmatic path.
    /// <para>
    /// Arm/disarm ONLY: when no FR entry exists this returns the bootstrap unchanged. It
    /// never CREATES an FR entry - loggers[] is the sole source of truth for FR presence,
    /// so a removed fr stays removed. The operator re-adds FR from the catalog.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per the project-flight-recorder-becomes-logger memory rule the entry's PRESENCE
    /// is what makes the SPA's FR button visible. This method always keeps the entry
    /// present — even when <paramref name="enabled"/> is false — so the button stays on
    /// screen and the operator's level pick survives a toggle-off / toggle-on cycle. To
    /// remove the FR button entirely the operator deletes the entry via a future CRUD
    /// verb; today the SPA contract only flips the armed flag.
    /// </para>
    /// </remarks>
    private static PipelineBootstrap UpsertFlightRecorderLogger(
        PipelineBootstrap current, string? levelName, bool enabled)
    {
        var loggers = new List<LoggerEntry>(current.Loggers.Count + 1);
        var replaced = false;
        foreach (var entry in current.Loggers)
        {
            if (!replaced
                && string.Equals(entry.Kind, LoggerKinds.FlightRecorder, StringComparison.Ordinal))
            {
                // Only patch the SPA-driven fields; preserve customised buffer/trigger.
                loggers.Add(entry with
                {
                    MinimumLevel = levelName,
                    Enabled = enabled,
                });
                replaced = true;
            }
            else
            {
                loggers.Add(entry);
            }
        }
        if (!replaced)
        {
            // No FR entry in loggers[]: do NOT create one. loggers[] is the SOLE source
            // of truth for FR presence - arm/disarm + the level pointer only ever act on
            // an EXISTING entry. The operator adds FR from the catalog (which inserts the
            // chain entry); a SetFlightRecorder PATCH against an absent FR is a no-op so a
            // removed fr stays removed across save + restart. Returning current unchanged
            // (not the rebuilt list) keeps this allocation-free on the no-op path.
            return current;
        }
        return current with { Loggers = loggers };
    }

    /// <summary>
    /// Returns the loggers array with any flight-recorder entry's
    /// <see cref="LoggerEntry.MinimumLevel"/> rebound to the LAST entry in
    /// <paramref name="newLevelNames"/> when it matched
    /// <paramref name="deletedLevelName"/>. No-op when no entry exists, the
    /// entry's threshold pointed elsewhere, or the new level array is empty —
    /// same shape returned, no extra allocation in the common path.
    /// </summary>
    /// <remarks>
    /// Per project-level-mutation-wire-contract auto-rebind rule: when a CRUD
    /// op invalidates a level pointer, the server rebinds to the last array
    /// entry (least severe = most permissive) and returns the resolved name.
    /// For the FR pointer this preserves the operator's intent to have an
    /// armed FR; if they truly want FR off they toggle the entry's
    /// <see cref="LoggerEntry.Enabled"/> field separately. Falls back to
    /// clearing the pointer only when the new level array is empty (extreme
    /// case — operator deleted every level).
    /// </remarks>
    private static IReadOnlyList<LoggerEntry> RebindFlightRecorderMinimumIfMatches(
        IReadOnlyList<LoggerEntry> loggers,
        string deletedLevelName,
        IReadOnlyList<string> newLevelNames)
    {
        var fr = PipelineBootstrapNormalizer.FindFlightRecorder(loggers);
        if (fr is null || !string.Equals(fr.MinimumLevel, deletedLevelName, StringComparison.Ordinal))
        {
            return loggers;
        }
        var rebound = newLevelNames.Count > 0 ? newLevelNames[^1] : null;
        var rewritten = new List<LoggerEntry>(loggers.Count);
        foreach (var entry in loggers)
        {
            if (ReferenceEquals(entry, fr))
            {
                rewritten.Add(entry with { MinimumLevel = rebound });
            }
            else
            {
                rewritten.Add(entry);
            }
        }
        return rewritten;
    }

    // --- Bootstrap + chrome mutations ------------------------------------

    /// <inheritdoc/>
    public async Task<Pipeline> CreateLevelAsync(
        TenantId tenantId, PipelineId pipelineId,
        CreateLevelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.CreateLevelAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        var newLevelNames = SnapshotLevelNames(tenantId, pipelineId);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with { Levels = newLevelNames },
            ct).ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> DeleteLevelAsync(
        TenantId tenantId, PipelineId pipelineId, LevelId levelId,
        DeleteLevelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.DeleteLevelAsync(tenantId, pipelineId, levelId, request, ct).ConfigureAwait(false);
        var newLevelNames = SnapshotLevelNames(tenantId, pipelineId);
        // Auto-rebind per project-level-mutation-wire-contract: when the
        // deleted level was the MinimumLevel target, rebind to the LAST
        // entry in the new level array (least-severe = most permissive
        // default). Never silently null the pointer — that would change the
        // pipeline's filter disposition from "show events at-or-above min"
        // to "no minimum applied," which is a different operational
        // posture. Showing-everything is the safer fallback.
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with
            {
                Levels = newLevelNames,
                MinimumLevel = current.MinimumLevel == levelId.Value && newLevelNames.Count > 0
                    ? newLevelNames[^1]
                    : current.MinimumLevel,
                // FR threshold sits in the loggers array; rebind its
                // MinimumLevel field to the last entry when the deleted level
                // was the target. The entry stays (presence keeps the SPA's
                // FR button visible); the operator's intent to have an FR
                // armed at the new threshold survives the level deletion.
                Loggers = RebindFlightRecorderMinimumIfMatches(current.Loggers, levelId.Value, newLevelNames),
            },
            ct).ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> ReorderLevelsAsync(
        TenantId tenantId, PipelineId pipelineId,
        ReorderLevelsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.ReorderLevelsAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        var newLevelNames = SnapshotLevelNames(tenantId, pipelineId);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with { Levels = newLevelNames },
            ct).ConfigureAwait(false);
        // Chrome is name-keyed so reorder doesn't change chrome content — but we still
        // write to keep the chrome's ETag and savedAt in sync with the in-memory state.
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> CreateCategoryAsync(
        TenantId tenantId, PipelineId pipelineId,
        CreateCategoryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.CreateCategoryAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        var newCategoryNames = SnapshotCategoryNames(tenantId, pipelineId);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with { Categories = newCategoryNames },
            ct).ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> DeleteCategoryAsync(
        TenantId tenantId, PipelineId pipelineId, CategoryId categoryId,
        DeleteCategoryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.DeleteCategoryAsync(tenantId, pipelineId, categoryId, request, ct).ConfigureAwait(false);
        var newCategoryNames = SnapshotCategoryNames(tenantId, pipelineId);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with { Categories = newCategoryNames },
            ct).ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> CreateEnricherAsync(
        TenantId tenantId, PipelineId pipelineId,
        CreateEnricherRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.CreateEnricherAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        var newEnricherNames = SnapshotEnricherNames(tenantId, pipelineId);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with { Enrichers = newEnricherNames },
            ct).ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> DeleteEnricherAsync(
        TenantId tenantId, PipelineId pipelineId, EnricherId enricherId,
        DeleteEnricherRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateIds(tenantId, pipelineId);
        var pipeline = await _inner.DeleteEnricherAsync(tenantId, pipelineId, enricherId, request, ct).ConfigureAwait(false);
        var newEnricherNames = SnapshotEnricherNames(tenantId, pipelineId);
        await _bootstrapPersister.MutateAsync(tenantId, pipelineId,
            current => current with { Enrichers = newEnricherNames },
            ct).ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    // --- Helpers ---------------------------------------------------------

    /// <summary>
    /// Invokes the inner mutation and then writes the chrome file only. Used for the
    /// style + active + enricher-config PATCHes that do not change identity or order.
    /// </summary>
    private async Task<Pipeline> AfterInnerWriteChromeOnly(
        TenantId tenantId, PipelineId pipelineId, CancellationToken ct,
        Func<Task<Pipeline>> innerCall)
    {
        ValidateIds(tenantId, pipelineId);
        var pipeline = await innerCall().ConfigureAwait(false);
        await WriteChromeFileAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return pipeline;
    }

    /// <summary>
    /// Snapshots the in-memory state and writes the chrome file atomically under the
    /// per-pipeline gate. Throws on disk-IO failure so the caller sees a 5xx and the
    /// SPA can roll back its optimistic update.
    /// </summary>
    private async Task WriteChromeFileAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
    {
        var gate = _chromeGates.GetOrAdd((tenantId, pipelineId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _inner.GetAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
            var envelope = LiveViewerChromeSnapshot.Build(
                tenantId, pipelineId, state,
                enricherConfigsByName: new Dictionary<string, JsonElement>(),
                savedAt: _clock.GetUtcNow());
            var path = LiveViewerStatePaths.ResolveFilePath(_chromeDirectory, tenantId, pipelineId);
            var tmpPath = path + ".tmp";
            await using (var stream = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, envelope, _jsonOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tmpPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(ex,
                "Live Viewer chrome persistence failed for tenant {Tenant} pipeline {Pipeline}; "
                + "in-memory state advanced but disk lags. Caller will see a 5xx.",
                tenantId.Value, pipelineId.Value);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads the current level NAME list from the in-memory state. Used by the
    /// bootstrap mutator closures so the bootstrap stays a strict NAME projection of
    /// the in-memory state after every CRUD verb.
    /// </summary>
    private IReadOnlyList<string> SnapshotLevelNames(TenantId tenantId, PipelineId pipelineId)
    {
        var state = _inner.GetAsync(tenantId, pipelineId, CancellationToken.None)
            .GetAwaiter().GetResult();
        return state.Levels.Select(static l => l.Name).ToArray();
    }

    private IReadOnlyList<string> SnapshotCategoryNames(TenantId tenantId, PipelineId pipelineId)
    {
        var state = _inner.GetAsync(tenantId, pipelineId, CancellationToken.None)
            .GetAwaiter().GetResult();
        return state.Categories.Select(static c => c.Name).ToArray();
    }

    /// <summary>
    /// Projects the in-memory enricher panel (field-keyed) onto the bootstrap's
    /// enrichers[] EXECUTION list (class-keyed). The live-viewer panel keys on the
    /// emitted snake field-name; the bootstrap needs the deduped backing Core CLASS
    /// names so EnricherKindRegistry.Reconstruct can rebuild the chain on reload.
    /// <see cref="Demo.EnricherFieldMap.ClassesForFields"/> reverses the class-to-field
    /// expansion (process_id + process_name -> one ProcessIdLogEnricher) and DROPS
    /// tint-only field-names (invoice_id, an operator-added inline-token enricher) that
    /// have no Core backing. This is the fix for the single-id collapse: the panel keeps
    /// every field in the chrome file, but the execution list only ever carries class
    /// names. Without this reverse-map the bootstrap got field-names, Reconstruct skipped
    /// them all as unknown kinds, and the drain enricher chain went empty.
    /// </summary>
    private IReadOnlyList<string> SnapshotEnricherNames(TenantId tenantId, PipelineId pipelineId)
    {
        var state = _inner.GetAsync(tenantId, pipelineId, CancellationToken.None)
            .GetAwaiter().GetResult();
        var fieldNames = state.Enrichers.Select(static e => e.Name);
        return Demo.EnricherFieldMap.ClassesForFields(fieldNames);
    }

    /// <summary>
    /// Resolves a wire priority NUMBER to the level NAME at that priority. Returns
    /// null when the priority is null. Throws when the priority is out of range —
    /// defensive against a programmer error; the inner admin's validator already runs
    /// first and would have raised on a real bad-priority request from the wire.
    /// </summary>
    private string? ResolveLevelNameAt(TenantId tenantId, PipelineId pipelineId, int? priority)
    {
        if (priority is not int p)
        {
            return null;
        }
        var state = _inner.GetAsync(tenantId, pipelineId, CancellationToken.None)
            .GetAwaiter().GetResult();
        var match = state.Levels.FirstOrDefault(l => l.Priority == p);
        if (match is null)
        {
            throw new InvalidOperationException(
                $"Cannot translate priority {p} to a level name on {tenantId.Value}/{pipelineId.Value}; "
                + "no level at that priority.");
        }
        return match.Name;
    }

    /// <summary>
    /// Path-traversal defense at the decorator door. Validates ids BEFORE invoking the
    /// inner so a hostile id never touches the in-memory store either; rejecting at the
    /// boundary keeps memory + disk aligned even on failed-validation requests.
    /// </summary>
    private static void ValidateIds(TenantId tenantId, PipelineId pipelineId)
    {
        LiveViewerStatePaths.RequireSafeId(tenantId.Value, "tenantId");
        LiveViewerStatePaths.RequireSafeId(pipelineId.Value, "pipelineId");
    }
}
