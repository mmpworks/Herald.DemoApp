using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi;
using Herald.RestApi.FakeServer.Demo;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Decorator over <see cref="IPipelineAdminApi"/> that persists the pipeline's bootstrap
/// to disk after every mutation. Sibling decorator to
/// <see cref="JsonPersistingLiveViewerAdmin"/> — the two together compose the
/// project-pipeline-json-bootstrap-chrome-split disk-authority story.
/// </summary>
/// <remarks>
/// <para>
/// <b>What this decorator persists:</b> the full <see cref="Pipeline.ConfigJson"/>
/// string, wrapped in a <see cref="PipelineConfigFile"/> envelope. The string itself is
/// the QuickLogBuilder-producible / hand-editable JSON document at the heart of the
/// bootstrap; the envelope adds schemaVersion + path-identifying ids + savedAt for
/// hand-edit safety.
/// </para>
/// <para>
/// <b>What is NOT persisted here:</b> the per-level / per-category / per-enricher style
/// + active overlay. Those live in <see cref="LiveViewerStateFile"/> and are written
/// by <see cref="JsonPersistingLiveViewerAdmin"/>.
/// </para>
/// <para>
/// <b>Read pass-through:</b> Get / List / GetBatch flow straight to the inner admin
/// — disk reads happen only at boot via <see cref="PipelineConfigHydrator"/>.
/// </para>
/// <para>
/// <b>Read-modify-write atomicity:</b> per <see cref="IPipelineConfigPersister"/>'s
/// contract, the persister gates the read + write window on a per-pipeline semaphore.
/// A failure during persistence throws and propagates — callers (the SPA via HTTP)
/// see a 5xx and re-fetch to discover the on-disk lag.
/// </para>
/// </remarks>
internal sealed class JsonPersistingPipelineAdmin : IPipelineAdminApi
{
    private readonly IPipelineAdminApi _inner;
    private readonly IPipelineConfigPersister _persister;
    private readonly IPipelineRebuildCoordinator? _rebuildCoordinator;

    public JsonPersistingPipelineAdmin(
        IPipelineAdminApi inner,
        IPipelineConfigPersister persister,
        IPipelineRebuildCoordinator? rebuildCoordinator = null)
    {
        System.ArgumentNullException.ThrowIfNull(inner);
        System.ArgumentNullException.ThrowIfNull(persister);
        _inner = inner;
        _persister = persister;
        _rebuildCoordinator = rebuildCoordinator;
    }

    // --- Read pass-through ------------------------------------------------

    /// <inheritdoc/>
    public Task<PipelineList> ListAsync(TenantId tenantId, ListPipelinesRequest request, CancellationToken ct)
        => _inner.ListAsync(tenantId, request, ct);

    /// <inheritdoc/>
    public Task<Pipeline?> GetAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
        => _inner.GetAsync(tenantId, pipelineId, ct);

    /// <inheritdoc/>
    public Task<BatchResult<PipelineId, Pipeline>> GetBatchAsync(
        TenantId tenantId, IReadOnlyList<PipelineId> pipelineIds, CancellationToken ct)
        => _inner.GetBatchAsync(tenantId, pipelineIds, ct);

    // --- Mutate-and-persist ----------------------------------------------

    /// <inheritdoc/>
    public async Task<Pipeline> CreateAsync(TenantId tenantId, CreatePipelineRequest request, CancellationToken ct)
    {
        var created = await _inner.CreateAsync(tenantId, request, ct).ConfigureAwait(false);
        await _persister.PersistAsync(tenantId, created.Id, ct).ConfigureAwait(false);
        return created;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> UpdateAsync(
        TenantId tenantId, PipelineId pipelineId, UpdatePipelineRequest request, CancellationToken ct)
    {
        var updated = await _inner.UpdateAsync(tenantId, pipelineId, request, ct).ConfigureAwait(false);
        await _persister.PersistAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
    {
        await _inner.DeleteAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        // Delete intentionally does NOT remove the on-disk file — the operator's
        // bootstrap JSON is preserved so a follow-up hand-restore is possible. A future
        // "purge" verb can clear the artifact when the spec calls for it.

        // Route the delete to the live runtime: the coordinator tears down the
        // tenant's live pipeline so no further drained event reaches a pipeline
        // the operator removed. Optional — tests that exercise the admin in
        // isolation pass null. The other tenants' pipelines are untouched.
        if (_rebuildCoordinator is not null)
        {
            await _rebuildCoordinator.OnPipelineDeletedAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public Task<Pipeline> ReloadAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
        // Reload doesn't change the bootstrap; pass-through.
        => _inner.ReloadAsync(tenantId, pipelineId, ct);

    /// <inheritdoc/>
    public async Task<Pipeline> PauseAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
    {
        var paused = await _inner.PauseAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        // Pause does not modify the bootstrap; the wire-side ModifiedAt bump is
        // captured in PauseAsync's response but the bootstrap envelope on disk is
        // unchanged. No persistence write needed.
        return paused;
    }

    /// <inheritdoc/>
    public async Task<Pipeline> ResumeAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct)
    {
        var resumed = await _inner.ResumeAsync(tenantId, pipelineId, ct).ConfigureAwait(false);
        return resumed;
    }

    /// <inheritdoc/>
    public async Task<BatchResult<PipelineId, Pipeline>> ReloadBatchAsync(
        TenantId tenantId, IReadOnlyList<PipelineId> pipelineIds, CancellationToken ct)
        => await _inner.ReloadBatchAsync(tenantId, pipelineIds, ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<BatchResult<PipelineId, Pipeline>> UpdateBatchAsync(
        TenantId tenantId, IReadOnlyList<BatchPipelineUpdate> updates, CancellationToken ct)
    {
        var result = await _inner.UpdateBatchAsync(tenantId, updates, ct).ConfigureAwait(false);
        // Persist each successfully updated pipeline. The persister is per-pipeline so
        // a single tenant batch produces N writes (one per pipeline gate); writes to
        // distinct pipelines do not serialize against each other.
        foreach (var entry in result.Entries)
        {
            if (entry.Outcome == BatchOutcome.Found)
            {
                await _persister.PersistAsync(tenantId, entry.Key, ct).ConfigureAwait(false);
            }
        }
        return result;
    }

    /// <inheritdoc/>
    public async Task<BatchResult<PipelineId, BatchDeleteResult>> DeleteBatchAsync(
        TenantId tenantId, IReadOnlyList<PipelineId> pipelineIds, CancellationToken ct)
    {
        // See DeleteAsync — bootstrap files are preserved on delete.
        var result = await _inner.DeleteBatchAsync(tenantId, pipelineIds, ct).ConfigureAwait(false);

        // Route each successful delete to the live runtime, matching DeleteAsync.
        // Only entries the inner admin actually found are torn down; a miss never
        // tears down a live pipeline.
        if (_rebuildCoordinator is not null)
        {
            foreach (var entry in result.Entries)
            {
                if (entry.Outcome == BatchOutcome.Found)
                {
                    await _rebuildCoordinator.OnPipelineDeletedAsync(tenantId, entry.Key, ct).ConfigureAwait(false);
                }
            }
        }
        return result;
    }
}
