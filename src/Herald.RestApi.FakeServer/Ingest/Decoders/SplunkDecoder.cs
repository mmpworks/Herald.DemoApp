using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes a Splunk HEC envelope. Mirror of logcreator's <c>splunk.go</c>:
/// top-level <c>time</c> (Unix seconds), <c>host</c>/<c>source</c>/<c>sourcetype</c>,
/// and a nested <c>event</c> object carrying <c>level</c>, <c>message</c>, and the
/// flat structured properties.
/// </summary>
internal sealed class SplunkDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Splunk;

    private static readonly HashSet<string> EventReserved = new(System.StringComparer.Ordinal)
    {
        "level", "message",
    };

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var key = LevelVocabulary.ResolveStatusWord(DecodeSupport.ReadString(ev, "level"));
        if (context.ResolveLevel(key) is not { } level) return false;

        var message = DecodeSupport.ReadString(ev, "message") ?? "";
        var timestamp = DecodeSupport.ParseUnixSecondsOrNow(root, "time");

        var properties = ReadEventProperties(ev);
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, messageTemplate: message, message, properties));
        return true;
    }

    // Every non-reserved field inside the nested event object is a property.
    private static IReadOnlyList<LogProperty> ReadEventProperties(JsonElement ev)
    {
        var list = new List<LogProperty>();
        foreach (var prop in ev.EnumerateObject())
        {
            if (EventReserved.Contains(prop.Name)) continue;
            list.Add(new LogProperty(prop.Name, DecodeSupport.ReadScalar(prop.Value)));
        }
        return list.Count == 0 ? LogEvent.EmptyProperties : list;
    }
}
