using FluentAssertions;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Demo;

/// <summary>Pins the <c>--demo</c> / <c>--url</c> flag parser shape.</summary>
public sealed class FakeServerHostArgsTests
{
    [Fact]
    public void EmptyArgs_LeavesDemoOff_AndUrlNull()
    {
        var options = FakeServerHost.ParseArgs(System.Array.Empty<string>());

        options.EnableDemoMode.Should().BeFalse();
        options.Url.Should().BeNull();
    }

    [Fact]
    public void DemoFlag_TogglesDemoMode()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--demo" });

        options.EnableDemoMode.Should().BeTrue();
    }

    [Fact]
    public void UrlFlag_SpaceSeparated_AssignsUrl()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--url", "http://localhost:5111" });

        options.Url.Should().Be("http://localhost:5111");
    }

    [Fact]
    public void UrlFlag_EqualsForm_AssignsUrl()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--url=http://localhost:5222" });

        options.Url.Should().Be("http://localhost:5222");
    }

    [Fact]
    public void DemoAndUrl_BothApplied()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--demo", "--url", "http://localhost:5333" });

        options.EnableDemoMode.Should().BeTrue();
        options.Url.Should().Be("http://localhost:5333");
    }

    [Fact]
    public void CaseInsensitive_FlagNames()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--DEMO", "--URL=http://localhost:5444" });

        options.EnableDemoMode.Should().BeTrue();
        options.Url.Should().Be("http://localhost:5444");
    }

    [Fact]
    public void UpdateCheck_IsOnByDefault()
    {
        var options = FakeServerHost.ParseArgs(System.Array.Empty<string>());

        options.UpdateCheck.Enabled.Should().BeTrue();
    }

    [Fact]
    public void NoUpdateCheckFlag_DisablesTheCheck()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--demo", "--no-update-check" });

        options.EnableDemoMode.Should().BeTrue();
        options.UpdateCheck.Enabled.Should().BeFalse();
    }

    [Fact]
    public void UnknownFlag_IsIgnored()
    {
        var options = FakeServerHost.ParseArgs(new[] { "--unknown", "--demo", "junk" });

        options.EnableDemoMode.Should().BeTrue();
        options.Url.Should().BeNull();
    }
}
