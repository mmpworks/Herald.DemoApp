using System.Linq;
using FluentAssertions;
using Herald.RestApi.FakeServer.Storage;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Storage;

/// <summary>
/// Pins the migration-window guarantees behind <see cref="PipelineBootstrapNormalizer"/>.
/// </summary>
/// <remarks>
/// The normalizer is the single chokepoint that hoists pre-migration root flight-recorder
/// fields into the canonical loggers-array entry. These tests pin the four interesting
/// dispositions: legacy-only, loggers-only, both present, neither present.
/// </remarks>
public sealed class PipelineBootstrapNormalizerTests
{
    [Fact]
    public void Normalize_hoists_legacy_root_fields_into_loggers_entry()
    {
        var bootstrap = new PipelineBootstrap
        {
            Levels = new[] { "Fatal", "Error", "Warning", "Debug" },
            LegacyFlightRecorder = "Debug",
            LegacyFlightRecorderEnabled = true,
        };

        var normalized = PipelineBootstrapNormalizer.Normalize(bootstrap);

        normalized.LegacyFlightRecorder.Should().BeNull("legacy fields are cleared on hoist");
        normalized.LegacyFlightRecorderEnabled.Should().BeNull();
        normalized.Loggers.Should().HaveCount(1);

        var fr = normalized.Loggers[0];
        fr.Kind.Should().Be(LoggerKinds.FlightRecorder);
        fr.Name.Should().Be("fr");
        fr.MinimumLevel.Should().Be("Debug");
        fr.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Normalize_is_idempotent_on_already_normalized_input()
    {
        var bootstrap = new PipelineBootstrap
        {
            Levels = new[] { "Fatal", "Error", "Warning", "Debug" },
            Loggers = new[]
            {
                new LoggerEntry
                {
                    Kind = LoggerKinds.FlightRecorder,
                    Name = "fr",
                    MinimumLevel = "Debug",
                    Enabled = false,
                },
            },
        };

        var first = PipelineBootstrapNormalizer.Normalize(bootstrap);
        var second = PipelineBootstrapNormalizer.Normalize(first);

        second.Loggers.Should().HaveCount(1, "no double-hoist when the entry already exists");
        second.Should().BeEquivalentTo(first);
    }

    [Fact]
    public void Normalize_prefers_existing_loggers_entry_over_legacy_root_fields()
    {
        // Half-migrated hand-edited file carries both. The loggers entry is the operator's
        // deliberate expression; the root fields are the stale leftover.
        var bootstrap = new PipelineBootstrap
        {
            Levels = new[] { "Fatal", "Error", "Warning", "Debug" },
            LegacyFlightRecorder = "Error",
            LegacyFlightRecorderEnabled = false,
            Loggers = new[]
            {
                new LoggerEntry
                {
                    Kind = LoggerKinds.FlightRecorder,
                    Name = "fr",
                    MinimumLevel = "Debug",
                    Enabled = true,
                },
            },
        };

        var normalized = PipelineBootstrapNormalizer.Normalize(bootstrap);

        normalized.LegacyFlightRecorder.Should().BeNull();
        normalized.LegacyFlightRecorderEnabled.Should().BeNull();
        normalized.Loggers.Should().HaveCount(1, "no duplicate entry created");
        normalized.Loggers[0].MinimumLevel.Should().Be("Debug",
            "the loggers-array entry wins over the legacy root pointer");
        normalized.Loggers[0].Enabled.Should().BeTrue();
    }

    [Fact]
    public void Normalize_returns_input_unchanged_when_neither_legacy_nor_loggers_entry_is_present()
    {
        // A bootstrap with no flight-recorder at all -- the SPA hides the button.
        var bootstrap = new PipelineBootstrap
        {
            Levels = new[] { "Fatal", "Error", "Warning" },
        };

        var normalized = PipelineBootstrapNormalizer.Normalize(bootstrap);

        normalized.Should().BeSameAs(bootstrap, "no-op fast path returns the same instance");
    }

    [Fact]
    public void FindFlightRecorder_returns_null_when_no_entry_exists()
    {
        PipelineBootstrapNormalizer.FindFlightRecorder(System.Array.Empty<LoggerEntry>())
            .Should().BeNull();
    }

    [Fact]
    public void FindFlightRecorder_returns_the_entry_when_present()
    {
        var entry = new LoggerEntry { Kind = LoggerKinds.FlightRecorder, Name = "fr" };
        var found = PipelineBootstrapNormalizer.FindFlightRecorder(new[] { entry });
        found.Should().BeSameAs(entry);
    }
}
