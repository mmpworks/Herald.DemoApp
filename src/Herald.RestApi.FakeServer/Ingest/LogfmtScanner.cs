using System.Collections.Generic;
using System.Text;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Splits a logfmt line into ordered key=value pairs. The inverse of
/// logcreator's <c>logfmt.go</c> encoder: bare values are unquoted, values
/// containing spaces/quotes/= are double-quoted with <c>\"</c> escapes. Shared by
/// the logfmt decoder (whole line) and the Loki decoder (the logfmt tail appended
/// to the log line).
/// </summary>
/// <remarks>
/// A small hand-rolled scanner rather than a regex because logfmt's quoting rules
/// are positional (a quote only opens a value right after <c>=</c>) and a scanner
/// keeps that explicit and the cognitive complexity low: one character loop, three
/// states (before-key, in-key, in-value).
/// </remarks>
internal static class LogfmtScanner
{
    public readonly record struct Pair(string Key, string Value);

    /// <summary>Scans <paramref name="line"/> into ordered key=value pairs.</summary>
    public static IReadOnlyList<Pair> Scan(string line)
    {
        var pairs = new List<Pair>();
        var i = 0;
        var n = line.Length;
        while (i < n)
        {
            // Skip the inter-pair whitespace.
            while (i < n && line[i] == ' ') i++;
            if (i >= n) break;

            var key = ScanKey(line, ref i);
            if (key.Length == 0) { i++; continue; } // stray '=' or junk — step past it

            var value = (i < n && line[i] == '=') ? ScanValue(line, ref i) : "";
            pairs.Add(new Pair(key, value));
        }
        return pairs;
    }

    // A key runs up to '=' or a space. Leaves i at the '=' (or the space/end).
    private static string ScanKey(string line, ref int i)
    {
        var start = i;
        while (i < line.Length && line[i] != '=' && line[i] != ' ') i++;
        return line[start..i];
    }

    // Consumes the leading '=' then reads either a quoted or bare value. Leaves i
    // just past the value.
    private static string ScanValue(string line, ref int i)
    {
        i++; // consume '='
        if (i < line.Length && line[i] == '"')
        {
            return ScanQuoted(line, ref i);
        }
        var start = i;
        while (i < line.Length && line[i] != ' ') i++;
        return line[start..i];
    }

    // Reads a "..."-delimited value, unescaping \" and \\. Leaves i just past the
    // closing quote (or end of line if unterminated).
    private static string ScanQuoted(string line, ref int i)
    {
        i++; // consume opening quote
        var sb = new StringBuilder();
        while (i < line.Length)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length)
            {
                sb.Append(line[i + 1]);
                i += 2;
                continue;
            }
            if (c == '"') { i++; break; }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }
}
