using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pins the rich admin-summary endpoint <c>GET /api/admin/tenants</c> — the surface the
/// admin SPA dashboard reads for its per-tenant cards. Each summary composes
/// <c>{ id, name, edition, demoMode, live, sinks[], pipeline, health }</c> server-side
/// from the live host + tenant store + bootstrap-sink codec + edition/demo state, without
/// widening the narrow <c>Herald.RestApi.Contracts.Tenant</c> DTO.
/// </summary>
/// <remarks>
/// HTTP-driven through <see cref="FakeServerFactory"/> with the synthetic feed off, matching
/// the <see cref="DemoAppEngineTests"/> convention so the only state is the seed + whatever
/// the test mutates. The endpoint reads through the real composition, so a regression in any
/// composed surface (codec projection, health folding, demo flag) surfaces here.
/// </remarks>
public sealed class AdminTenantSummaryEndpointTests
{
    private static readonly JsonSerializerOptions Json = HeraldJson.CreateOptions();

    private static FakeServerFactory CreateDemoFactory() =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });

    private static async Task<JsonElement[]> GetTenantSummariesAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>("/api/admin/tenants", Json);
        return body.GetProperty("tenants").EnumerateArray().ToArray();
    }

    [Fact]
    public async Task GetAdminTenants_ReturnsSeedTenant_WithRichSummary()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var summaries = await GetTenantSummariesAsync(client);

        var acme = summaries.Single(t => t.GetProperty("id").GetString() == "acme");
        acme.GetProperty("name").GetString().Should().Be("Acme Corp");
        acme.GetProperty("edition").GetString().Should().Be("Community");
        // Demo mode is ON for the demo factory, so the watermark flag is true.
        acme.GetProperty("demoMode").GetBoolean().Should().BeTrue();
        // The seed pipeline is the tenant's single pipeline.
        acme.GetProperty("pipeline").GetProperty("id").GetString().Should().Be("default");
        acme.GetProperty("pipeline").GetProperty("name").GetString().Should().Be("Default Pipeline");
    }

    [Fact]
    public async Task GetAdminTenants_SeedTenant_CarriesRealBootstrapSinks()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var summaries = await GetTenantSummariesAsync(client);
        var acme = summaries.Single(t => t.GetProperty("id").GetString() == "acme");

        // The seed bootstrap ships console + live-feed (http_json). The summary projects the
        // SAME sinks GET /sinks returns, through the one codec — so the kinds line up.
        var sinkKinds = acme.GetProperty("sinks").EnumerateArray()
            .Select(s => s.GetProperty("sinkKind").GetString())
            .ToArray();
        sinkKinds.Should().Contain("herald.console");
        sinkKinds.Should().Contain("http_json");

        // Cross-check: the admin summary's sinks match the dedicated /sinks endpoint exactly.
        var dedicated = await client.GetFromJsonAsync<JsonElement>(
            "/api/tenants/acme/pipelines/default/sinks", Json);
        var dedicatedKinds = dedicated.EnumerateArray()
            .Select(s => s.GetProperty("sinkKind").GetString())
            .ToArray();
        sinkKinds.Should().BeEquivalentTo(dedicatedKinds);
    }

    [Fact]
    public async Task GetAdminTenants_SeedTenant_CarriesHealthSnapshot()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var summaries = await GetTenantSummariesAsync(client);
        var acme = summaries.Single(t => t.GetProperty("id").GetString() == "acme");

        var health = acme.GetProperty("health");
        // The health state is one of the lowercase snapshot values — same shape the
        // dedicated /api/diagnostics/pipeline-health endpoint returns.
        health.GetProperty("state").GetString()
            .Should().BeOneOf("building", "healthy", "degraded", "faulted");
        health.TryGetProperty("unavailableSinks", out _).Should().BeTrue(
            "the health shape always carries an unavailableSinks array (empty when healthy)");
    }

    [Fact]
    public async Task GetAdminTenants_ReflectsTenantAdd()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var before = await GetTenantSummariesAsync(client);
        before.Should().NotContain(t => t.GetProperty("id").GetString() == "globex");

        // Add a tenant through the existing CRUD surface.
        var createResp = await client.PostAsJsonAsync(
            "/api/tenants", new { id = "globex", displayName = "Globex Inc" }, Json);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var after = await GetTenantSummariesAsync(client);
        var globex = after.Single(t => t.GetProperty("id").GetString() == "globex");
        globex.GetProperty("name").GetString().Should().Be("Globex Inc");
        // A freshly-added tenant has no live pipeline yet (the host built its tenants at
        // boot); the honest answer is live:false rather than a green chip.
        globex.GetProperty("live").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task GetAdminTenants_ReflectsTenantRemove()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        // Add then remove through the existing CRUD surface.
        await client.PostAsJsonAsync(
            "/api/tenants", new { id = "initech", displayName = "Initech" }, Json);
        var present = await GetTenantSummariesAsync(client);
        present.Should().Contain(t => t.GetProperty("id").GetString() == "initech");

        var delResp = await client.DeleteAsync("/api/tenants/initech");
        delResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await GetTenantSummariesAsync(client);
        after.Should().NotContain(t => t.GetProperty("id").GetString() == "initech");
    }

    [Fact]
    public async Task GetAdminTenants_ReflectsSinkAdd_OnSeedTenant()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var before = await GetTenantSummariesAsync(client);
        var acmeBefore = before.Single(t => t.GetProperty("id").GetString() == "acme");
        var sinkCountBefore = acmeBefore.GetProperty("sinks").GetArrayLength();

        // Add a sink through the existing sink-CRUD surface (persists to the bootstrap,
        // which the summary projects).
        var addResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks",
            new { kindKey = "herald.console", name = "Summary Probe" }, Json);
        addResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var after = await GetTenantSummariesAsync(client);
        var acmeAfter = after.Single(t => t.GetProperty("id").GetString() == "acme");
        acmeAfter.GetProperty("sinks").GetArrayLength().Should().Be(sinkCountBefore + 1);
        acmeAfter.GetProperty("sinks").EnumerateArray()
            .Select(s => s.GetProperty("name").GetString())
            .Should().Contain("Summary Probe");
    }
}
