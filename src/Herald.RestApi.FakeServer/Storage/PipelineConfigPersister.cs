using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.Testing;
using Microsoft.Extensions.Logging;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Default <see cref="IPipelineConfigPersister"/> implementation. Owns per-pipeline
/// semaphores so concurrent bootstrap mutators cannot interleave reads + writes against
/// the same on-disk file.
/// </summary>
/// <remarks>
/// <para>
/// <b>Read-modify-write window:</b> <see cref="MutateAsync"/> takes the per-pipeline
/// gate before reading <see cref="Pipeline.ConfigJson"/> and holds it through the disk
/// write. <see cref="PersistAsync"/> takes the same gate. Combined with the
/// LiveViewerAdmin's per-pipeline lock and the InMemoryTenantStore's pipeline
/// dictionary semantics, two SPA tabs adding levels simultaneously serialize cleanly
/// — the second tab observes the first tab's level before its own mutator runs.
/// </para>
/// <para>
/// <b>Atomic write:</b> serializes to <c>{path}.tmp</c>, then
/// <see cref="File.Move(string, string, bool)"/> with <c>overwrite=true</c>. On NTFS
/// and POSIX both, the rename is atomic on the same volume. A reader concurrent with a
/// write sees either the prior or new content, never a half-written file.
/// </para>
/// <para>
/// <b>Failure mode:</b> a JSON-parse failure or disk-IO failure throws — callers are
/// the decorator chain, which logs loudly and lets the 5xx propagate so the SPA's
/// optimistic-update machinery rolls the wire response back. The in-memory state has
/// already advanced; a follow-up GET reveals the drift. We do not silently swallow.
/// </para>
/// </remarks>
internal sealed class PipelineConfigPersister : IPipelineConfigPersister
{
    private readonly InMemoryTenantStore _store;
    private readonly string _dataDirectory;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILogger<PipelineConfigPersister> _logger;
    private readonly TimeProvider _clock;
    private readonly IPipelineRebuildCoordinator? _rebuildCoordinator;

    // One gate per (tenant, pipeline) — same shape JsonPersistingLiveViewerAdmin uses
    // for its chrome-file writer. Different gate instance from the chrome gate; the
    // two files are independent on-disk resources and serializing them together would
    // create false contention between bootstrap and chrome mutators.
    private readonly ConcurrentDictionary<(TenantId, PipelineId), SemaphoreSlim> _gates = new();

    public PipelineConfigPersister(
        InMemoryTenantStore store,
        string dataDirectory,
        JsonSerializerOptions jsonOptions,
        ILogger<PipelineConfigPersister> logger,
        TimeProvider? clock = null,
        IPipelineRebuildCoordinator? rebuildCoordinator = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(jsonOptions);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _dataDirectory = dataDirectory;
        _jsonOptions = jsonOptions;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _rebuildCoordinator = rebuildCoordinator;
    }

    /// <inheritdoc/>
    public async Task PersistAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
    {
        LiveViewerStatePaths.RequireSafeId(tenantId.Value, "tenantId");
        LiveViewerStatePaths.RequireSafeId(pipelineId.Value, "pipelineId");

        var gate = _gates.GetOrAdd((tenantId, pipelineId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteCurrentConfigToDiskAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task MutateAsync(
        TenantId tenantId,
        PipelineId pipelineId,
        Func<PipelineBootstrap, PipelineBootstrap> mutator,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        LiveViewerStatePaths.RequireSafeId(tenantId.Value, "tenantId");
        LiveViewerStatePaths.RequireSafeId(pipelineId.Value, "pipelineId");

        var gate = _gates.GetOrAdd((tenantId, pipelineId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pipeline = ResolvePipeline(tenantId, pipelineId);
            var current = ParseBootstrap(pipeline.ConfigJson);
            var next = mutator(current);
            var nextJson = JsonSerializer.Serialize(next, _jsonOptions);
            var savedAt = _clock.GetUtcNow();
            _store.ReplacePipelineConfig(tenantId, pipelineId, nextJson, savedAt);
            var updated = pipeline with { ConfigJson = nextJson, ModifiedAt = savedAt };

            await WriteBootstrapAsync(updated, next, ct).ConfigureAwait(false);

            // Notify the rebuild coordinator AFTER disk persistence succeeds
            // and BEFORE the per-pipeline gate releases. Awaiting under the
            // gate serialises rebuilds against any concurrent second mutation
            // on the same pipeline — the next mutator does not run until the
            // current rebuild has settled. Coordinator is optional: tests
            // that exercise the persister in isolation pass null.
            if (_rebuildCoordinator is not null)
            {
                await _rebuildCoordinator.OnBootstrapMutatedAsync(
                    tenantId, pipelineId, current, next, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Resolves the pipeline record from the store. Throws <see cref="NotFoundException"/>
    /// when the named pipeline is missing — callers always invoke after an inner
    /// mutation, so this is defensive against a race where the pipeline was deleted
    /// between the inner call and the persister.
    /// </summary>
    private Pipeline ResolvePipeline(TenantId tenantId, PipelineId pipelineId)
    {
        foreach (var pipeline in _store.SnapshotPipelines(tenantId))
        {
            if (pipeline.Id == pipelineId)
            {
                return pipeline;
            }
        }
        throw new NotFoundException(
            $"Pipeline '{pipelineId.Value}' not found in tenant '{tenantId.Value}'.");
    }

    /// <summary>
    /// Reads <see cref="Pipeline.ConfigJson"/> and writes the resulting bootstrap to
    /// disk under the assumption the caller already holds the per-pipeline gate.
    /// </summary>
    private async Task WriteCurrentConfigToDiskAsync(
        TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
    {
        var pipeline = ResolvePipeline(tenantId, pipelineId);
        var bootstrap = ParseBootstrap(pipeline.ConfigJson);
        await WriteBootstrapAsync(pipeline, bootstrap, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Serializes the bootstrap envelope to a temp file and renames into place. The
    /// rename is atomic on the same volume; concurrent readers see either the prior
    /// content or the new content, never a half-written file.
    /// </summary>
    private async Task WriteBootstrapAsync(
        Pipeline pipeline, PipelineBootstrap bootstrap, CancellationToken ct)
    {
        try
        {
            var envelope = PipelineConfigFile.From(pipeline, bootstrap, _clock.GetUtcNow());
            var path = PipelineConfigPaths.ResolveFilePath(_dataDirectory, pipeline.TenantId, pipeline.Id);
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
                "Pipeline bootstrap persistence failed for tenant {Tenant} pipeline {Pipeline}; "
                + "in-memory state advanced but disk lags. Caller will see a 5xx.",
                pipeline.TenantId.Value, pipeline.Id.Value);
            throw;
        }
    }

    /// <summary>
    /// Parses the pipeline's <see cref="Pipeline.ConfigJson"/> string into a
    /// <see cref="PipelineBootstrap"/>. Returns an empty bootstrap when the string
    /// is null / empty / blank, so a brand-new pipeline created by the
    /// <see cref="IPipelineAdminApi"/> CRUD surface starts with the expected zero
    /// shape rather than throwing.
    /// </summary>
    private PipelineBootstrap ParseBootstrap(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return new PipelineBootstrap();
        }
        try
        {
            var raw = JsonSerializer.Deserialize<PipelineBootstrap>(configJson, _jsonOptions)
                      ?? new PipelineBootstrap();
            // Hoist legacy flight-recorder root fields into the canonical loggers entry
            // before any mutator sees the shape. See PipelineBootstrapNormalizer for the
            // migration rule; first write after a legacy read drops the legacy fields.
            return PipelineBootstrapNormalizer.Normalize(raw);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex,
                "Pipeline configJson is malformed; treating as empty bootstrap. Length={Length}.",
                configJson.Length);
            return new PipelineBootstrap();
        }
    }
}
