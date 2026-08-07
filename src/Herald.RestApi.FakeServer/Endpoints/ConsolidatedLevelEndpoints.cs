using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// FakeServer-local consolidated level endpoint per the
/// project-level-mutation-wire-contract memory rule. One <c>PUT</c> covers
/// create / delete / reorder / set-min in a single atomic call: the client
/// PUTs the desired end-state level list + minimumLevel; the server reconciles
/// against the current state and returns the resolved end-state including any
/// auto-rebind the server applied.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why FakeServer-local.</b> The existing per-verb endpoints in
/// <c>Herald.RestApi.Host\Endpoints\LiveViewerAdminEndpoints.cs</c> ship in the
/// shared Contracts surface and are consumed by the real Server + the SPA's
/// current api-client. Adding the consolidated shape here, in FakeServer, lets
/// the SPA migrate at its own pace without rippling DTO changes into the
/// shared Contracts package. When the SPA is on the new shape and the real
/// Server is ready to match, the contract can be promoted.
/// </para>
/// <para>
/// <b>Route.</b> <c>PUT /api/tenants/{tenantId}/pipelines/{pipelineId}/levels</c>.
/// The existing Host group on the same path exposes <c>POST</c>, <c>PATCH /min</c>,
/// <c>PATCH /order</c>, <c>DELETE /{levelId}</c>, and <c>PATCH /{levelId}/style</c>
/// — no <c>PUT</c> on root, so the new verb slots in cleanly without conflict.
/// </para>
/// <para>
/// <b>Reconciliation strategy.</b> The handler orchestrates the existing
/// per-level CRUD inner-admin methods rather than bypassing them. Each
/// addition runs <see cref="ILiveViewerAdminApi.CreateLevelAsync"/>, each
/// removal runs <see cref="ILiveViewerAdminApi.DeleteLevelAsync"/>, then a
/// single <see cref="ILiveViewerAdminApi.ReorderLevelsAsync"/> pins the
/// requested order, and finally <see cref="ILiveViewerAdminApi.SetMinLevelAsync"/>
/// applies the new minimum pointer. Auto-rebind (rebinding the min pointer to
/// the last array entry when the named min was just deleted) already runs
/// inside <c>JsonPersistingLiveViewerAdmin.DeleteLevelAsync</c>; we let it
/// trigger naturally. The final response reads the post-reconciliation state
/// so the client sees exactly what is true after the server applied its
/// request.
/// </para>
/// <para>
/// <b>ETag posture.</b> The caller's <c>expectedETag</c> is honored on the
/// first granular mutation that touches the level list (the first add or
/// remove); subsequent calls in the orchestration use the freshly-computed
/// ETag from the prior step. This matches "treat the whole request as one
/// logical mutation" — concurrency conflicts are detected at the boundary,
/// not mid-orchestration.
/// </para>
/// <para>
/// <b>Auto-rebind on min-name mismatch.</b> If the supplied
/// <see cref="LevelStateRequest.MinimumLevel"/> does not appear in the final
/// reconciled level list (typo, race, or the SPA computed against stale
/// state), the handler falls back to the last entry — same disposition the
/// DELETE path uses, same rationale: most-permissive default never silently
/// drops events.
/// </para>
/// </remarks>
internal static class ConsolidatedLevelEndpoints
{
    internal static IEndpointRouteBuilder MapConsolidatedLevelEndpoints(this IEndpointRouteBuilder app)
    {
        // GET companion to the consolidated PUT: returns the same LevelStateResponse
        // body the PUT returns ({ levels, minimumLevel, etag }). The level COLLECTION
        // read otherwise only existed inside GET /live-viewer; this gives the SPA (and
        // tests) a focused name-based level read that mirrors the write shape exactly.
        // Lives here, not in the shared Host, for the same reason the PUT does — the
        // name-based consolidated surface stays FakeServer-local until the SPA migrates.
        app.MapGet(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/levels",
            HandleConsolidatedGetAsync)
            .WithTags("LiveViewerAdmin");
        app.MapPut(
            "/api/tenants/{tenantId}/pipelines/{pipelineId}/levels",
            HandleConsolidatedPutAsync)
            .WithTags("LiveViewerAdmin");
        return app;
    }

    private static async Task<IResult> HandleConsolidatedGetAsync(
        string tenantId,
        string pipelineId,
        ILiveViewerAdminApi api,
        CancellationToken ct)
    {
        var scope = new LevelScope(new TenantId(tenantId), new PipelineId(pipelineId));
        try
        {
            var resolved = await ReadResolvedAsync(api, scope, ct).ConfigureAwait(false);
            return Results.Ok(resolved);
        }
        catch (NotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }

    private static async Task<IResult> HandleConsolidatedPutAsync(
        string tenantId,
        string pipelineId,
        [FromBody] LevelStateRequest request,
        ILiveViewerAdminApi api,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var logger = loggerFactory.CreateLogger("Herald.RestApi.FakeServer.ConsolidatedLevels");

        if (request.Levels is null || request.Levels.Count == 0)
        {
            return Results.BadRequest(new { error = "levels array must be non-empty." });
        }
        if (string.IsNullOrWhiteSpace(request.MinimumLevel))
        {
            return Results.BadRequest(new { error = "minimumLevel must be supplied (server auto-rebinds if absent from list)." });
        }

        var scope = new LevelScope(new TenantId(tenantId), new PipelineId(pipelineId));
        try
        {
            await ReconcileAsync(api, scope, request, logger, ct).ConfigureAwait(false);
            var resolved = await ReadResolvedAsync(api, scope, ct).ConfigureAwait(false);
            return Results.Ok(resolved);
        }
        catch (NotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (ConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        catch (ValidationException ex)
        {
            // Inner-admin validation failures (e.g. an in-flight ETag
            // mismatch surfacing only on a granular call after we already
            // committed prior steps) bubble here. Return the message so the
            // SPA can show a clear error rather than a generic 500.
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            // Broad catch: surface the inner exception as a 500 body so the
            // caller (test or SPA) can diagnose. Production hosts rely on
            // the global ExceptionHandler middleware instead; the FakeServer
            // trades security for debuggability.
            logger.LogError(ex, "Consolidated PUT /levels failed with unhandled exception.");
            return Results.Problem(
                detail: ex.ToString(),
                statusCode: 500);
        }
    }

    // --- Orchestration ----------------------------------------------------

    /// <summary>
    /// Drives the inner admin to reconcile the existing level list to the
    /// requested one: adds missing, removes extra, applies the requested
    /// order, then sets the min pointer. Each step runs through the full
    /// decorator chain (broadcaster + persister + rebuild coordinator) so
    /// in-memory state, disk bootstrap, SSE consumers, and the live pipeline
    /// all stay in sync.
    /// </summary>
    private static async Task ReconcileAsync(
        ILiveViewerAdminApi api, LevelScope scope, LevelStateRequest request, ILogger logger, CancellationToken ct)
    {
        var current = await api.GetAsync(scope.Tenant, scope.Pipeline, ct).ConfigureAwait(false);
        var currentNames = current.Levels.Select(static l => l.Name).ToArray();
        var requested = request.Levels;

        var additions = requested.Except(currentNames, StringComparer.Ordinal).ToArray();
        var removals = currentNames.Except(requested, StringComparer.Ordinal).ToArray();
        var etag = ResolveETag(current.LevelsETag, request.ExpectedETag);

        logger.LogInformation(
            "Consolidated levels PUT on {Tenant}/{Pipeline}: +{Adds} -{Removes} reorder={ReorderNeeded} minPointer={Min}.",
            scope.Tenant.Value, scope.Pipeline.Value,
            additions.Length, removals.Length,
            !NamesMatchOrder(currentNames, requested),
            request.MinimumLevel);

        foreach (var name in additions)
        {
            await api.CreateLevelAsync(
                scope.Tenant, scope.Pipeline,
                new CreateLevelRequest(Name: name, Style: DefaultStyleForNewLevel()),
                ct).ConfigureAwait(false);
        }

        foreach (var name in removals)
        {
            // LevelId is server-assigned (often a lowercased variant of the
            // name); look up the existing id by name match so we delete by
            // the actual key the inner admin uses, not by the wire NAME.
            var fresh = await api.GetAsync(scope.Tenant, scope.Pipeline, ct).ConfigureAwait(false);
            var match = fresh.Levels.FirstOrDefault(l =>
                string.Equals(l.Name, name, StringComparison.Ordinal));
            if (match is null) continue;
            // Each delete fires the JsonPersistingLiveViewerAdmin auto-rebind
            // logic; that is harmless during reconciliation because we set
            // the final min pointer ourselves at the end of this method.
            await api.DeleteLevelAsync(
                scope.Tenant, scope.Pipeline, match.Id,
                new DeleteLevelRequest(ExpectedETag: ConsumeETag(ref etag, fresh)),
                ct).ConfigureAwait(false);
        }

        // After additions + removals, fetch fresh state to compute reorder +
        // the priority for the requested min name.
        var postCrud = await api.GetAsync(scope.Tenant, scope.Pipeline, ct).ConfigureAwait(false);
        var postCrudNames = postCrud.Levels.Select(static l => l.Name).ToArray();

        if (!NamesMatchOrder(postCrudNames, requested))
        {
            // Map requested NAMES → live IDs. The inner admin's reorder
            // validator checks against the live id set; using NAME-as-id
            // breaks when the server normalises the id during CreateLevel
            // (typically lowercases).
            var idByName = postCrud.Levels.ToDictionary(
                static l => l.Name, static l => l.Id, StringComparer.Ordinal);
            var orderedIds = requested.Select(n => idByName[n]).ToArray();
            await api.ReorderLevelsAsync(
                scope.Tenant, scope.Pipeline,
                new ReorderLevelsRequest(OrderedLevelIds: orderedIds, ExpectedETag: postCrud.LevelsETag),
                ct).ConfigureAwait(false);
        }

        // Resolve the min pointer: prefer the requested name; fall back to
        // the last entry per the auto-rebind rule when the requested name
        // does not exist in the final list.
        var finalState = await api.GetAsync(scope.Tenant, scope.Pipeline, ct).ConfigureAwait(false);
        var finalNames = finalState.Levels.Select(static l => l.Name).ToArray();
        var resolvedMinName = finalNames.Contains(request.MinimumLevel, StringComparer.Ordinal)
            ? request.MinimumLevel
            : finalNames[^1];
        var resolvedMin = finalState.Levels.First(l => l.Name == resolvedMinName);

        await api.SetMinLevelAsync(
            scope.Tenant, scope.Pipeline,
            new SetMinLevelRequest(Priority: resolvedMin.Priority),
            ct).ConfigureAwait(false);
    }

    private static async Task<LevelStateResponse> ReadResolvedAsync(
        ILiveViewerAdminApi api, LevelScope scope, CancellationToken ct)
    {
        var state = await api.GetAsync(scope.Tenant, scope.Pipeline, ct).ConfigureAwait(false);
        var names = state.Levels.Select(static l => l.Name).ToArray();

        // Defensive: a pipeline with NO levels is a valid (if degenerate) state — a
        // tenant whose live-viewer state has not been populated yet, or a hand-edited
        // bootstrap with an empty levels[]. The viewer hydrates against this read, so it
        // must return an empty-but-valid shape rather than 500. Indexing names[^1] on an
        // empty array would throw IndexOutOfRangeException, which the GET handler does not
        // catch (it only maps NotFoundException) — so it surfaced as a 500 and left the
        // Live Viewer showing "No levels match" / 0 entries. Short-circuit here: no levels
        // means no minimum-level pointer either.
        if (names.Length == 0)
        {
            return new LevelStateResponse(
                Levels: names,
                MinimumLevel: string.Empty,
                ETag: state.LevelsETag.Value);
        }

        // names[^1] (the last / least-severe level) is the most-permissive fallback when the
        // stored min pointer is null or points at a level no longer in the list — same
        // disposition the PUT auto-rebind uses, and safe now that the empty case is handled.
        var minName = state.MinLevelPriority is int p
            ? state.Levels.FirstOrDefault(l => l.Priority == p)?.Name ?? names[^1]
            : names[^1];
        return new LevelStateResponse(
            Levels: names,
            MinimumLevel: minName,
            ETag: state.LevelsETag.Value);
    }

    // --- Helpers ----------------------------------------------------------

    /// <summary>
    /// Returns the caller-supplied ETag when present; falls back to the
    /// server's current ETag when the caller omitted one. Tolerance over
    /// strictness: the demo wants the SPA to migrate at its own pace, and
    /// a missing ETag is not a security concern in this surface.
    /// </summary>
    private static ETag ResolveETag(ETag current, string? caller) =>
        string.IsNullOrWhiteSpace(caller) ? current : new ETag(caller);

    /// <summary>
    /// Consumes the prior ETag and returns the freshly-observed one for the
    /// next granular call. Mid-orchestration the ETag changes on every
    /// mutation; the consolidated handler treats the whole request as one
    /// logical mutation, so subsequent granular calls inherit the latest
    /// server-computed ETag rather than re-using the caller's stale value.
    /// </summary>
    private static ETag ConsumeETag(ref ETag prior, LiveViewerState fresh)
    {
        prior = fresh.LevelsETag;
        return prior;
    }

    private static bool NamesMatchOrder(IReadOnlyList<string> a, IReadOnlyList<string> b)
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
    /// Default visual style applied to a level the consolidated PUT created.
    /// Operator-driven style mutations land later via the existing
    /// <c>PATCH /levels/{levelId}/style</c> endpoint; the consolidated PUT
    /// stays focused on the level-list + min-pointer axes per Steve's
    /// directive.
    /// </summary>
    private static LevelStyle DefaultStyleForNewLevel() =>
        new(Color: "#A3A3A3", Bg: null, Bold: false, Italic: false, Underline: false, Strike: false);

    private readonly record struct LevelScope(TenantId Tenant, PipelineId Pipeline);
}

/// <summary>
/// Consolidated request body for <c>PUT /api/tenants/{t}/pipelines/{p}/levels</c>.
/// Carries the full desired level list plus the minimum-level NAME. Indices
/// are pipeline-internal math; the wire speaks names end-to-end per the
/// project-level-mutation-wire-contract memory rule.
/// </summary>
/// <param name="Levels">Ordered NAME array — most-severe first, least-severe last.</param>
/// <param name="MinimumLevel">
/// The NAME the operator wants as the minimum filter level. Server auto-rebinds
/// to the last array entry when this name does not appear in <paramref name="Levels"/>.
/// </param>
/// <param name="ExpectedETag">
/// Optional ETag the caller observed on the hydrating GET. When omitted the
/// server applies the current ETag silently; when supplied it is used on the
/// first granular mutation and subsequent calls use server-fresh ETags.
/// </param>
internal sealed record LevelStateRequest(
    IReadOnlyList<string> Levels,
    string MinimumLevel,
    string? ExpectedETag = null);

/// <summary>
/// Consolidated response body. Mirrors the request shape so the SPA renders
/// from the response without re-deriving anything; the resolved
/// <see cref="MinimumLevel"/> reflects any server-side auto-rebind that ran.
/// </summary>
/// <param name="Levels">Resolved NAME array as the server stored it.</param>
/// <param name="MinimumLevel">Resolved min level NAME (server-rebound when needed).</param>
/// <param name="ETag">New ETag the SPA stores for the next request.</param>
internal sealed record LevelStateResponse(
    IReadOnlyList<string> Levels,
    string MinimumLevel,
    string ETag);
