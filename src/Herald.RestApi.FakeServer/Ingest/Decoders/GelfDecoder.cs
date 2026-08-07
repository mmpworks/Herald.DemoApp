using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes the Graylog Extended Log Format. Mirror of logcreator's <c>gelf.go</c>:
/// <c>version</c> "1.1", <c>host</c>, <c>short_message</c>, numeric syslog-severity
/// <c>level</c>, <c>timestamp</c> as Unix seconds, and underscore-prefixed custom
/// fields. The custom fields (<c>_user_id</c>, <c>_source_ip</c>) become
/// properties with the leading underscore stripped.
/// </summary>
internal sealed class GelfDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Gelf;

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        // GELF level is a syslog-numeric severity; a missing/garbage one is malformed.
        var severity = DecodeSupport.ReadInt(root, "level");
        var key = severity is null ? null : LevelVocabulary.ResolveSyslogSeverity(severity.Value);
        if (context.ResolveLevel(key) is not { } level) return false;

        var message = DecodeSupport.ReadString(root, "short_message") ?? "";
        var timestamp = DecodeSupport.ParseUnixSecondsOrNow(root, "timestamp");

        var properties = ReadCustomFields(root);
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, messageTemplate: message, message, properties));
        return true;
    }

    // Underscore-prefixed fields are the custom payload; strip the prefix so the
    // property name is the field name GELF flattened (_user_id -> user_id).
    private static IReadOnlyList<LogProperty> ReadCustomFields(JsonElement root)
    {
        var list = new List<LogProperty>();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Length < 2 || prop.Name[0] != '_') continue;
            list.Add(new LogProperty(prop.Name[1..], DecodeSupport.ReadScalar(prop.Value)));
        }
        return list.Count == 0 ? LogEvent.EmptyProperties : list;
    }
}
