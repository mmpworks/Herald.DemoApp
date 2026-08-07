using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.Extensions.Logging;
using MMP.Herald.Quick;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Default <see cref="IPipelineRebuildCoordinator"/>. Diffs the pre- and
/// post-mutation bootstraps; if runtime-relevant fields differ, builds a
/// fresh <see cref="MMP.Herald.Quick.QuickLogBuilder"/> via
/// <see cref="PipelineBootstrapToBuilder"/> and hands it to
/// <see cref="LivePipelineHost.RebuildAsync"/> for an atomic swap.
/// </summary>
/// <remarks>
/// <para>
/// <b>Diff matrix.</b> Rebuild iff any of these fields differ:
/// </para>
/// <list type="bullet">
///   <item><description><c>Levels</c> (count or any name)</description></item>
///   <item><description><c>MinimumLevel</c></description></item>
///   <item><description><c>Loggers</c> (kind / name / level / bufferSize / triggerLevel / enabled — the FR entry's shape)</description></item>
///   <item><description><c>Enrichers</c> (per Steve's matrix — enrichers run inline)</description></item>
/// </list>
/// <para>
/// <b>Skip.</b> Bootstrap mutations that only differ in <c>Categories</c>
/// skip the rebuild — categories are pass-through structured JSON and have
/// no runtime impact (per the project-category-is-passthrough-structured-json
/// memory rule). Chrome-only mutations (style, color, active flags on
/// categories) never reach this coordinator because the
/// <c>JsonPersistingLiveViewerAdmin</c>'s chrome path does not invoke the
/// persister.
/// </para>
/// <para>
/// <b>Tenant-aware dispatch.</b> A mutation rebuilds the MUTATING tenant's
/// live pipeline via <see cref="LivePipelineHost.RebuildAsync(string, PipelineBootstrapToBuilder.BuildResult, System.Threading.CancellationToken)"/>,
/// and a delete tears it down via <see cref="LivePipelineHost.RemoveTenantAsync"/>.
/// The seed tenant flows through the same path as any other — its id resolves
/// to its own live pipeline — so the single-tenant DemoApp behaves exactly as
/// before while a multi-tenant host routes Company A's edit to A's pipeline and
/// Company B's to B's. A tenant with no live pipeline (one the admission gate
/// rejected on a waiting server, or one that was already removed) reports
/// success=false / removed=false and is logged, never silently applied.
/// </para>
/// <para>
/// <b>Admission gate.</b> The gate fires at tenant BUILD time
/// (<see cref="LivePipelineHost.BuildOneTenant"/>), not here. A non-seed tenant
/// the active license does not admit never enters the host's live map, so
/// <see cref="LivePipelineHost.RebuildAsync(string, PipelineBootstrapToBuilder.BuildResult, System.Threading.CancellationToken)"/>
/// finds nothing to swap and returns false. The coordinator therefore respects
/// the gate by construction — it neither re-runs nor bypasses it.
/// </para>
/// <para>
/// <b>Iolo note — gate-held await.</b> The persister calls
/// <see cref="OnBootstrapMutatedAsync"/> WHILE holding the per-pipeline
/// gate. That serialises rebuilds against further mutations on the same
/// pipeline, which is the right safety property — but it does mean the
/// PATCH response sits on the wire until the rebuild's
/// <see cref="LivePipelineHost.RebuildAsync"/> returns. For a typical
/// PipelineStrategy.Default rebuild that's milliseconds; if Steve later
/// wants the PATCH to respond before the rebuild completes, the dispatch
/// can switch to fire-and-forget at the call site without changing the
/// coordinator's contract.
/// </para>
/// </remarks>
internal sealed class PipelineRebuildCoordinator : IPipelineRebuildCoordinator
{
    private readonly Func<LivePipelineHost> _liveHostAccessor;
    private readonly Func<string?> _loopbackUrlAccessor;
    private readonly ILogger<PipelineRebuildCoordinator> _logger;

    public PipelineRebuildCoordinator(
        Func<LivePipelineHost> liveHostAccessor,
        Func<string?> loopbackUrlAccessor,
        ILogger<PipelineRebuildCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(liveHostAccessor);
        ArgumentNullException.ThrowIfNull(loopbackUrlAccessor);
        ArgumentNullException.ThrowIfNull(logger);
        _liveHostAccessor = liveHostAccessor;
        _loopbackUrlAccessor = loopbackUrlAccessor;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task OnBootstrapMutatedAsync(
        TenantId tenantId,
        PipelineId pipelineId,
        PipelineBootstrap before,
        PipelineBootstrap after,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        if (!RequiresRebuild(before, after, out var reason))
        {
            _logger.LogDebug(
                "Bootstrap mutation on {Tenant}/{Pipeline} is runtime-irrelevant ({Reason}); skipping rebuild.",
                tenantId.Value, pipelineId.Value, reason);
            return;
        }

        _logger.LogInformation(
            "Bootstrap mutation on {Tenant}/{Pipeline} triggers rebuild ({Reason}).",
            tenantId.Value, pipelineId.Value, reason);

        var liveHost = _liveHostAccessor();
        var loopbackUrl = _loopbackUrlAccessor();
        if (string.IsNullOrEmpty(loopbackUrl))
        {
            // TestServer or other environments where the pipeline build was
            // skipped (no bound addresses). The rebuild is a no-op; the
            // bootstrap mutation still persisted to disk, so a future real
            // boot picks it up.
            _logger.LogDebug(
                "Loopback URL unavailable (TestServer?); skipping rebuild on {Tenant}/{Pipeline}.",
                tenantId.Value, pipelineId.Value);
            return;
        }
        // BuildWithEnrichers so the rebuild swaps the enricher chain in lockstep
        // with the pipeline - an enrichers[] mutation takes effect on the next
        // drained event without a second reconstruction.
        var built = PipelineBootstrapToBuilder.BuildWithEnrichers(
            after, loopbackUrl, builderName: $"herald-demo-{tenantId.Value}", logger: _logger);

        // Route the rebuild to the MUTATION's tenant, not the seed. The seed
        // tenant flows through this same call (its id resolves to its own live
        // pipeline), so seed behaviour is unchanged; a non-seed tenant rebuilds
        // its OWN pipeline. RebuildAsync only swaps a tenant that already has a
        // live pipeline in the host's map — a tenant the admission gate rejected
        // on a WAITING server never entered that map, so this returns false and
        // is logged below rather than silently applied. The gate is enforced at
        // tenant BUILD time (LivePipelineHost.BuildOneTenant); the coordinator
        // does not re-run it here and must not bypass it.
        var tenant = HeraldTenant.Normalize(tenantId.Value);
        var success = await liveHost.RebuildAsync(tenant, built, ct).ConfigureAwait(false);

        if (!success)
        {
            _logger.LogWarning(
                "Rebuild on {Tenant}/{Pipeline} reported success=false; the tenant has no live pipeline "
                + "(not admitted on a waiting server, or hot reload unavailable) — the mutation persisted to "
                + "disk but was not applied to a live runtime.",
                tenantId.Value, pipelineId.Value);
        }
    }

    /// <inheritdoc/>
    public async Task OnPipelineDeletedAsync(
        TenantId tenantId,
        PipelineId pipelineId,
        CancellationToken ct)
    {
        var liveHost = _liveHostAccessor();
        var tenant = HeraldTenant.Normalize(tenantId.Value);

        // Cascade-remove the tenant's live pipeline so no further drained event
        // reaches it. Returns false when the tenant had no live pipeline (never
        // admitted, or already removed) — that is a benign no-op, not a fault.
        var removed = await liveHost.RemoveTenantAsync(tenant).ConfigureAwait(false);
        if (removed)
        {
            _logger.LogInformation(
                "Pipeline delete on {Tenant}/{Pipeline} removed the tenant's live pipeline.",
                tenantId.Value, pipelineId.Value);
        }
        else
        {
            _logger.LogDebug(
                "Pipeline delete on {Tenant}/{Pipeline}: no live pipeline to remove — skipping.",
                tenantId.Value, pipelineId.Value);
        }
    }

    /// <summary>
    /// Diffs the pre- and post-mutation bootstraps. Returns true when any
    /// runtime-relevant field has changed; sets <paramref name="reason"/> to
    /// the first field that differs so the operator log entry names what
    /// triggered the rebuild.
    /// </summary>
    private static bool RequiresRebuild(
        PipelineBootstrap before, PipelineBootstrap after, out string reason)
    {
        if (!SequenceEqualOrdinal(before.Levels, after.Levels))
        {
            reason = "levels-changed";
            return true;
        }
        if (!string.Equals(before.MinimumLevel, after.MinimumLevel, StringComparison.Ordinal))
        {
            reason = "minimum-level-changed";
            return true;
        }
        if (!SequenceEqualOrdinal(before.Enrichers, after.Enrichers))
        {
            reason = "enrichers-changed";
            return true;
        }
        if (!LoggersEquivalent(before.Loggers, after.Loggers))
        {
            reason = "loggers-changed";
            return true;
        }
        if (!SinksEquivalent(before.Sinks, after.Sinks))
        {
            // P6: a sink-only change (add / remove / config edit / runState flip incl.
            // TEST->Live) MUST rebuild so it applies live without a restart. Diffed via the
            // codec's canonical parse so the comparison is on the same authoritative shape
            // the builder wires from — not a raw JsonElement byte compare that would miss a
            // semantically-equal reorder or trip on a formatting difference.
            reason = "sinks-changed";
            return true;
        }

        // Categories are intentionally NOT compared — pass-through structured
        // JSON with no pipeline runtime impact.
        reason = "categories-or-chrome-only";
        return false;
    }

    /// <summary>
    /// Canonical sink-list equivalence: two bootstrap sink arrays are equivalent iff their
    /// codec-parsed lists match on kind, name, runState, and config (order-sensitive — the
    /// fan-out order is observable). Uses <see cref="BootstrapSinkCodec.Parse"/> so the diff
    /// is on the same authoritative shape the builder reads, and a tri-state runState flip
    /// (TEST->Live) is correctly seen as a change.
    /// </summary>
    private static bool SinksEquivalent(
        System.Text.Json.JsonElement? before, System.Text.Json.JsonElement? after)
    {
        var a = BootstrapSinkCodec.Parse(before);
        var b = BootstrapSinkCodec.Parse(after);
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Kind, b[i].Kind, StringComparison.Ordinal)) return false;
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal)) return false;
            if (!string.Equals(a[i].RunState, b[i].RunState, StringComparison.Ordinal)) return false;
            if (!ConfigEqual(a[i].Config, b[i].Config)) return false;
        }
        return true;
    }

    private static bool ConfigEqual(
        System.Collections.Generic.IReadOnlyDictionary<string, object?> a,
        System.Collections.Generic.IReadOnlyDictionary<string, object?> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out var other)) return false;
            if (!string.Equals(kvp.Value?.ToString(), other?.ToString(), StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool SequenceEqualOrdinal(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Compares two logger arrays by ordered field equality. Two arrays are
    /// equivalent iff they have the same length and every paired entry
    /// matches on Kind, Name, MinimumLevel, BufferSize, TriggerLevel,
    /// Enabled.
    /// </summary>
    private static bool LoggersEquivalent(IReadOnlyList<LoggerEntry> a, IReadOnlyList<LoggerEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var left = a[i];
            var right = b[i];
            if (!string.Equals(left.Kind, right.Kind, StringComparison.Ordinal)) return false;
            if (!string.Equals(left.Name, right.Name, StringComparison.Ordinal)) return false;
            if (!string.Equals(left.MinimumLevel, right.MinimumLevel, StringComparison.Ordinal)) return false;
            if (left.BufferSize != right.BufferSize) return false;
            if (!string.Equals(left.TriggerLevel, right.TriggerLevel, StringComparison.Ordinal)) return false;
            if (left.Enabled != right.Enabled) return false;
        }
        return true;
    }
}
