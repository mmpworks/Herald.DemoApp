using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes Serilog's verbose JsonFormatter. Mirror of logcreator's
/// <c>serilog_json.go</c>: PascalCase <c>Timestamp</c>/<c>Level</c>/
/// <c>MessageTemplate</c>/<c>RenderedMessage</c> and a nested <c>Properties</c>
/// object.
/// </summary>
internal sealed class SerilogJsonDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.SerilogJson;

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        // Serilog-JSON always carries Level; a missing/unknown one is malformed.
        var key = LevelVocabulary.ResolveSerilog(DecodeSupport.ReadString(root, "Level"));
        if (context.ResolveLevel(key) is not { } level) return false;

        var template = DecodeSupport.ReadString(root, "MessageTemplate") ?? "";
        var message = DecodeSupport.ReadString(root, "RenderedMessage") ?? template;
        var timestamp = DecodeSupport.ParseIsoOrNow(DecodeSupport.ReadString(root, "Timestamp"));

        var properties = ReadNestedProperties(root);
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, template, message, properties));
        return true;
    }

    private static IReadOnlyList<LogProperty> ReadNestedProperties(JsonElement root)
    {
        if (!root.TryGetProperty("Properties", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return LogEvent.EmptyProperties;
        }
        var list = new List<LogProperty>();
        foreach (var prop in props.EnumerateObject())
        {
            list.Add(new LogProperty(prop.Name, DecodeSupport.ReadScalar(prop.Value)));
        }
        return list.Count == 0 ? LogEvent.EmptyProperties : list;
    }
}
