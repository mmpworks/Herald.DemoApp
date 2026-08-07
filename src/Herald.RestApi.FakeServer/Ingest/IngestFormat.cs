using System;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// The closed set of wire formats the ingest boundary can decode. Each value
/// (except <see cref="HeraldNative"/>) pairs with exactly one
/// <see cref="ILogFormatDecoder"/> and one signature the sniffer recognises.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an enum, not a string.</b> The dispatcher routes on identity, not on
/// free-form text. A closed set keeps the routing table exhaustive (the
/// <c>switch</c> over it has no silent default) and lets the sniffer and the
/// content-type hint resolve to the SAME identity space. The encoder side
/// (logcreator's Go <c>format</c> registry) is the mirror of this set; the two
/// stay in lockstep through the conformance fixtures.
/// </para>
/// <para>
/// <b>The two text formats.</b> <see cref="Syslog"/> (RFC-5424) and
/// <see cref="Logfmt"/> are not JSON, so the signature sniffer cannot tell them
/// apart from each other or from arbitrary text. They are reachable only through
/// an explicit <c>Content-Type</c> / <c>?format=</c> hint. The eight JSON formats
/// sniff cleanly by signature field.
/// </para>
/// </remarks>
internal enum IngestFormat
{
    /// <summary>
    /// Herald's own NDJSON shape (the HttpJson loopback + the default external
    /// producer contract). Decoded by the existing <c>LogEventJsonParser</c>;
    /// this is the fallback when no other JSON signature matches.
    /// </summary>
    HeraldNative,

    /// <summary>Serilog CLEF — <c>@t</c>/<c>@mt</c>/<c>@l</c>, flat properties.</summary>
    Clef,

    /// <summary>Serilog verbose JSON — PascalCase <c>Level</c>/<c>MessageTemplate</c>/<c>Properties</c>.</summary>
    SerilogJson,

    /// <summary>Datadog logs intake — <c>status</c>/<c>ddsource</c>/<c>ddtags</c>.</summary>
    Datadog,

    /// <summary>Elastic Common Schema — dotted <c>log.level</c>/<c>ecs.version</c>.</summary>
    Ecs,

    /// <summary>OpenTelemetry OTLP/JSON logs — nested <c>resourceLogs</c>.</summary>
    Otlp,

    /// <summary>Graylog GELF — <c>short_message</c>/<c>host</c>/numeric <c>level</c>.</summary>
    Gelf,

    /// <summary>Grafana Loki push — <c>streams[].values[]</c>.</summary>
    Loki,

    /// <summary>Splunk HEC — <c>event</c>/<c>sourcetype</c>.</summary>
    Splunk,

    /// <summary>RFC-5424 syslog (TEXT — hint-only).</summary>
    Syslog,

    /// <summary>logfmt key=value pairs (TEXT — hint-only).</summary>
    Logfmt,
}

/// <summary>
/// Parses an operator-supplied format hint (the <c>?format=</c> query value or
/// a <c>Content-Type</c> token) into an <see cref="IngestFormat"/>. The hint is
/// the only way to reach the two TEXT formats, which the signature sniffer
/// cannot distinguish.
/// </summary>
internal static class IngestFormatHint
{
    /// <summary>
    /// Resolves <paramref name="hint"/> to a format, or null when the hint is
    /// absent or unrecognised. Recognises the CLI selector names verbatim
    /// (<c>clef</c>, <c>otlp</c>, <c>serilog-json</c>, ...) plus a few common
    /// content-type aliases so a producer using its native MIME type still
    /// routes.
    /// </summary>
    public static IngestFormat? Resolve(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return null;

        // Normalise: lowercase + trim a content-type's parameters
        // ("application/logfmt; charset=utf-8" -> "application/logfmt").
        var token = hint.Trim().ToLowerInvariant();
        var semicolon = token.IndexOf(';');
        if (semicolon >= 0) token = token[..semicolon].Trim();

        return token switch
        {
            "clef" => IngestFormat.Clef,
            "serilog-json" or "serilog" => IngestFormat.SerilogJson,
            "datadog" => IngestFormat.Datadog,
            "ecs" => IngestFormat.Ecs,
            "otlp" or "application/x-otlp+json" => IngestFormat.Otlp,
            "gelf" => IngestFormat.Gelf,
            "loki" => IngestFormat.Loki,
            "splunk" => IngestFormat.Splunk,
            "syslog" or "application/syslog" => IngestFormat.Syslog,
            "logfmt" or "application/logfmt" => IngestFormat.Logfmt,
            "herald" or "herald-native" or "ndjson" => IngestFormat.HeraldNative,
            _ => null,
        };
    }
}
