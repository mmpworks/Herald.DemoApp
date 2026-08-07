using System.Text.Json;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Picks the right JSON format for a line by its signature field. The eight JSON
/// formats each carry a field (or field pair) no other format uses, so a single
/// pass over the top-level keys disambiguates them. The two TEXT formats
/// (syslog, logfmt) cannot be sniffed — they need an explicit hint — and so are
/// never returned here.
/// </summary>
/// <remarks>
/// <para>
/// <b>Order matters.</b> The most specific signatures are tested first so a
/// format that happens to also carry a weaker marker is not misclassified. CLEF's
/// <c>@t</c>, OTLP's <c>resourceLogs</c>, and Loki's <c>streams</c> are unique
/// nested/prefixed markers tested before the flatter Datadog/ECS markers.
/// </para>
/// <para>
/// <b>Herald-native is the floor.</b> A JSON object that matches no foreign
/// signature falls through to <see cref="IngestFormat.HeraldNative"/> — that
/// keeps the existing loopback + default producer contract working unchanged.
/// </para>
/// </remarks>
internal static class FormatSniffer
{
    /// <summary>
    /// Sniffs the format of one JSON object. Returns <see cref="IngestFormat.HeraldNative"/>
    /// for an object with no foreign signature; returns null when the line is not
    /// a JSON object at all (the dispatcher then tries a hint or rejects).
    /// </summary>
    public static IngestFormat? Sniff(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        // Unique nested/prefixed markers first — these never collide.
        if (Has(root, "@t") || Has(root, "@mt")) return IngestFormat.Clef;
        if (Has(root, "resourceLogs")) return IngestFormat.Otlp;
        if (Has(root, "streams")) return IngestFormat.Loki;

        // Serilog-JSON: PascalCase pair no other format uses.
        if (Has(root, "MessageTemplate") || (Has(root, "Level") && Has(root, "Properties")))
        {
            return IngestFormat.SerilogJson;
        }

        // GELF: short_message + host is its unambiguous pair.
        if (Has(root, "short_message")) return IngestFormat.Gelf;

        // Splunk HEC: a nested event object plus the sourcetype marker.
        if (Has(root, "sourcetype") && Has(root, "event")) return IngestFormat.Splunk;

        // Datadog: any of its reserved dd* markers (ddsource/ddtags) or the
        // status+service shape its intake requires.
        if (Has(root, "ddsource") || Has(root, "ddtags") || Has(root, "dd.trace_id"))
        {
            return IngestFormat.Datadog;
        }

        // ECS: dotted reserved fields.
        if (Has(root, "log.level") || Has(root, "ecs.version") || Has(root, "@timestamp"))
        {
            return IngestFormat.Ecs;
        }

        // No foreign signature — the Herald-native NDJSON path owns it.
        return IngestFormat.HeraldNative;
    }

    private static bool Has(JsonElement obj, string name) => obj.TryGetProperty(name, out _);
}
