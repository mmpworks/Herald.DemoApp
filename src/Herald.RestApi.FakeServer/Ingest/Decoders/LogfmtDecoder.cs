using System.Collections.Generic;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes logfmt (flat space-separated key=value). TEXT format — reachable only
/// by an explicit <c>?format=logfmt</c> hint. Mirror of logcreator's
/// <c>logfmt.go</c>: reserved <c>ts</c>/<c>level</c>/<c>msg</c>/<c>service</c>,
/// every other pair a property.
/// </summary>
/// <remarks>
/// logfmt is untyped text, so property values stay strings — there is no wire
/// type to recover (<c>user_id=42</c> is the string "42"). That is honest to what
/// the format actually carries.
/// </remarks>
internal sealed class LogfmtDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Logfmt;

    private static readonly HashSet<string> Reserved = new(System.StringComparer.Ordinal)
    {
        "ts", "time", "level", "msg", "message", "service",
    };

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        var pairs = LogfmtScanner.Scan(line);
        if (pairs.Count == 0) return false;

        string? levelWord = null;
        string? msg = null;
        string? ts = null;
        var properties = new List<LogProperty>();
        foreach (var pair in pairs)
        {
            switch (pair.Key)
            {
                case "level": levelWord = pair.Value; break;
                case "msg" or "message": msg = pair.Value; break;
                case "ts" or "time": ts = pair.Value; break;
                default:
                    if (!Reserved.Contains(pair.Key))
                    {
                        properties.Add(new LogProperty(pair.Key, pair.Value));
                    }
                    break;
            }
        }

        if (context.ResolveLevel(LevelVocabulary.ResolveStatusWord(levelWord)) is not { } level) return false;

        var message = msg ?? "";
        var timestamp = DecodeSupport.ParseIsoOrNow(ts);
        var props = properties.Count == 0 ? LogEvent.EmptyProperties : properties;
        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, messageTemplate: message, message, props));
        return true;
    }
}
