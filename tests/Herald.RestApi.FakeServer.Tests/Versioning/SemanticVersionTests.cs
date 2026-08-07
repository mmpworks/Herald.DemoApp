using FluentAssertions;
using Herald.RestApi.FakeServer.Versioning;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Versioning;

/// <summary>
/// Pins the pure half of the update check: parsing, semver ordering, and the
/// patch / minor / major classification the UI phrases its message from.
/// </summary>
public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("0.12.11", 0, 12, 11, "")]
    [InlineData("1.2.3", 1, 2, 3, "")]
    [InlineData("1.2", 1, 2, 0, "")]
    [InlineData("2", 2, 0, 0, "")]
    [InlineData("1.2.3-alpha.1", 1, 2, 3, "alpha.1")]
    [InlineData("1.2.3+build.7", 1, 2, 3, "")]
    [InlineData("1.2.3-rc.1+build.7", 1, 2, 3, "rc.1")]
    [InlineData("  1.2.3  ", 1, 2, 3, "")]
    [InlineData("1.2.3.4", 1, 2, 3, "")]
    public void TryParse_ReadsComponents(string text, int major, int minor, int patch, string prerelease)
    {
        SemanticVersion.TryParse(text, out var version).Should().BeTrue();

        version.Major.Should().Be(major);
        version.Minor.Should().Be(minor);
        version.Patch.Should().Be(patch);
        version.Prerelease.Should().Be(prerelease);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-version")]
    [InlineData("1.x.3")]
    [InlineData("-1.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3.4.5")]
    public void TryParse_RejectsMalformedInput(string? text)
    {
        SemanticVersion.TryParse(text, out var version).Should().BeFalse();

        version.Text.Should().BeNullOrEmpty();
    }

    [Fact]
    public void TryParse_DropsBuildMetadataFromDisplayText()
    {
        SemanticVersion.TryParse("0.12.11+9a3f2c1", out var version).Should().BeTrue();

        version.Text.Should().Be("0.12.11");
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.0", "1.1.0")]
    [InlineData("1.0.0", "2.0.0")]
    [InlineData("1.0.0-rc.1", "1.0.0")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.2")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-beta")]
    [InlineData("1.0.0-1", "1.0.0-alpha")]
    public void Compare_OrdersBySemverPrecedence(string lower, string higher)
    {
        SemanticVersion.TryParse(lower, out var low).Should().BeTrue();
        SemanticVersion.TryParse(higher, out var high).Should().BeTrue();

        (low < high).Should().BeTrue();
        (high > low).Should().BeTrue();
        low.Should().NotBe(high);
    }

    [Fact]
    public void Compare_IgnoresBuildMetadata()
    {
        SemanticVersion.TryParse("1.0.0+a", out var left).Should().BeTrue();
        SemanticVersion.TryParse("1.0.0+b", out var right).Should().BeTrue();

        left.Should().Be(right);
        (left <= right).Should().BeTrue();
        (left >= right).Should().BeTrue();
    }

    [Theory]
    [InlineData("0.12.11", "0.12.12", VersionDelta.Patch)]
    [InlineData("0.12.11", "0.13.0", VersionDelta.Minor)]
    [InlineData("0.12.11", "1.0.0", VersionDelta.Major)]
    [InlineData("0.12.11", "0.12.11", VersionDelta.None)]
    [InlineData("0.12.11", "0.12.10", VersionDelta.None)]
    [InlineData("0.12.11", "0.11.99", VersionDelta.None)]
    [InlineData("1.0.0-rc.1", "1.0.0", VersionDelta.Patch)]
    public void Classify_NamesTheStep(string current, string candidate, VersionDelta expected)
    {
        SemanticVersion.TryParse(current, out var from).Should().BeTrue();
        SemanticVersion.TryParse(candidate, out var to).Should().BeTrue();

        SemanticVersion.Classify(from, to).Should().Be(expected);
    }
}
