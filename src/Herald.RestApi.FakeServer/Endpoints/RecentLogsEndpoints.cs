using System;
using System.Text.Json;
using Herald.RestApi;
using System.Collections.Generic;
using Herald.RestApi.Host.Sse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Herald.RestApi.FakeServer.Endpoints;

// 2026-05-23: dashboard-jsx push — added by Tom.
// The Live Viewer JSX prototype hits GET /api/logs/recent?count=200 on mount to pre-fill
// the feed before the SSE stream takes over. Without this endpoint the JSX shows an empty
// feed for the first second or two of streaming, which felt jarring to a fresh operator
// opening the page. The endpoint pulls from the same EventStreamBuffer the synthetic feed
// publishes into, so the pre-roll is consistent with what the SSE stream is about to deliver.

/// <summary>
/// Maps <c>GET /api/logs/recent?count=200</c> — a warm-start snapshot of the most-recently
/// retained envelopes from the shared <see cref="EventStreamBuffer"/>. Intended as a one-shot
/// pre-fill for the Live Viewer feed; the live tail is served by
/// <c>GET /api/logs/stream</c> (SSE).
/// </summary>
internal static class RecentLogsEndpoints
{
    internal static IEndpointRouteBuilder MapRecentLogsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/logs/recent", (
            [FromQuery] int? count,
            EventStreamBuffer buffer,
            JsonSerializerOptions json) =>
        {
            // Clamp to the buffer's MaxBufferedEvents-ish ceiling. The JSX defaults to 200;
            // we cap at 2,000 to keep payload size sane if a caller asks for more.
            var requested = count is null or <= 0 ? DefaultCount : Math.Min(count.Value, MaxCount);
            // The warm-start is a LOG pre-roll. The shared EventStreamBuffer also carries
            // config-change envelopes (cross-tab re-hydration hints) which have no level,
            // no template, and no message - if they reach the feed the viewer renders a
            // blank row. Herald.OSS gates on LEVEL: a frame with no level is not a log, so
            // the feed endpoint filters to kind "log" only. Cross-tab config-change still
            // flows on GET /api/logs/stream for tabs that subscribe to it.
            var snapshot = buffer.SnapshotRecent(requested);
            var logsOnly = new List<EventEnvelope>(snapshot.Count);
            foreach (var envelope in snapshot)
            {
                if (string.Equals(envelope.Kind.Value, LogKind, StringComparison.Ordinal))
                {
                    logsOnly.Add(envelope);
                }
            }
            // Serialize with the same JsonSerializerOptions the SSE writer uses so the wire
            // shape matches exactly — same kind/severity/message/properties layout, same
            // envelope discriminator handling.
            return Results.Json(logsOnly, json);
        }).WithTags("LogStream");

        return app;
    }

    private const string LogKind = "log";

    private const int DefaultCount = 200;
    private const int MaxCount = 2000;
}
