using System;
using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Templating;

namespace Herald.RestApi.FakeServer.Ingest.Decoders;

/// <summary>
/// Decodes a Grafana Loki push payload. Mirror of logcreator's <c>loki.go</c>:
/// <c>streams[]</c> each with a <c>stream</c> label object and a <c>values[]</c>
/// array of <c>[unixNanos, line]</c> pairs. One push decodes to MANY events.
/// The low-cardinality <c>level</c> + <c>service</c> ride the labels; the
/// high-cardinality fields are appended logfmt-style to the log LINE.
/// </summary>
internal sealed class LokiDecoder : ILogFormatDecoder
{
    public IngestFormat Format => IngestFormat.Loki;

    public bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events)
    {
        events = DecodeSupport.None;
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var decoded = new List<LogEvent>();
        foreach (var stream in streams.EnumerateArray())
        {
            DecodeStream(stream, context, decoded);
        }

        events = decoded.Count == 0 ? DecodeSupport.None : decoded;
        return true;
    }

    // One stream: resolve the level from its labels, then decode each values[]
    // entry into an event. A stream whose level label is missing/garbage
    // contributes nothing (its entries are skipped, not the whole push).
    private static void DecodeStream(JsonElement stream, DecodeContext context, List<LogEvent> into)
    {
        var levelWord = stream.TryGetProperty("stream", out var labels) && labels.ValueKind == JsonValueKind.Object
            ? DecodeSupport.ReadString(labels, "level")
            : null;
        if (context.ResolveLevel(LevelVocabulary.ResolveStatusWord(levelWord)) is not { } level) return;

        if (!stream.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array) return;

        foreach (var entry in values.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2) continue;
            var timestamp = DecodeSupport.ParseUnixNanosOrNow(entry[0].GetString());
            var rawLine = entry[1].GetString() ?? "";
            var (message, properties) = SplitLineAndProperties(rawLine);
            into.Add(DecodeSupport.BuildEvent(
                timestamp, level, category: null, messageTemplate: message, message, properties));
        }
    }

    // The Loki line is the rendered message with logfmt pairs appended. Find the
    // boundary at the first whitespace-delimited token that parses as a logfmt
    // key=value pair; everything before it is the message, the rest are
    // properties. A line with no trailing pairs is all message.
    private static (string Message, IReadOnlyList<LogProperty> Properties) SplitLineAndProperties(string rawLine)
    {
        var boundary = FindLogfmtTailStart(rawLine);
        if (boundary < 0)
        {
            return (rawLine, LogEvent.EmptyProperties);
        }

        var message = rawLine[..boundary].TrimEnd();
        var tail = rawLine[boundary..];
        var pairs = LogfmtScanner.Scan(tail);
        if (pairs.Count == 0)
        {
            return (rawLine, LogEvent.EmptyProperties);
        }

        var properties = new List<LogProperty>(pairs.Count);
        foreach (var pair in pairs)
        {
            properties.Add(new LogProperty(pair.Key, pair.Value));
        }
        return (message, properties);
    }

    // Returns the index where the trailing logfmt run begins, or -1 when the line
    // carries no trailing key=value tokens. A token qualifies as the tail start
    // only if it AND every token after it is a bare key=value (no spaces in the
    // value) — that is exactly the shape loki.go appends.
    private static int FindLogfmtTailStart(string rawLine)
    {
        var tokens = rawLine.Split(' ');
        // Walk from the end: collect the maximal trailing run of key=value tokens.
        var firstTailToken = tokens.Length;
        for (var t = tokens.Length - 1; t >= 0; t--)
        {
            if (!IsBareKeyValue(tokens[t])) break;
            firstTailToken = t;
        }
        if (firstTailToken >= tokens.Length) return -1;

        // Translate the token index back to a character offset.
        var offset = 0;
        for (var t = 0; t < firstTailToken; t++)
        {
            offset += tokens[t].Length + 1; // token + the space separator
        }
        return offset;
    }

    // A bare key=value token: has exactly one '=', a non-empty key with no
    // spaces, and a value with no spaces. Matches loki.go's appended shape.
    private static bool IsBareKeyValue(string token)
    {
        var eq = token.IndexOf('=');
        if (eq <= 0 || eq == token.Length - 1) return false;
        return token.IndexOf('=', eq + 1) < 0; // only one '='
    }
}
