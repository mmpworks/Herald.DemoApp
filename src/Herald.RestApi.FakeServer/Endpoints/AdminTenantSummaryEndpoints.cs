using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>GET /api/admin/tenants</c> — the RICH per-tenant summary the admin SPA
/// dashboard reads on mount. Each entry carries
/// <c>{ id, name, edition, demoMode, sinks[], pipeline, health }</c>, composed
/// server-side from surfaces that already exist.
/// </summary>
/// <remarks>
/// <para>
/// The narrow <see cref="Tenant"/> DTO on <c>/api/tenants</c> carries only
/// <c>Id / DisplayName / CreatedAt / ModifiedAt</c>. The dashboard needs more, but
/// <see cref="Tenant"/> is a stable public contract in
/// <c>Herald.RestApi.Contracts</c> and is NOT widened here. Instead this endpoint
/// joins the narrow tenant store with the fake's own runtime surfaces and returns a
/// FakeServer-local summary DTO. The existing <c>/api/tenants</c> CRUD is untouched.
/// </para>
/// <para>
/// <b>Composition sources</b> (all pre-existing, no new architecture):
/// </para>
/// <list type="bullet">
///   <item><description><c>id / name</c> — <see cref="InMemoryTenantStore.Snapshot"/> (the narrow tenant record).</description></item>
///   <item><description><c>pipeline</c> — the tenant's first pipeline via <see cref="InMemoryTenantStore.SnapshotPipelines"/> (id / name / status).</description></item>
///   <item><description><c>sinks[]</c> — the pipeline's bootstrap <c>sinks[]</c> projected through <see cref="BootstrapSinkCodec.ToInstances"/>, the ONE codec the seed + GET /sinks already use.</description></item>
///   <item><description><c>health</c> — <see cref="LivePipelineHost.HealthSnapshotFor(string)"/>, the same per-tenant snapshot the health endpoint reads.</description></item>
///   <item><description><c>edition / demoMode</c> — <see cref="EditionCapabilityState.Current"/>'s edition label (Community at boot, the activated edition after a license activation) and the live demo-mode answer <see cref="IDemoModeTagSource.Current"/> exposes (host demo-mode OR an activated demo-watermark license). Same source the drain stamps with.</description></item>
/// </list>
/// <para>
/// <b>live flag.</b> Each summary carries whether the tenant currently has a live
/// pipeline (<see cref="LivePipelineHost.LiveTenants"/>). A tenant in the store whose
/// pipeline was never admitted (waiting server) or was torn down reads <c>live:false</c>
/// with a Building health state — the honest answer, not a green chip over a dead
/// pipeline. This reflects a tenant add (new store entry) / remove (gone from the
/// snapshot) on the next read.
/// </para>
/// </remarks>
internal static class AdminTenantSummaryEndpoints
{
    internal static IEndpointRouteBuilder MapAdminTenantSummaryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/tenants", (
            InMemoryTenantStore tenants,
            LivePipelineHost host,
            SinkCatalog catalog,
            EditionCapabilityState edition,
            IDemoModeTagSource demoTagSource,
            JsonSerializerOptions jsonOptions) =>
        {
            // Resolve edition + demo-mode ONCE — process-wide state, identical for every
            // tenant in this single-license fake. Reading through the holder means an
            // activation flips every tenant's edition to the activated label without a
            // restart. The demo flag is the live answer the drain reads, so an activated
            // demo token flips it without a restart either.
            var editionLabel = edition.Current.Edition;
            var demoMode = demoTagSource.Current.IsActive;

            // LiveTenants is normalized; the store's tenant ids are raw. Build a set so the
            // per-tenant live? lookup is a normalized-key membership test.
            var live = new HashSet<string>(
                host.LiveTenants.Select(MMP.Herald.Quick.HeraldTenant.Normalize),
                StringComparer.OrdinalIgnoreCase);

            var summaries = tenants.Snapshot()
                .Select(t => BuildSummary(t, tenants, host, catalog, jsonOptions, live, editionLabel, demoMode))
                .ToArray();

            return Results.Ok(new AdminTenantSummaryList(summaries));
        }).WithTags("AdminTenants");

        return app;
    }

    // Composes one tenant's rich summary from the narrow record + the runtime surfaces.
    // Kept as a static helper so the endpoint body stays a single read and the join is
    // testable in isolation if a future test wants it.
    private static AdminTenantSummary BuildSummary(
        Tenant tenant,
        InMemoryTenantStore tenants,
        LivePipelineHost host,
        SinkCatalog catalog,
        JsonSerializerOptions jsonOptions,
        HashSet<string> live,
        string edition,
        bool demoMode)
    {
        var normalizedId = MMP.Herald.Quick.HeraldTenant.Normalize(tenant.Id.Value);
        var isLive = live.Contains(normalizedId);

        // The DemoApp model is one pipeline per tenant; take the first (lowest-id) pipeline
        // as the tenant's pipeline. A tenant with no pipeline (mid-create) carries null.
        var pipeline = tenants.SnapshotPipelines(tenant.Id).FirstOrDefault();
        var pipelineSummary = pipeline is null
            ? null
            : new AdminPipelineSummary(
                Id: pipeline.Id.Value,
                Name: pipeline.DisplayName,
                Status: pipeline.Status.ToString());

        var sinks = ProjectSinks(pipeline, catalog, jsonOptions);
        var health = ProjectHealth(host.HealthSnapshotFor(tenant.Id.Value));

        return new AdminTenantSummary(
            Id: tenant.Id.Value,
            Name: tenant.DisplayName,
            Edition: edition,
            DemoMode: demoMode,
            Live: isLive,
            Pipeline: pipelineSummary,
            Sinks: sinks,
            Health: health);
    }

    // Projects the pipeline's authoritative bootstrap sinks[] into the read-model through
    // the ONE codec the seed + GET /sinks use, so the dashboard sees the same sink shape
    // everywhere. An empty / malformed config yields an empty list rather than throwing —
    // the dashboard is the public first impression and must not 500 on a bad config blob.
    private static IReadOnlyList<SinkInstance> ProjectSinks(
        Pipeline? pipeline, SinkCatalog catalog, JsonSerializerOptions jsonOptions)
    {
        if (pipeline is null || string.IsNullOrWhiteSpace(pipeline.ConfigJson))
        {
            return Array.Empty<SinkInstance>();
        }

        try
        {
            using var doc = JsonDocument.Parse(pipeline.ConfigJson);
            JsonElement? sinks = doc.RootElement.TryGetProperty("sinks", out var s) ? s.Clone() : null;
            return BootstrapSinkCodec.ToInstances(sinks, catalog);
        }
        catch (JsonException)
        {
            return Array.Empty<SinkInstance>();
        }
    }

    // Projects the live host's per-tenant health snapshot to the wire shape, matching the
    // shape GET /api/diagnostics/pipeline-health already returns (lowercase state + the
    // unavailable-sink detail list) so the SPA has one health normalizer for both routes.
    private static AdminTenantHealth ProjectHealth(PipelineHealthSnapshot snapshot) =>
        new(
            State: snapshot.State.ToString().ToLowerInvariant(),
            Detail: snapshot.Detail,
            UnavailableSinks: snapshot.UnavailableSinks
                .Select(s => new UnavailableSinkInfo(s.Kind, s.Name, s.Reason.ToString(), s.Detail))
                .ToArray());
}

/// <summary>Response body for <c>GET /api/admin/tenants</c>.</summary>
/// <param name="Tenants">The rich per-tenant summaries, id-ascending.</param>
/// <remarks>
/// Internal because it reuses the internal <see cref="UnavailableSinkInfo"/> health
/// shape (defined alongside the health endpoint). The SPA reads the JSON projection,
/// not the .NET type, so internal accessibility costs the consumer nothing while
/// avoiding a parallel public sink-info type.
/// </remarks>
internal sealed record AdminTenantSummaryList(IReadOnlyList<AdminTenantSummary> Tenants);

/// <summary>
/// The rich per-tenant dashboard summary. FakeServer-local — deliberately NOT the
/// narrow <c>Herald.RestApi.Contracts.Tenant</c> DTO, which stays a stable public
/// contract carrying only id / name / timestamps.
/// </summary>
/// <param name="Id">Tenant id (raw, matching the narrow tenant record + the CRUD routes).</param>
/// <param name="Name">Operator-visible display name.</param>
/// <param name="Edition">Process edition label (<c>"Community"</c> / <c>"Pro"</c> / ...). Process-wide in this single-license fake.</param>
/// <param name="DemoMode">True when the demo watermark is in effect (host demo-mode OR an activated demo-watermark license).</param>
/// <param name="Live">True when this tenant currently has a live pipeline in the host.</param>
/// <param name="Pipeline">The tenant's pipeline summary, or null when the tenant has no pipeline yet.</param>
/// <param name="Sinks">The pipeline's configured sinks, projected from the authoritative bootstrap.</param>
/// <param name="Health">The tenant's live-pipeline health snapshot.</param>
internal sealed record AdminTenantSummary(
    string Id,
    string Name,
    string Edition,
    bool DemoMode,
    bool Live,
    AdminPipelineSummary? Pipeline,
    IReadOnlyList<SinkInstance> Sinks,
    AdminTenantHealth Health);

/// <summary>A tenant's pipeline summary on the admin dashboard.</summary>
/// <param name="Id">Pipeline id.</param>
/// <param name="Name">Pipeline display name.</param>
/// <param name="Status">Pipeline status (<c>"Running"</c> / <c>"Failed"</c> / ...).</param>
internal sealed record AdminPipelineSummary(string Id, string Name, string Status);

/// <summary>
/// A tenant's live-pipeline health on the admin dashboard. Same wire shape as
/// <c>GET /api/diagnostics/pipeline-health</c> so the SPA reuses one normalizer.
/// </summary>
/// <param name="State">Lowercase health state: <c>"building" | "healthy" | "degraded" | "faulted"</c>.</param>
/// <param name="Detail">Operator-facing detail, or null when healthy.</param>
/// <param name="UnavailableSinks">Live sinks the build could not wire (empty when healthy).</param>
internal sealed record AdminTenantHealth(
    string State,
    string? Detail,
    IReadOnlyList<UnavailableSinkInfo> UnavailableSinks);
