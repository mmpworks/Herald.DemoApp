using System.Threading;
using Herald.RestApi.FakeServer.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>GET /api/system/update-check</c> — which Herald.OSS and which tool version
/// this process is running, whether a newer one is published, and the command that
/// updates it.
/// </summary>
/// <remarks>
/// Deliberately NOT <c>/api/system/version</c>: that route belongs to the Contracts'
/// <c>ISystemApi</c> surface (the server's own version DTO) and is conformance-tested.
/// This endpoint answers a different question — which PACKAGES this process is running
/// and whether newer ones are published — so it gets its own route rather than shadowing
/// a stable contract.
/// </remarks>
internal static class VersionEndpoints
{
    internal static IEndpointRouteBuilder MapVersionEndpoints(this IEndpointRouteBuilder app)
    {
        // Reads the advisor's cached answer: the first caller may wait for the feed
        // lookup (capped by UpdateCheckOptions.Timeout), every later caller returns
        // immediately. The advisor never throws, so there is no failure branch here.
        app.MapGet("/api/system/update-check", async (IVersionAdvisor advisor, CancellationToken cancellationToken) =>
            Results.Ok(await advisor.GetReportAsync(cancellationToken).ConfigureAwait(false)))
            .WithTags("System");

        return app;
    }
}
