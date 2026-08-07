using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes the Datadog logs intake shape. Mirror of logcreator's
/// <c>datadog.go</c>: <c>status</c> level word, pre-rendered <c>message</c>,
/// reserved <c>service</c>/<c>ddsource</c>/<c>hostname</c>/<c>ddtags</c>, and a
/// nested <c>usr</c> object. Datadog carries a rendered message, not a template,
/// so the message doubles as the template.
/// </summary>
/// <remarks>
/// The structured payload Datadog actually puts on the wire is the <c>usr.id</c>
/// (the canonical user id). We surface it as a <c>usr.id</c> property so the
/// decode recovers exactly what the format encoded — the symmetric answer-key
/// contract.
/// </remarks>
internal sealed class DatadogDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Datadog;

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        var key = LevelVocabulary.ResolveStatusWord(DecodeSupport.ReadString(root, "status"));
        if (context.ResolveLevel(key) is not { } level) return false;

        var message = DecodeSupport.ReadString(root, "message") ?? "";
        var timestamp = DecodeSupport.ParseIsoOrNow(DecodeSupport.ReadString(root, "timestamp"));

        var properties = ReadUserProperties(root);
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, messageTemplate: message, message, properties));
        return true;
    }

    // usr is a nested reserved object ({"id":42}); hoist usr.id as a property.
    private static IReadOnlyList<LogProperty> ReadUserProperties(JsonElement root)
    {
        if (!root.TryGetProperty("usr", out var usr) || usr.ValueKind != JsonValueKind.Object
            || !usr.TryGetProperty("id", out var id))
        {
            return LogEvent.EmptyProperties;
        }
        return new[] { new LogProperty("usr.id", DecodeSupport.ReadScalar(id)) };
    }
}
