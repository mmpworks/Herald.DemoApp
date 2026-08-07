using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes Serilog CLEF (CompactJsonFormatter). Mirror of logcreator's
/// <c>clef.go</c>: <c>@t</c> timestamp, <c>@mt</c> message template, <c>@l</c>
/// level name, and every other top-level field is a flat property.
/// </summary>
/// <remarks>
/// <b>Absent <c>@l</c> → Information.</b> The CLEF spec idiomatically omits
/// <c>@l</c> for the Information level. Per the level-gating contract that is the
/// CLEF format default, not a "no level" event — so a missing <c>@l</c> resolves
/// to <c>info</c>, not a reject. A PRESENT-but-unknown <c>@l</c> is malformed and
/// rejected.
/// </remarks>
internal sealed class ClefDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Clef;

    // CLEF reserved keys — everything else on the object is a property.
    private static readonly HashSet<string> Reserved = new(System.StringComparer.Ordinal)
    {
        "@t", "@mt", "@m", "@l", "@x", "@i", "@r",
    };

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        // @l absent → Information (CLEF default). Present-but-unknown → reject.
        var levelName = DecodeSupport.ReadString(root, "@l");
        var key = levelName is null ? LevelVocabulary.Info : LevelVocabulary.ResolveSerilog(levelName);
        if (context.ResolveLevel(key) is not { } level) return false;

        // @mt is the template; @m is the rendered message when present. CLEF
        // idiomatically omits @m and carries only the template + flat
        // properties, so when @m is absent we render the template by
        // substituting the properties — that recovers the human-readable
        // message the feed shows, which is what the canonical event carries.
        var template = DecodeSupport.ReadString(root, "@mt") ?? DecodeSupport.ReadString(root, "@m") ?? "";
        var timestamp = DecodeSupport.ParseIsoOrNow(DecodeSupport.ReadString(root, "@t"));

        var properties = ReadFlatProperties(root);
        var message = DecodeSupport.ReadString(root, "@m") ?? TemplateRenderer.Render(template, properties);
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, template, message, properties));
        return true;
    }

    // Every non-reserved top-level field is a flat property (CLEF carries
    // properties inline, not nested).
    private static IReadOnlyList<LogProperty> ReadFlatProperties(JsonElement root)
    {
        var list = new List<LogProperty>();
        foreach (var prop in root.EnumerateObject())
        {
            if (Reserved.Contains(prop.Name)) continue;
            list.Add(new LogProperty(prop.Name, DecodeSupport.ReadScalar(prop.Value)));
        }
        return list.Count == 0 ? MMP.Herald.Events.LogEvent.EmptyProperties : list;
    }
}
