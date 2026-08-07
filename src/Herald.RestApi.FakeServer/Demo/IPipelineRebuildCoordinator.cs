using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Storage;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Surface the bootstrap persister calls after a successful mutation lands on
/// disk. The implementation decides whether the diff between
/// <paramref name="before"/> and <paramref name="after"/> demands a runtime
/// pipeline swap; chrome-only or category-only changes skip the swap.
/// </summary>
/// <remarks>
/// <para>
/// <b>Decoupling.</b> The persister owns disk semantics; this surface owns
/// runtime impact. Keeping the two responsibilities separate lets the
/// persister stay testable without a live pipeline, and lets a future
/// no-op coordinator be substituted for unit tests that exercise the
/// persister alone.
/// </para>
/// <para>
/// <b>Diff posture.</b> Implementations compare the pre- and post-mutation
/// bootstraps directly rather than relying on per-call shapes (e.g.
/// "OnLevelsChanged"); the persister already holds both objects under the
/// per-pipeline gate, so the diff is cheap and never produces a false
/// rebuild trigger.
/// </para>
/// </remarks>
internal interface IPipelineRebuildCoordinator
{
    /// <summary>
    /// Invoked by <see cref="IPipelineConfigPersister"/> after a successful
    /// mutation. Implementations decide whether the diff demands a pipeline
    /// rebuild + swap. Awaited under the persister's per-pipeline gate so a
    /// concurrent second mutation cannot observe a half-applied swap.
    /// </summary>
    Task OnBootstrapMutatedAsync(
        TenantId tenantId,
        PipelineId pipelineId,
        PipelineBootstrap before,
        PipelineBootstrap after,
        CancellationToken ct);

    /// <summary>
    /// Invoked after a pipeline is deleted through the admin CRUD surface.
    /// Implementations tear down the live pipeline for that tenant so no
    /// further drained event reaches a pipeline the operator removed. The
    /// other tenants' pipelines are untouched.
    /// </summary>
    /// <remarks>
    /// Symmetric with <see cref="OnBootstrapMutatedAsync"/>: a config mutation
    /// rebuilds the tenant's live pipeline, a delete removes it. Both route the
    /// admin-surface change to its live-runtime effect through this one seam, so
    /// the admin decorator never reaches into the live host directly.
    /// </remarks>
    Task OnPipelineDeletedAsync(
        TenantId tenantId,
        PipelineId pipelineId,
        CancellationToken ct);
}
