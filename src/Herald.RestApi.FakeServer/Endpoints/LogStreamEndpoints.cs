using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.Host.Sse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>GET /api/logs/stream</c> — a convenience alias for the Dashboard Live View tab that
/// projects the demo tenant's event stream without forcing the caller to specify the tenant on
/// the URL.
/// </summary>
/// <remarks>
/// <para>
/// The canonical per-tenant stream is the Host-supplied <c>GET /api/tenants/{tenantId}/events/stream</c>.
/// This alias resolves the tenant from <see cref="DemoOptions.SeedTenantId"/> so the Dashboard
/// Live View can subscribe with a single static URL during demos.
/// </para>
/// <para>
/// When the host runs without demo mode, the alias still works but defaults to the demo seed
/// tenant — callers should prefer the tenant-explicit route in any non-demo context.
/// </para>
/// </remarks>
internal static class LogStreamEndpoints
{
    internal static IEndpointRouteBuilder MapLogStreamEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/logs/stream", async (
            [FromQuery] string? tenantId,
            [FromQuery] string? pipelineId,
            [FromQuery] LogLevel? minSeverity,
            [FromQuery(Name = "kind")] string[]? kindFilter,
            [FromQuery] string? resumeFrom,
            HttpContext http,
            IEventStreamApi stream,
            JsonSerializerOptions json,
            IOptions<FakeServerOptions> options,
            CancellationToken ct) =>
        {
            var resolvedTenant = string.IsNullOrEmpty(tenantId)
                ? options.Value.Demo.SeedTenantId
                : new TenantId(tenantId);

            var request = new SubscribeRequest(
                PipelineId: string.IsNullOrEmpty(pipelineId) ? null : new PipelineId(pipelineId),
                MinSeverity: minSeverity,
                KindFilter: BuildKindFilter(kindFilter),
                ResumeFrom: resumeFrom);

            await SseWriter.WriteAsync(
                http.Response,
                stream.SubscribeAsync(resolvedTenant, request, ct),
                json,
                heartbeatCadence: null,
                ct: ct);
        }).WithTags("LogStream");

        return app;
    }

    private static IReadOnlySet<EventKind>? BuildKindFilter(string[]? raw)
    {
        if (raw is null or { Length: 0 })
        {
            return null;
        }
        var set = new HashSet<EventKind>();
        foreach (var value in raw)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                set.Add(new EventKind(value));
            }
        }
        return set.Count == 0 ? null : set;
    }
}
