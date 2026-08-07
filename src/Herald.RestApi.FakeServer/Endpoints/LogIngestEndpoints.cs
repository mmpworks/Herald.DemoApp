using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi;
using Herald.RestApi.FakeServer;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Ingest;
using Herald.RestApi.Host.Sse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Two HTTP entry points that complete the DemoApp's "real Herald pipeline"
/// story:
/// </summary>
/// <list type="bullet">
///   <item>
///     <description>
///       <b><c>POST /api/logs/incoming</c></b> — external producer input.
///       NDJSON body of <see cref="LogEvent"/> shapes; each line is parsed and
///       enqueued to <see cref="LogEventSource"/>'s Outside input. Events
///       flow through the WHOLE pipeline (filter → render → batch → sinks).
///     </description>
///   </item>
///   <item>
///     <description>
///       <b><c>POST /api/logs/sse-publish</c></b> — internal HTTP-sink
///       loopback. NDJSON body of <see cref="LogEvent"/> shapes (emitted by
///       <c>HttpJsonLogSink</c>'s <c>JsonFormatter</c>); each line is parsed,
///       mapped to an <see cref="UnknownEventEnvelope"/> with
///       <c>RawKind = "log"</c>, and pushed straight to
///       <see cref="EventStreamBuffer.Publish"/>. Does NOT re-enter the
///       pipeline — that would loop forever because the HttpJson sink would
///       re-POST what it just published.
///     </description>
///   </item>
/// </list>
/// <remarks>
/// <para>
/// <b>Wire format.</b> Both endpoints accept the same NDJSON shape — one
/// <see cref="LogEvent"/>-equivalent JSON object per line. The shape matches
/// what <c>HttpJsonLogSink</c>'s <c>JsonFormatter</c> emits, so the loopback
/// from the sink to <c>/api/logs/sse-publish</c> is a literal round-trip of
/// what an external producer would post to <c>/api/logs/incoming</c>.
/// </para>
/// <para>
/// <b>Parse posture.</b> Lines that fail to parse are logged and skipped — a
/// single malformed line never aborts the whole batch. Always returns
/// <c>202 Accepted</c> on a non-empty body so the producer is not coupled to
/// pipeline drain time; the response body carries an <c>accepted</c> count
/// for diagnostics.
/// </para>
/// </remarks>
internal static class LogIngestEndpoints
{
    internal static IEndpointRouteBuilder MapLogIngestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/logs/incoming", HandleIncomingAsync).WithTags("LogStream");
        app.MapPost("/api/logs/sse-publish", HandleSsePublishAsync).WithTags("LogStream");
        return app;
    }

    /// <summary>
    /// External producer input. Decodes each line in the producer's wire format
    /// (sniffed for the eight JSON formats, hinted for the two TEXT formats, and
    /// Herald-native by default) and forwards every decoded event to the Source
    /// multiplexer's Outside input. Source updates its <c>LastIncomingAt</c> per
    /// event, which quiets Fake-mode emission for the configured quiet window.
    /// </summary>
    /// <remarks>
    /// The format hint is read once per request from <c>?format=</c> (preferred)
    /// or the <c>Content-Type</c> header. A single OTLP envelope or Loki push can
    /// decode to MANY events; each is forwarded independently, so the
    /// <c>accepted</c> count is per-line (one accepted line may emit several
    /// events) and a single malformed line never aborts the batch.
    /// </remarks>
    private static async Task<IResult> HandleIncomingAsync(
        HttpContext http,
        LogEventSource source,
        IngestDispatcher dispatcher,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Herald.RestApi.FakeServer.LogIngest.Incoming");
        var formatHint = ResolveFormatHint(http.Request);
        // Optional ?tenant= routes this producer's events to a specific tenant's pipeline.
        // Absent, the single-arg enqueue falls back to the seed tenant — the single-tenant
        // producer path is unchanged. A tenant-scoped producer (the Pro two-tenant demo's
        // Company A / Company B feed) names its tenant so the host routes its events into
        // that company's own pipeline and only that company's sinks.
        var tenant = ResolveTenantHint(http.Request);
        var (accepted, malformed) = await ParseAndForwardAsync(
            http.Request.Body,
            line => TryHandleIncomingLine(line, source, dispatcher, formatHint, tenant),
            ct).ConfigureAwait(false);

        return Results.Accepted(value: new { accepted, malformed });
    }

    /// <summary>
    /// Reads the optional <c>?tenant=</c> producer hint. Null when absent, so the caller
    /// falls back to the seed tenant — the single-tenant producer contract is untouched.
    /// </summary>
    private static string? ResolveTenantHint(HttpRequest request) =>
        request.Query.TryGetValue("tenant", out var values) && values.Count > 0
            && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]
            : null;

    /// <summary>Reads the optional <c>?pipeline=</c> hint for loopback attribution; null when absent.</summary>
    private static PipelineId? ResolvePipelineHint(HttpRequest request) =>
        request.Query.TryGetValue("pipeline", out var values) && values.Count > 0
            && !string.IsNullOrWhiteSpace(values[0])
            ? new PipelineId(values[0]!)
            : null;

    /// <summary>
    /// Reads the producer's format hint for the multi-format ingest. The
    /// <c>?format=</c> query value wins (an explicit operator choice); otherwise
    /// the <c>Content-Type</c> header is tried so a producer using its native MIME
    /// type still routes. Null when neither is present — the dispatcher then
    /// sniffs JSON and falls back to Herald-native.
    /// </summary>
    private static string? ResolveFormatHint(HttpRequest request)
    {
        if (request.Query.TryGetValue("format", out var values) && values.Count > 0
            && !string.IsNullOrWhiteSpace(values[0]))
        {
            return values[0];
        }
        return request.ContentType;
    }

    /// <summary>
    /// Internal HTTP-sink loopback. Parses NDJSON and pushes each event to
    /// the SSE buffer directly. Does NOT touch the Source or the pipeline.
    /// </summary>
    private static async Task<IResult> HandleSsePublishAsync(
        HttpContext http,
        EventStreamBuffer buffer,
        ILogLevelRegistry levelRegistry,
        IOptions<FakeServerOptions> options,
        JsonSerializerOptions json,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Herald.RestApi.FakeServer.LogIngest.SsePublish");
        // Optional ?tenant= / ?pipeline= attribute the loopback envelope to the PRODUCING
        // tenant. A per-tenant loopback sink (the Pro two-tenant demo) carries its tenant in
        // the URL so the SSE feed shows each company's events tagged with that company — the
        // HTTP-observable isolation. Absent, both default to the seed tenant / pipeline, so
        // the single-tenant loopback contract is unchanged.
        var tenant = ResolveTenantHint(http.Request) is { } t ? new TenantId(t) : options.Value.Demo.SeedTenantId;
        var pipeline = ResolvePipelineHint(http.Request) ?? options.Value.Demo.SeedPipelineId;

        var (accepted, malformed) = await ParseAndForwardAsync(
            http.Request.Body,
            line => TryHandleSsePublishLine(line, buffer, levelRegistry, json, tenant, pipeline, logger),
            ct).ConfigureAwait(false);

        return Results.Accepted(value: new { accepted, malformed });
    }

    // --- Shared NDJSON parsing -------------------------------------------

    /// <summary>
    /// Reads NDJSON from <paramref name="body"/> line by line and invokes
    /// <paramref name="handle"/> for each non-empty line. Returns
    /// <c>accepted</c> and <c>malformed</c> counts the response surfaces back
    /// to the producer. Reads in streaming mode so a large batch does not
    /// require holding the full body in memory.
    /// </summary>
    private static async Task<(int Accepted, int Malformed)> ParseAndForwardAsync(
        Stream body, Func<string, bool> handle, CancellationToken ct)
    {
        var accepted = 0;
        var malformed = 0;
        using var reader = new StreamReader(body, leaveOpen: true);
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (handle(line)) accepted++;
            else malformed++;
        }
        return (accepted, malformed);
    }

    // --- Line handlers ---------------------------------------------------

    /// <summary>
    /// Decodes one producer line and forwards every event it yields to the
    /// Outside input. Returns true when the line decoded (so it counts as
    /// accepted) and at least one event enqueued. A line that decodes to zero
    /// events (a valid-but-empty OTLP envelope) still counts as accepted — the
    /// producer's line was well-formed, it simply carried no records.
    /// </summary>
    private static bool TryHandleIncomingLine(
        string line, LogEventSource source, IngestDispatcher dispatcher, string? formatHint, string? tenant)
    {
        var events = dispatcher.Decode(line, formatHint);
        if (events is null) return false; // malformed for the resolved format

        var enqueuedAny = false;
        foreach (var logEvent in events)
        {
            // Tenant-scoped when ?tenant= was supplied; seed-tenant fallback otherwise.
            var accepted = tenant is null
                ? source.EnqueueOutside(logEvent)
                : source.EnqueueOutside(tenant, logEvent);
            if (accepted) enqueuedAny = true;
        }
        // A well-formed line that produced events but all were dropped (channel
        // completed during shutdown) is not "malformed"; treat a decoded line as
        // accepted. Only a null decode (malformed) is counted against the producer.
        return enqueuedAny || events.Count == 0;
    }

    private static bool TryHandleSsePublishLine(
        string line,
        EventStreamBuffer buffer,
        ILogLevelRegistry levelRegistry,
        JsonSerializerOptions json,
        TenantId seedTenant,
        PipelineId seedPipeline,
        ILogger logger)
    {
        var logEvent = LogEventJsonParser.TryParse(line, levelRegistry, logger);
        if (logEvent is null) return false;
        var envelope = LogEventToEnvelopeMapper.ToUnknown(logEvent, seedTenant, seedPipeline, json);
        buffer.Publish(envelope);
        return true;
    }
}

/// <summary>
/// Parses one NDJSON line into a <see cref="LogEvent"/>. The expected shape
/// matches what <c>JsonFormatter.Format(LogEvent)</c> emits: at minimum a
/// <c>level</c>, <c>message</c>, and <c>template</c>; optionally
/// <c>timeUtc</c>, <c>category</c>, <c>properties</c>, <c>eventId</c>.
/// Unrecognised keys are ignored; missing required keys cause the line to be
/// logged as malformed and skipped.
/// </summary>
/// <remarks>
/// Kept deliberately permissive. The producer is free to send a more verbose
/// envelope than the parser reads; the only contract is "level name resolves
/// in the registry and a message template is present."
/// </remarks>
internal static class LogEventJsonParser
{
    public static LogEvent? TryParse(string line, ILogLevelRegistry levelRegistry, ILogger logger)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                logger.LogDebug("Skipping non-object NDJSON line.");
                return null;
            }

            // JsonFormatter emits "level_key" (the canonical key) AND "level"
            // (the human display name). Prefer level_key when present; fall
            // back to level / severity so hand-rolled producers that send the
            // display name still resolve via either rank-name match.
            var levelKey = ReadString(root, "level_key")
                ?? ReadString(root, "level")
                ?? ReadString(root, "severity");
            if (string.IsNullOrWhiteSpace(levelKey))
            {
                logger.LogDebug("Skipping NDJSON line: missing 'level_key' / 'level' / 'severity'.");
                return null;
            }
            // Resolve the level tolerant of key FORM. The pipeline (and its http_json loopback
            // sink) emit SHORT canonical keys via PipelineBootstrapToBuilder.NameToKey — info /
            // warn / trace / fatal. But external producers and hand-rolled NDJSON commonly send
            // the LONG display form — information / warning / verbose. Both must resolve against
            // the one registry, which holds the short keys (it has to, to match what the sink
            // emits, or the loopback drops every event). So:
            //   1. literal key as sent (a producer already using short keys),
            //   2. NameToKey-normalized key (information -> info, warning -> warn) — the SAME
            //      bridge the pipeline registers through, so the long form resolves too,
            //   3. the separate "level" display field, as a last resort before malformed.
            // This keeps an admitted event from silently vanishing on the loopback regardless of
            // which key form arrived — defense behind the primary boot-race registry-seed fix.
            var level = levelRegistry.GetByKeyOrNull(levelKey)
                ?? levelRegistry.GetByKeyOrNull(PipelineBootstrapToBuilder.NameToKey(levelKey))
                ?? ResolveByDisplayNameFallback(root, levelKey, levelRegistry);
            if (level is null)
            {
                logger.LogDebug("Skipping NDJSON line: level '{Level}' is not registered.", levelKey);
                return null;
            }

            // JsonFormatter emits "message_template" (snake_case). Accept
            // camelCase + bare "template" for tolerance.
            var template = ReadString(root, "message_template")
                ?? ReadString(root, "messageTemplate")
                ?? ReadString(root, "template")
                ?? ReadString(root, "message")
                ?? "";
            var message = ReadString(root, "message") ?? template;
            var category = ReadString(root, "category") ?? "external";
            var timestamp = ReadTimestamp(root) ?? DateTimeOffset.UtcNow;
            var properties = ReadProperties(root);
            var context = ReadContext(root);
            var eventId = ReadString(root, "eventId");

            return new LogEvent(
                TimeUtc: timestamp,
                Level: level,
                Category: new LogCategory(category),
                MessageTemplate: template,
                Message: message,
                Properties: properties,
                Context: context,
                EventId: string.IsNullOrEmpty(eventId) ? null : new LogEventId(0, eventId),
                CausedBy: null,
                GenSource: null);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Skipping malformed NDJSON line.");
            return null;
        }
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Last-resort level resolution when the preferred key did not resolve. Reads the human
    /// display "level" field and retries the (case-insensitive) registry lookup against it.
    /// Skips the retry when the display name IS the key already tried, so there is no redundant
    /// lookup. Returns null when neither resolves — the caller then treats the line as malformed.
    /// </summary>
    private static MMP.Herald.Levels.LogLevel? ResolveByDisplayNameFallback(
        JsonElement root, string triedKey, ILogLevelRegistry levelRegistry)
    {
        var displayName = ReadString(root, "level");
        if (string.IsNullOrWhiteSpace(displayName)
            || string.Equals(displayName, triedKey, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return levelRegistry.GetByKeyOrNull(displayName);
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement obj)
    {
        // JsonFormatter emits "time" (ISO-8601). Accept "timeUtc"/"timestamp"
        // too so a hand-rolled producer using either name still round-trips.
        foreach (var name in new[] { "time", "timeUtc", "timestamp" })
        {
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(v.GetString(), out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    /// <summary>
    /// Reads the "properties" object. Tolerates two shapes:
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>JsonFormatter shape</b> — <c>{ "Name": { "value": ..., "capture_mode": ... } }</c>.
    ///     Used by <c>HttpJsonLogSink</c>'s loopback. Reads the nested
    ///     <c>value</c> field.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Flat shape</b> — <c>{ "Name": ... }</c>. Convenience for
    ///     hand-rolled external producers that don't mirror the formatter's
    ///     nesting.
    ///   </description></item>
    /// </list>
    /// </summary>
    private static IReadOnlyList<LogProperty> ReadProperties(JsonElement obj)
    {
        if (!obj.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return LogEvent.EmptyProperties;
        }
        var list = new List<LogProperty>();
        foreach (var prop in props.EnumerateObject())
        {
            list.Add(new LogProperty(prop.Name, ReadPropertyValue(prop.Value)));
        }
        return list;
    }

    /// <summary>
    /// Reads the JsonFormatter "context" object into a flat dictionary. The
    /// formatter emits context as { "machineName": "value", "processId": "123",
    /// ... } with scalar values, except exception entries which are nested
    /// objects. Enricher-contributed context keys (machineName, processId,
    /// threadId, correlationId, ...) ride here; the envelope mapper translates
    /// them to the snake_case enrichers{} wire object. Returns EmptyContext when
    /// absent so a producer that sends no context still parses.
    /// </summary>
    private static IReadOnlyDictionary<string, object?> ReadContext(JsonElement obj)
    {
        if (!obj.TryGetProperty("context", out var ctx) || ctx.ValueKind != JsonValueKind.Object)
        {
            return LogEvent.EmptyContext;
        }
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in ctx.EnumerateObject())
        {
            dict[pair.Name] = ReadJsonValue(pair.Value);
        }
        return dict.Count == 0 ? LogEvent.EmptyContext : dict;
    }

    /// <summary>
    /// Unwraps a property value. For the JsonFormatter nested shape, reads
    /// the inner <c>value</c> field; for the flat shape, reads the value
    /// directly.
    /// </summary>
    private static object? ReadPropertyValue(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("value", out var inner))
        {
            return ReadJsonValue(inner);
        }
        return ReadJsonValue(element);
    }

    private static object? ReadJsonValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.TryGetInt64(out var i) ? i : v.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        // Object / Array — preserve as raw JSON so consumers can re-inspect.
        _ => v.GetRawText(),
    };
}

/// <summary>
/// Maps a Herald.OSS <see cref="LogEvent"/> into the SSE wire shape the SPA
/// already reads: an <see cref="UnknownEventEnvelope"/> with
/// <c>RawKind = "log"</c> whose <see cref="UnknownEventEnvelope.Payload"/>
/// carries the per-event log fields. The same shape is what
/// <c>SyntheticLogFeed</c> used to push directly, so the SPA's
/// <c>levelsByName[log.level]</c> lookup keeps working without a wire change.
/// </summary>
internal static class LogEventToEnvelopeMapper
{
    public static UnknownEventEnvelope ToUnknown(
        LogEvent logEvent,
        TenantId tenantId,
        PipelineId pipelineId,
        JsonSerializerOptions json)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(json);

        var payload = JsonSerializer.SerializeToElement(new
        {
            severity = KeyToBootstrapName(logEvent.Level.Key),
            category = logEvent.Category.Value,
            template = logEvent.MessageTemplate,
            message = logEvent.Message,
            properties = PropertiesToDictionary(logEvent.Properties),
            // DISTINCT from properties: the enricher-contributed fields, keyed by
            // snake_case wire id (machine_name, process_id, ...). The SPA tints
            // template tokens inline from `properties` and renders these in the
            // per-row tail region. Empty object when no enricher wrote context.
            enrichers = EnricherFieldsToDictionary(logEvent.Context),
        }, json);

        return new UnknownEventEnvelope
        {
            EventId = logEvent.EventId?.Name ?? Guid.NewGuid().ToString("N"),
            Timestamp = logEvent.TimeUtc,
            TenantId = tenantId,
            PipelineId = pipelineId,
            RawKind = "log",
            Payload = payload,
        };
    }

    private static string KeyToBootstrapName(string key) => key switch
    {
        "fatal" => "Fatal",
        "error" => "Error",
        "warn" => "Warning",
        "info" => "Information",
        "debug" => "Debug",
        "trace" => "Verbose",
        _ => key,
    };

    private static IReadOnlyDictionary<string, object?> PropertiesToDictionary(
        IReadOnlyList<LogProperty> properties)
    {
        if (properties.Count == 0) return new Dictionary<string, object?>();
        var dict = new Dictionary<string, object?>(properties.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var p in properties)
        {
            dict[p.Name] = p.Value;
        }
        return dict;
    }

    /// <summary>
    /// Projects the enriched event Context into the snake_case enrichers{} wire
    /// object. Only keys present in <see cref="Demo.EnricherFieldMap"/> are
    /// emitted - those are the fields a Core ILogEnricher actually writes - so a
    /// stray non-enricher context key never leaks onto the enrichers surface.
    /// The wire key is the SAME id the chrome + panel + tint-match use, so one id
    /// threads the whole path. Empty object when nothing enricher-contributed is
    /// present (the common case until the operator activates an enricher whose
    /// ambient state exists).
    /// </summary>
    private static IReadOnlyDictionary<string, object?> EnricherFieldsToDictionary(
        IReadOnlyDictionary<string, object?> context)
    {
        if (context.Count == 0) return new Dictionary<string, object?>();
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in context)
        {
            if (Demo.EnricherFieldMap.ContextKeyToWireKey.TryGetValue(pair.Key, out var wireKey))
            {
                dict[wireKey] = pair.Value;
            }
        }
        return dict;
    }
}
