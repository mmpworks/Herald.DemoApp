using Herald.RestApi.FakeServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>GET /api/system/edition-capabilities</c> — the render-gate envelope the Dashboard reads
/// on mount per OSS-INSTALL-EXPERIENCE-PLAN section 6.
/// </summary>
internal static class EditionCapabilityEndpoints
{
    internal static IEndpointRouteBuilder MapEditionCapabilityEndpoints(this IEndpointRouteBuilder app)
    {
        // Read through the mutable holder so the boot probe the SPA re-runs on every
        // reload reflects the CURRENT edition. Before activation that is Community
        // (paidSurfacesAvailable:false → the locked gate); after a successful
        // activation it is the activated Pro envelope (paidSurfacesAvailable:true),
        // so a reload of the same process stays unlocked.
        app.MapGet("/api/system/edition-capabilities", (EditionCapabilityState edition) =>
            Results.Ok(edition.Current))
            .WithTags("System");

        return app;
    }
}
