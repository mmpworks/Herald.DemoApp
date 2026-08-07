using System;
using System.Threading;
using System.Threading.Tasks;

namespace Herald.RestApi.FakeServer.Storage;

/// <summary>
/// Cross-decorator surface for "the bootstrap on disk needs to match what's in
/// <see cref="Pipeline.ConfigJson"/> right now." Implemented once by
/// <see cref="PipelineConfigPersister"/>; consumed by both
/// <see cref="JsonPersistingPipelineAdmin"/> (after pipeline CRUD mutations) and
/// <see cref="JsonPersistingLiveViewerAdmin"/> (after a Create/Delete/Reorder or a
/// min-level / flight-recorder change — Steve's rule 7 in the
/// project-pipeline-json-bootstrap-chrome-split memory doc).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a shared service instead of nested decorators:</b> the LiveViewer admin's
/// bootstrap-mutating verbs would otherwise need a back-reference to the Pipeline
/// admin decorator, which creates a service-graph cycle. A standalone persister
/// breaks the cycle — each decorator depends on this surface, not on each other.
/// </para>
/// <para>
/// <b>Read-modify-write atomicity:</b> the implementation takes a per-pipeline
/// semaphore around the read + parse + write window so two concurrent bootstrap
/// mutators (e.g. two SPA tabs adding levels simultaneously) cannot interleave their
/// disk writes. Inter-process synchronization is out of scope — the FakeServer is
/// single-writer per the OSS scope rule.
/// </para>
/// </remarks>
internal interface IPipelineConfigPersister
{
    /// <summary>
    /// Reconciles the on-disk bootstrap file with the current in-memory state for the
    /// named pipeline. Reads <see cref="Pipeline.ConfigJson"/>, wraps it in the
    /// <see cref="PipelineConfigFile"/> envelope, and writes atomically.
    /// </summary>
    /// <exception cref="NotFoundException">
    /// Thrown when the named tenant or pipeline is not in the store. Callers should not
    /// observe this; the inner mutator runs first and would have already raised.
    /// </exception>
    Task PersistAsync(TenantId tenantId, PipelineId pipelineId, CancellationToken ct);

    /// <summary>
    /// Mutates the pipeline's bootstrap in-memory <see cref="Pipeline.ConfigJson"/>
    /// and persists the result to disk under the same per-pipeline gate. The
    /// <paramref name="mutator"/> receives a parsed <see cref="PipelineBootstrap"/>
    /// and returns the post-mutation document; the persister handles round-tripping
    /// to / from the <see cref="Pipeline.ConfigJson"/> string.
    /// </summary>
    Task MutateAsync(
        TenantId tenantId,
        PipelineId pipelineId,
        Func<PipelineBootstrap, PipelineBootstrap> mutator,
        CancellationToken ct);
}
