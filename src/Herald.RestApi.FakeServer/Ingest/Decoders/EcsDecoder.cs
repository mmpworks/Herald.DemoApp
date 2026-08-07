using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes the Elastic Common Schema (dotted-field form). Mirror of logcreator's
/// <c>ecs.go</c>: <c>@timestamp</c>, <c>log.level</c> word, pre-rendered
/// <c>message</c>, and dotted reserved fields. The structured payload ECS
/// carries is <c>source.ip</c> + <c>user.id</c> (a string in ECS), which we
/// surface as properties under their dotted names.
/// </summary>
internal sealed class EcsDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Ecs;

    // Reserved ECS envelope fields that are not user properties.
    private static readonly HashSet<string> Reserved = new(System.StringComparer.Ordinal)
    {
        "@timestamp", "log.level", "message", "ecs.version", "service.name", "event.dataset",
    };

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        var key = LevelVocabulary.ResolveStatusWord(DecodeSupport.ReadString(root, "log.level"));
        if (context.ResolveLevel(key) is not { } level) return false;

        var message = DecodeSupport.ReadString(root, "message") ?? "";
        var timestamp = DecodeSupport.ParseIsoOrNow(DecodeSupport.ReadString(root, "@timestamp"));

        var properties = ReadDottedProperties(root);
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, messageTemplate: message, message, properties));
        return true;
    }

    // Every non-reserved dotted field is a property under its dotted key
    // (source.ip, user.id) — what ECS actually put on the wire.
    private static IReadOnlyList<LogProperty> ReadDottedProperties(JsonElement root)
    {
        var list = new List<LogProperty>();
        foreach (var prop in root.EnumerateObject())
        {
            if (Reserved.Contains(prop.Name)) continue;
            list.Add(new LogProperty(prop.Name, DecodeSupport.ReadScalar(prop.Value)));
        }
        return list.Count == 0 ? LogEvent.EmptyProperties : list;
    }
}
