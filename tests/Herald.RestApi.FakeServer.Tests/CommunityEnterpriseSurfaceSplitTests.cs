using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pins the Community/Enterprise surface split behind
/// <c>FakeServerOptions.EnableEnterpriseSurface</c>.
///
/// Regression class: the OSS DemoApp package scrubs the
/// <c>Herald.RestApi.Contracts.Enterprise*</c> assemblies from its publish
/// output, so any code path the Community demo executes that touches an
/// Enterprise type crashes the installed tool with
/// <c>FileNotFoundException</c> (seen 2026-07-06: startup registration via
/// <c>AddHeraldRestApiHost</c>, then per-request via the demo principal's
/// Enterprise capability grants). These tests cannot remove assemblies from
/// the test bin, but they pin the observable contract of the split: with the
/// surface off, no Enterprise endpoint is mapped — the code paths that load
/// those assemblies never run.
/// </summary>
public sealed class CommunityEnterpriseSurfaceSplitTests
{
    private static FakeServerFactory CreateFactory(bool enterpriseSurface) =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
            opts.EnableEnterpriseSurface = enterpriseSurface;
        });

    [Theory]
    [InlineData("/api/tenants/acme/audit")]
    [InlineData("/api/tenants/acme/policies")]
    [InlineData("/api/gates")]
    public async Task Community_surface_does_not_map_enterprise_endpoints(string path)
    {
        await using var factory = CreateFactory(enterpriseSurface: false);
        using var client = factory.NewClient();

        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "Enterprise endpoints must not map on the Community host — the OSS tool ships without the Enterprise assemblies");
    }

    [Fact]
    public async Task Community_surface_still_serves_community_endpoints()
    {
        await using var factory = CreateFactory(enterpriseSurface: false);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants");
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the Community surface must stay fully functional with the Enterprise surface off");
    }

    [Fact]
    public async Task Enterprise_surface_maps_audit_endpoint_when_enabled()
    {
        await using var factory = CreateFactory(enterpriseSurface: true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants/acme/audit");
        response.StatusCode.Should().NotBe(HttpStatusCode.NotFound,
            "the default (Enterprise-on) surface keeps the audit endpoint mapped");
    }
}
