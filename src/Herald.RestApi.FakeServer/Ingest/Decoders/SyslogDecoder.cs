using System.Collections.Generic;
using System.Globalization;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes RFC-5424 syslog. TEXT format — reachable only by an explicit
/// <c>?format=syslog</c> hint. Mirror of logcreator's <c>syslog.go</c>:
/// <c>&lt;PRI&gt;VERSION TIMESTAMP HOSTNAME APP-NAME PROCID MSGID [SD] MSG</c>,
/// where <c>PRI = facility*8 + severity</c>. The structured-data params become
/// properties; the message is everything after the SD block.
/// </summary>
internal sealed class SyslogDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Syslog;

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;

        // PRI: "<134>1 ..." — extract the integer between '<' and '>'.
        if (line.Length < 3 || line[0] != '<') return false;
        var priEnd = line.IndexOf('>');
        if (priEnd < 2) return false;
        if (!int.TryParse(line[1..priEnd], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pri))
        {
            return false;
        }

        // severity = PRI mod 8. Map to a Herald key; a value out of 0-7 is
        // impossible from mod-8 but the resolver still guards it.
        var severity = pri % 8;
        if (context.ResolveLevel(LevelVocabulary.ResolveSyslogSeverity(severity)) is not { } level) return false;

        // After "<PRI>", the header is space-delimited:
        // VERSION TIMESTAMP HOSTNAME APP-NAME PROCID MSGID  (6 fields) then [SD] MSG.
        var afterPri = line[(priEnd + 1)..];
        var fields = SplitHeader(afterPri, headerFieldCount: 6);
        if (fields is null) return false;

        var timestamp = DecodeSupport.ParseIsoOrNow(fields.Value.Header[1]); // TIMESTAMP is field index 1
        var (properties, message) = ParseStructuredDataAndMessage(fields.Value.Remainder);

        events = DecodeSupport.Single(
            DecodeSupport.BuildEvent(timestamp, level, category: null, messageTemplate: message, message, properties));
        return true;
    }

    private readonly record struct HeaderSplit(string[] Header, string Remainder);

    // Splits the first headerFieldCount space-delimited fields off the front and
    // returns them plus the untouched remainder (which starts at the SD block).
    private static HeaderSplit? SplitHeader(string afterPri, int headerFieldCount)
    {
        var header = new string[headerFieldCount];
        var i = 0;
        // Skip a leading space (the encoder writes "<PRI>1 ..." so afterPri is "1 ...").
        var pos = 0;
        var n = afterPri.Length;
        while (i < headerFieldCount)
        {
            while (pos < n && afterPri[pos] == ' ') pos++;
            if (pos >= n) return null; // ran out of header fields
            var start = pos;
            while (pos < n && afterPri[pos] != ' ') pos++;
            header[i++] = afterPri[start..pos];
        }
        // Remainder begins after the single separating space.
        while (pos < n && afterPri[pos] == ' ') pos++;
        return new HeaderSplit(header, afterPri[pos..]);
    }

    // Remainder is "[SD] MSG" or "- MSG" (nil SD). Parse the SD params into
    // properties and return the message that follows.
    private static (IReadOnlyList<LogProperty> Properties, string Message) ParseStructuredDataAndMessage(string remainder)
    {
        if (remainder.Length == 0) return (LogEvent.EmptyProperties, "");

        // Nil structured data: "- MSG".
        if (remainder[0] == '-')
        {
            return (LogEvent.EmptyProperties, remainder.Length > 1 ? remainder[2..] : "");
        }

        if (remainder[0] != '[')
        {
            // No SD block — the whole remainder is the message.
            return (LogEvent.EmptyProperties, remainder);
        }

        var close = remainder.IndexOf(']');
        if (close < 0)
        {
            return (LogEvent.EmptyProperties, remainder); // malformed SD — treat as message
        }

        var sd = remainder[1..close];                       // e.g. meta env="prod" user="42"
        var message = close + 2 <= remainder.Length ? remainder[(close + 1)..].TrimStart() : "";
        return (ParseSdParams(sd), message);
    }

    // SD content is "SD-ID key="value" key="value" ...". The first token is the
    // SD-ID (skipped); each remaining key="value" becomes a property.
    private static IReadOnlyList<LogProperty> ParseSdParams(string sd)
    {
        var pairs = LogfmtScanner.Scan(sd); // logfmt scanner handles key="value" + bare SD-ID token
        var list = new List<LogProperty>();
        foreach (var pair in pairs)
        {
            // The SD-ID arrives as a bare key with an empty value; skip it.
            if (pair.Value.Length == 0) continue;
            list.Add(new LogProperty(pair.Key, pair.Value));
        }
        return list.Count == 0 ? LogEvent.EmptyProperties : list;
    }
}
