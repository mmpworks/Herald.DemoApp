using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Herald.RestApi.FakeServer.Ingest;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Ingest;

/// <summary>
/// The symmetric answer-key. Each fixture is the LITERAL byte string logcreator's
/// <c>internal/format/conformance_test.go</c> pins for <c>--seed 0 --count 1</c>
/// (the canonical event "User 42 logged in from 10.0.0.1"). Decoding each fixture
/// must recover the canonical event's fields. If a logcreator encoder drifts, its
/// Go conformance test breaks; if this decoder drifts, this breaks. The two ends
/// meet on the same bytes.
/// </summary>
/// <remarks>
/// The canonical event:
/// <list type="bullet">
///   <item><description>level = Information (Herald key <c>info</c>)</description></item>
///   <item><description>rendered message = "User 42 logged in from 10.0.0.1"</description></item>
///   <item><description>template (structured formats) = "User {UserId} logged in from {IP}"</description></item>
///   <item><description>timestamp = 2026-05-25T14:32:01Z (sub-second precision varies by format)</description></item>
///   <item><description>structured payload = UserId 42 + IP 10.0.0.1 (each format flattens its own way)</description></item>
/// </list>
/// </remarks>
public sealed class FormatConformanceTests
{
    private const string RenderedMessage = "User 42 logged in from 10.0.0.1";
    private const string Template = "User {UserId} logged in from {IP}";

    // Literal fixtures lifted verbatim from logcreator's conformance_test.go.
    private static readonly IReadOnlyDictionary<string, string> CanonicalSamples = new Dictionary<string, string>
    {
        ["clef"] =
            """{"@t":"2026-05-25T14:32:01.1234567Z","@mt":"User {UserId} logged in from {IP}","@l":"Information","UserId":42,"IP":"10.0.0.1"}""",
        ["serilog-json"] =
            """{"Timestamp":"2026-05-25T14:32:01.1234567Z","Level":"Information","MessageTemplate":"User {UserId} logged in from {IP}","RenderedMessage":"User 42 logged in from 10.0.0.1","Properties":{"UserId":42,"IP":"10.0.0.1"}}""",
        ["datadog"] =
            """{"timestamp":"2026-05-25T14:32:01.123Z","status":"info","message":"User 42 logged in from 10.0.0.1","service":"herald-demo","ddsource":"csharp","ddtags":"env:prod,version:1.0.0","hostname":"web-01","dd.trace_id":"4321","dd.span_id":"8765","usr":{"id":42}}""",
        ["ecs"] =
            """{"@timestamp":"2026-05-25T14:32:01.123Z","log.level":"info","message":"User 42 logged in from 10.0.0.1","ecs.version":"8.11.0","service.name":"herald-demo","source.ip":"10.0.0.1","user.id":"42","event.dataset":"app"}""",
        ["otlp"] =
            """{"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"herald-demo"}},{"key":"host.name","value":{"stringValue":"web-01"}}]},"scopeLogs":[{"scope":{"name":"Herald"},"logRecords":[{"timeUnixNano":"1779719521123000000","severityNumber":9,"severityText":"INFO","body":{"stringValue":"User 42 logged in from 10.0.0.1"},"attributes":[{"key":"user.id","value":{"intValue":42}},{"key":"source.ip","value":{"stringValue":"10.0.0.1"}}],"traceId":"5b8efff798038103d269b633813fc60c","spanId":"eee19b7ec3c1b174"}]}]}]}""",
        ["gelf"] =
            """{"version":"1.1","host":"web-01","short_message":"User 42 logged in from 10.0.0.1","timestamp":1779719521.123,"level":6,"_user_id":42,"_source_ip":"10.0.0.1"}""",
        ["syslog"] =
            """<134>1 2026-05-25T14:32:01.123Z web-01 herald-demo 1234 ID47 [meta env="prod" user="42"] User 42 logged in from 10.0.0.1""",
        ["logfmt"] =
            """ts=2026-05-25T14:32:01.123Z level=info msg="User 42 logged in from 10.0.0.1" service=herald-demo user_id=42 source_ip=10.0.0.1""",
        ["loki"] =
            """{"streams":[{"stream":{"service":"herald-demo","level":"info"},"values":[["1779719521123000000","User 42 logged in from 10.0.0.1 user_id=42 source_ip=10.0.0.1"]]}]}""",
        ["splunk"] =
            """{"time":1779719521.123,"host":"web-01","source":"herald","sourcetype":"_json","event":{"level":"info","message":"User 42 logged in from 10.0.0.1","user_id":42,"source_ip":"10.0.0.1"}}""",
    };

    // Per-format hint. The eight JSON formats sniff; the two TEXT formats need it.
    private static string? HintFor(string format) => format switch
    {
        "syslog" => "syslog",
        "logfmt" => "logfmt",
        _ => null, // JSON formats are sniffed
    };

    // ---- Level ----------------------------------------------------------

    [Theory]
    [InlineData("clef")]
    [InlineData("serilog-json")]
    [InlineData("datadog")]
    [InlineData("ecs")]
    [InlineData("otlp")]
    [InlineData("gelf")]
    [InlineData("syslog")]
    [InlineData("logfmt")]
    [InlineData("loki")]
    [InlineData("splunk")]
    public void Decodes_canonical_sample_to_info_level(string format)
    {
        var ev = DecodeSingle(format);
        // Every canonical sample is Information; the registry key is "info".
        ev.Level.Key.Should().Be("info");
    }

    // ---- Message --------------------------------------------------------

    [Theory]
    [InlineData("clef")]
    [InlineData("serilog-json")]
    [InlineData("datadog")]
    [InlineData("ecs")]
    [InlineData("otlp")]
    [InlineData("gelf")]
    [InlineData("syslog")]
    [InlineData("logfmt")]
    [InlineData("loki")]
    [InlineData("splunk")]
    public void Decodes_canonical_sample_to_rendered_message(string format)
    {
        var ev = DecodeSingle(format);
        ev.Message.Should().Be(RenderedMessage);
    }

    // ---- Template (structured formats only) -----------------------------

    [Theory]
    [InlineData("clef")]
    [InlineData("serilog-json")]
    public void Structured_formats_recover_the_message_template(string format)
    {
        var ev = DecodeSingle(format);
        ev.MessageTemplate.Should().Be(Template);
    }

    // ---- Timestamp ------------------------------------------------------

    [Theory]
    [InlineData("clef")]
    [InlineData("serilog-json")]
    [InlineData("datadog")]
    [InlineData("ecs")]
    [InlineData("otlp")]
    [InlineData("gelf")]
    [InlineData("syslog")]
    [InlineData("logfmt")]
    [InlineData("loki")]
    [InlineData("splunk")]
    public void Decodes_canonical_sample_to_the_canonical_instant(string format)
    {
        var ev = DecodeSingle(format);
        // The canonical instant is 2026-05-25T14:32:01.123Z. Formats carry
        // millisecond or 100ns precision; assert to the second so a format's
        // printed-precision choice is not a false failure.
        ev.TimeUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss")
            .Should().Be("2026-05-25T14:32:01");
    }

    // ---- Properties -----------------------------------------------------
    // Each format flattens the UserId/IP payload its own way. We assert the
    // VALUES survive (42 and 10.0.0.1) under whatever key the format used, so
    // the decode recovers exactly what the encoder put on the wire.

    [Theory]
    [InlineData("clef", "UserId", "IP")]
    [InlineData("serilog-json", "UserId", "IP")]
    [InlineData("ecs", "user.id", "source.ip")]
    [InlineData("otlp", "user.id", "source.ip")]
    [InlineData("gelf", "user_id", "source_ip")]
    [InlineData("logfmt", "user_id", "source_ip")]
    [InlineData("loki", "user_id", "source_ip")]
    [InlineData("splunk", "user_id", "source_ip")]
    public void Decodes_user_and_ip_properties(string format, string userKey, string ipKey)
    {
        var ev = DecodeSingle(format);

        var user = ev.Properties.Single(p => p.Name == userKey);
        // Value may be a long (typed formats) or a string (text formats); compare
        // the string form so both shapes pass the same answer-key assertion.
        user.Value!.ToString().Should().Be("42");

        var ip = ev.Properties.Single(p => p.Name == ipKey);
        ip.Value!.ToString().Should().Be("10.0.0.1");
    }

    [Fact]
    public void Datadog_recovers_the_user_id_from_the_usr_object()
    {
        var ev = DecodeSingle("datadog");
        var user = ev.Properties.Single(p => p.Name == "usr.id");
        user.Value!.ToString().Should().Be("42");
    }

    [Fact]
    public void Syslog_recovers_structured_data_params()
    {
        var ev = DecodeSingle("syslog");
        // The [meta env="prod" user="42"] SD block yields env + user properties.
        ev.Properties.Single(p => p.Name == "env").Value!.ToString().Should().Be("prod");
        ev.Properties.Single(p => p.Name == "user").Value!.ToString().Should().Be("42");
    }

    // ---- Every format has a fixture (mirror of the Go guard) ------------

    [Fact]
    public void Every_decodable_format_has_a_canonical_sample()
    {
        // The ten producer formats this ingest decodes. HeraldNative is the
        // loopback/default path, not a logcreator format, so it is not listed.
        string[] decodable =
        {
            "clef", "serilog-json", "datadog", "ecs", "otlp",
            "gelf", "syslog", "logfmt", "loki", "splunk",
        };
        foreach (var format in decodable)
        {
            CanonicalSamples.Should().ContainKey(format,
                "every decodable format needs a conformance fixture");
        }
    }

    // ---- Harness --------------------------------------------------------

    private static LogEvent DecodeSingle(string format)
    {
        var dispatcher = NewDispatcher();
        var events = dispatcher.Decode(CanonicalSamples[format], HintFor(format));
        events.Should().NotBeNull($"format {format} should decode the canonical sample");
        var decoded = events!;
        decoded.Should().HaveCount(1, $"the canonical {format} sample is one event");
        return decoded[0];
    }

    private static IngestDispatcher NewDispatcher(string currentMinKey = "info") =>
        new(BuildRegistry(), new FixedMinimumLevelProvider(currentMinKey),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    // Test registry mirroring the seed: the six canonical keys, least-severe-first
    // (so rank matches Herald's ascending-severity convention).
    private static ILogLevelRegistry BuildRegistry()
    {
        var registry = new LogLevelRegistry();
        registry.Register(new LogLevel("trace", "Trace"));
        registry.Register(new LogLevel("debug", "Debug"));
        registry.Register(new LogLevel("info", "Information"));
        registry.Register(new LogLevel("warn", "Warning"));
        registry.Register(new LogLevel("error", "Error"));
        registry.Register(new LogLevel("fatal", "Fatal"));
        return registry;
    }

    // A fixed current-min stand-in so the OTLP-severity rule is testable without
    // standing up the store.
    private sealed class FixedMinimumLevelProvider : ICurrentMinimumLevelProvider
    {
        public FixedMinimumLevelProvider(string key) => CurrentMinimumLevelKey = key;
        public string CurrentMinimumLevelKey { get; }
    }
}
