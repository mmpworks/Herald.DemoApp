using FluentAssertions;
using Herald.RestApi.FakeServer.Ingest;
using Microsoft.Extensions.Logging.Abstractions;
using MMP.Herald.Levels;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Ingest;

/// <summary>
/// Pins the per-format level-resolution rules from the level-gating contract:
/// what happens when a format omits, leaves-unspecified, or garbles its severity.
/// </summary>
public sealed class LevelRuleTests
{
    // ---- OTLP severityNumber 0 → current minimum ------------------------

    [Theory]
    [InlineData("info")]
    [InlineData("warn")]
    [InlineData("error")]
    public void Otlp_unspecified_severity_resolves_to_current_minimum(string currentMin)
    {
        // severityNumber 0 is OTLP UNSPECIFIED. Per the contract it resolves to
        // the pipeline's CURRENT minimum, read live at decode time.
        const string line =
            """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"severityNumber":0,"body":{"stringValue":"unspecified severity"}}]}]}]}""";

        var dispatcher = NewDispatcher(currentMin);
        var events = dispatcher.Decode(line, formatHint: null);

        events.Should().NotBeNull();
        var decoded = events!;
        decoded.Should().HaveCount(1);
        decoded[0].Level.Key.Should().Be(currentMin,
            "an OTLP record with unspecified severity is admitted at the current floor");
    }

    [Fact]
    public void Otlp_in_band_severity_maps_to_its_own_level_not_the_minimum()
    {
        // severityNumber 17 is ERROR; it must NOT be pulled down to the min.
        const string line =
            """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"severityNumber":17,"body":{"stringValue":"a real error"}}]}]}]}""";

        var events = NewDispatcher(currentMinKey: "info").Decode(line, formatHint: null);

        events.Should().NotBeNull();
        events!.Should().ContainSingle().Which.Level.Key.Should().Be("error");
    }

    // ---- CLEF absent @l → Information -----------------------------------

    [Fact]
    public void Clef_absent_level_resolves_to_information()
    {
        // CLEF idiomatically omits @l for Information. That is the format default,
        // not a "no level" event — so it resolves to info, not a reject.
        const string line = """{"@t":"2026-05-25T14:32:01.123Z","@mt":"no explicit level"}""";

        var events = NewDispatcher().Decode(line, formatHint: null);

        events.Should().NotBeNull();
        events!.Should().ContainSingle().Which.Level.Key.Should().Be("info");
    }

    [Fact]
    public void Clef_present_but_unknown_level_is_rejected()
    {
        // A PRESENT @l that resolves to nothing is malformed, not defaulted.
        const string line = """{"@t":"2026-05-25T14:32:01.123Z","@mt":"bad level","@l":"Bogus"}""";

        var events = NewDispatcher().Decode(line, formatHint: null);

        events.Should().BeNull("a present-but-unknown CLEF level is malformed");
    }

    // ---- Malformed lines are rejected -----------------------------------

    [Fact]
    public void Non_json_line_with_no_hint_is_rejected()
    {
        var events = NewDispatcher().Decode("this is not json", formatHint: null);
        events.Should().BeNull();
    }

    [Fact]
    public void Garbage_syslog_pri_is_rejected()
    {
        // A syslog line whose PRI is not an integer cannot resolve a severity.
        var events = NewDispatcher().Decode("<notapri>1 ... message", formatHint: "syslog");
        events.Should().BeNull();
    }

    // ---- The native path still works (no regression) --------------------

    [Fact]
    public void Herald_native_line_still_decodes_through_the_dispatcher()
    {
        // The loopback/default shape: level + message, no foreign signature. It
        // must sniff to HeraldNative and decode through the existing parser.
        const string line = """{"level":"warn","message":"native event","template":"native event"}""";

        var events = NewDispatcher().Decode(line, formatHint: null);

        events.Should().NotBeNull();
        var decoded = events!;
        decoded.Should().HaveCount(1);
        decoded[0].Level.Key.Should().Be("warn");
        decoded[0].Message.Should().Be("native event");
    }

    // ---- Harness --------------------------------------------------------

    private static IngestDispatcher NewDispatcher(string currentMinKey = "info") =>
        new(BuildRegistry(), new FixedMinimumLevelProvider(currentMinKey), NullLogger.Instance);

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

    private sealed class FixedMinimumLevelProvider : ICurrentMinimumLevelProvider
    {
        public FixedMinimumLevelProvider(string key) => CurrentMinimumLevelKey = key;
        public string CurrentMinimumLevelKey { get; }
    }
}
