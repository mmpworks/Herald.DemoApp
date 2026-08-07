using System.Linq;
using Herald.RestApi.FakeServer.Demo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>GET /api/diagnostics/pipeline-health</c> — the readable answer to "is the green
/// control plane lying?" (FINDING 1).
/// </summary>
/// <remarks>
/// <para>
/// The other sink/catalog endpoints answer 200 from in-memory stores regardless of whether
/// the live Herald.OSS pipeline actually built and is draining. That is the gap the chaos
/// pass surfaced: a cold start that fails to build the pipeline still answers
/// <c>GET /sinks</c> with 200, so a liveness probe looks healthy while ZERO events flow.
/// </para>
/// <para>
/// This endpoint reads <see cref="LivePipelineHost.HealthSnapshot"/> — the host's own view of
/// whether the build committed, degraded (up but one or more live sinks unavailable), or
/// faulted (the build threw or the drain crashed). It returns 200 with the state for Healthy /
/// Degraded / Building, and 503 for Faulted so an external health check treats a dead drain as
/// unhealthy instead of green. The status code is the machine signal; the body carries the
/// operator-facing detail and the list of live sinks that could not be wired.
/// </para>
/// </remarks>
internal static class PipelineHealthEndpoints
{
    internal static IEndpointRouteBuilder MapPipelineHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/diagnostics/pipeline-health", (LivePipelineHost host) =>
        {
            var snapshot = host.HealthSnapshot;
            var body = new PipelineHealthResponse(
                State: snapshot.State.ToString().ToLowerInvariant(),
                Detail: snapshot.Detail,
                UnavailableSinks: snapshot.UnavailableSinks
                    .Select(s => new UnavailableSinkInfo(s.Kind, s.Name, s.Reason.ToString(), s.Detail))
                    .ToArray());

            // Faulted means a dead drain behind an otherwise-up host: signal it as 503 so a
            // probe does not read the green control plane as healthy. Degraded is still 200 —
            // the pipeline is up and flowing its buildable sinks; the body says what is missing.
            return snapshot.State == PipelineHealthState.Faulted
                ? Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(body);
        }).WithTags("Diagnostics");

        return app;
    }
}

/// <summary>Response body for <c>GET /api/diagnostics/pipeline-health</c>.</summary>
internal sealed record PipelineHealthResponse(
    string State,
    string? Detail,
    System.Collections.Generic.IReadOnlyList<UnavailableSinkInfo> UnavailableSinks);

/// <summary>One live sink the build could not wire, surfaced on the health response.</summary>
internal sealed record UnavailableSinkInfo(string Kind, string Name, string Reason, string? Detail);
