using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.FakeServer.Versioning;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Versioning;

/// <summary>
/// End-to-end shape of <c>GET /api/system/update-check</c>. The update check is disabled so
/// the test never reaches the network; the running-version half is what is pinned here.
/// </summary>
public sealed class VersionEndpointTests
{
    [Fact]
    public async Task GetVersion_ReportsRunningVersionsAndUpdateCommand()
    {
        await using var factory = new FakeServerFactory(opts => opts.UpdateCheck.Enabled = false);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/system/update-check");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = await response.Content.ReadFromJsonAsync<VersionReport>();
        report.Should().NotBeNull();
        report!.Product.Should().Be("Herald.DemoApp");
        report.UpdateCommand.Should().Be("dotnet tool update -g Herald.DemoApp");
        report.UpdateAvailable.Should().BeFalse();
        report.Packages.Should().HaveCount(2);
        report.Find("Herald.DemoApp").Should().NotBeNull();
        // Whatever Herald.OSS is loaded, the endpoint reports it rather than a placeholder.
        var core = report.Find("Herald.OSS");
        core.Should().NotBeNull();
        core!.Current.Should().Be(RunningVersions.HeraldCore);
        core.Current.Should().NotBe("0.0.0");
    }

    [Fact]
    public async Task GetVersion_SerializesDeltaAsALowercaseWord()
    {
        await using var factory = new FakeServerFactory(opts => opts.UpdateCheck.Enabled = false);
        using var client = factory.NewClient();

        var json = await client.GetStringAsync("/api/system/update-check");

        using var document = JsonDocument.Parse(json);
        var delta = document.RootElement
            .GetProperty("packages")[0]
            .GetProperty("delta")
            .GetString();
        delta.Should().Be("none");
        document.RootElement.GetProperty("packages")[0].GetProperty("package")
            .GetString().Should().Be("Herald.OSS");
    }
}
