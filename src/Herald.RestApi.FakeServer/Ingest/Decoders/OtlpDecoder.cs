using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes OpenTelemetry OTLP/JSON logs. Mirror of logcreator's <c>otlp.go</c>:
/// one envelope holds <c>resourceLogs[].scopeLogs[].logRecords[]</c>, so one line
/// decodes to MANY events. Each record carries <c>severityNumber</c>,
/// <c>body.stringValue</c>, typed <c>attributes</c>, and <c>timeUnixNano</c>.
/// </summary>
/// <remarks>
/// <b>severityNumber 0 (UNSPECIFIED) → current minimum level.</b> Per the
/// level-gating contract: an OTLP record that leaves severity unspecified is not
/// a "no level" event — the adapter resolves it to the pipeline's CURRENT minimum
/// at decode time, so it is admitted at the floor and visible. A
/// present-but-out-of-band number also resolves to the current min rather than
/// rejecting, because the record is otherwise well-formed.
/// </remarks>
internal sealed class OtlpDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Otlp;

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("resourceLogs", out var resourceLogs)
            || resourceLogs.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var decoded = new List<LogEvent>();
        // Walk resourceLogs[] -> scopeLogs[] -> logRecords[]. Each level is an
        // array; a missing/empty inner array just contributes nothing.
        foreach (var resourceLog in resourceLogs.EnumerateArray())
        {
            foreach (var scopeLog in EnumerateArray(resourceLog, "scopeLogs"))
            {
                foreach (var record in EnumerateArray(scopeLog, "logRecords"))
                {
                    if (TryDecodeRecord(record, context, out var ev))
                    {
                        decoded.Add(ev);
                    }
                }
            }
        }

        // A well-formed envelope with zero records is still a successful decode.
        events = decoded.Count == 0 ? DecodeSupport.None : decoded;
        return true;
    }

    // Decodes one logRecord. Returns false (skip just this record) when the
    // body is missing or the severity cannot resolve even to the current min.
    private static bool TryDecodeRecord(JsonElement record, DecodeContext context, out LogEvent ev)
    {
        ev = default!;

        var level = ResolveSeverity(record, context);
        if (level is null) return false;

        var message = ReadBodyString(record);
        var timestamp = DecodeSupport.ParseUnixNanosOrNow(DecodeSupport.ReadString(record, "timeUnixNano"));
        var properties = ReadAttributes(record);

        ev = DecodeSupport.BuildEvent(
            timestamp, level, category: null, messageTemplate: message, message, properties);
        return true;
    }

    // severityNumber: 0/unspecified or out-of-band -> current min; otherwise the
    // mapped Herald level. Falls back to current min if the registry can't
    // resolve the mapped key either.
    private static LogLevel? ResolveSeverity(JsonElement record, DecodeContext context)
    {
        var number = DecodeSupport.ReadInt(record, "severityNumber") ?? 0;
        var key = LevelVocabulary.ResolveOtlpSeverityNumber(number);
        return key is null ? context.ResolveCurrentMinimum() : context.ResolveLevel(key);
    }

    // body is {"stringValue": "..."}; OTLP also allows other value kinds but the
    // logs spec renders text bodies as stringValue, which is what we surface.
    private static string ReadBodyString(JsonElement record)
    {
        if (record.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            return DecodeSupport.ReadString(body, "stringValue") ?? "";
        }
        return "";
    }

    // attributes is [{"key":k,"value":{<typed>}}, ...]; flatten each to a
    // property keyed by k with the unwrapped typed scalar.
    private static IReadOnlyList<LogProperty> ReadAttributes(JsonElement record)
    {
        if (!record.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Array)
        {
            return LogEvent.EmptyProperties;
        }
        var list = new List<LogProperty>();
        foreach (var attr in attrs.EnumerateArray())
        {
            var key = DecodeSupport.ReadString(attr, "key");
            if (string.IsNullOrEmpty(key)) continue;
            if (attr.TryGetProperty("value", out var value))
            {
                list.Add(new LogProperty(key, UnwrapTypedValue(value)));
            }
        }
        return list.Count == 0 ? LogEvent.EmptyProperties : list;
    }

    // OTLP wraps a value as {"stringValue":...} | {"intValue":...} |
    // {"boolValue":...} | {"doubleValue":...}. Read the first present wrapper.
    private static object? UnwrapTypedValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return DecodeSupport.ReadScalar(value);
        foreach (var name in TypedValueKeys)
        {
            if (value.TryGetProperty(name, out var inner))
            {
                return DecodeSupport.ReadScalar(inner);
            }
        }
        return value.GetRawText();
    }

    private static readonly string[] TypedValueKeys =
        { "stringValue", "intValue", "doubleValue", "boolValue" };

    private static IEnumerable<JsonElement> EnumerateArray(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray()) yield return e;
        }
    }
}
