using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Shared building blocks every decoder leans on: reading typed JSON values,
/// parsing the several timestamp encodings the formats use, and assembling the
/// final <see cref="LogEvent"/>. Centralising these keeps each decoder small and
/// keeps the LogEvent-construction contract (category default, empty context) in
/// one place rather than copied ten times.
/// </summary>
internal static class DecodeSupport
{
    // Every decoded external event lands in this category when the format
    // carries no explicit topic. Category is pass-through metadata (not gated),
    // so a single honest default is correct; "external" matches the native
    // ingest path's default so the feed labels all producer traffic alike.
    public const string DefaultCategory = "external";

    /// <summary>
    /// Builds a one-element result list. Most decoders are one-event-per-line;
    /// this keeps that common case a single readable call.
    /// </summary>
    public static IReadOnlyList<LogEvent> Single(LogEvent ev) => new[] { ev };

    /// <summary>The empty result for a well-formed-but-empty envelope.</summary>
    public static IReadOnlyList<LogEvent> None { get; } = Array.Empty<LogEvent>();

    /// <summary>
    /// Assembles a <see cref="LogEvent"/> from the decoded pieces. One
    /// construction point so a decoder supplies only what its format carries and
    /// the LogEvent shape (empty context, category default, optional event id)
    /// stays consistent across all ten formats.
    /// </summary>
    public static LogEvent BuildEvent(
        DateTimeOffset timestamp,
        LogLevel level,
        string? category,
        string messageTemplate,
        string message,
        IReadOnlyList<LogProperty> properties,
        string? eventId = null)
    {
        return new LogEvent(
            TimeUtc: timestamp,
            Level: level,
            Category: new LogCategory(string.IsNullOrWhiteSpace(category) ? DefaultCategory : category),
            MessageTemplate: messageTemplate,
            Message: message,
            Properties: properties,
            Context: LogEvent.EmptyContext,
            EventId: string.IsNullOrEmpty(eventId) ? null : new LogEventId(0, eventId),
            CausedBy: null,
            GenSource: null);
    }

    // --- JSON readers -----------------------------------------------------

    /// <summary>Reads a string property; null when absent or not a string.</summary>
    public static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>Reads an int property; null when absent or not an integer number.</summary>
    public static int? ReadInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    /// <summary>
    /// Converts a JSON scalar to the CLR scalar set Herald properties carry
    /// (string / long / double / bool / null). Objects and arrays are preserved
    /// as their raw JSON text so a consumer can re-inspect them.
    /// </summary>
    public static object? ReadScalar(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.TryGetInt64(out var i) ? i : v.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => v.GetRawText(),
    };

    // --- Timestamp parsing ------------------------------------------------

    /// <summary>
    /// Parses an ISO-8601 string timestamp (CLEF <c>@t</c>, Serilog
    /// <c>Timestamp</c>, Datadog/ECS <c>@timestamp</c>). Falls back to
    /// <see cref="DateTimeOffset.UtcNow"/> when absent or unparseable — a missing
    /// timestamp is not a reason to reject an otherwise-valid event.
    /// </summary>
    public static DateTimeOffset ParseIsoOrNow(string? iso)
    {
        if (!string.IsNullOrWhiteSpace(iso)
            && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Parses a Unix-nanoseconds timestamp carried as a JSON string (OTLP
    /// <c>timeUnixNano</c>, Loki entry index 0). Returns now on a miss.
    /// </summary>
    public static DateTimeOffset ParseUnixNanosOrNow(string? nanos)
    {
        if (!string.IsNullOrWhiteSpace(nanos)
            && long.TryParse(nanos, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ns))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ns / 1_000_000L);
        }
        return DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Parses a Unix-seconds-with-fraction timestamp carried as a JSON number
    /// (GELF/Splunk <c>timestamp</c>/<c>time</c>: <c>1779719521.123</c>). Returns
    /// now on a miss.
    /// </summary>
    public static DateTimeOffset ParseUnixSecondsOrNow(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var secs))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000.0));
        }
        return DateTimeOffset.UtcNow;
    }
}
