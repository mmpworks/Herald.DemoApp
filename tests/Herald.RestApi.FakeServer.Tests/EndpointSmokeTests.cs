using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Endpoints;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;
using PipelineModel = Herald.RestApi.Pipeline;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// End-to-end smoke for the fake's new endpoints: <c>/api/sinks</c>,
/// <c>/api/system/edition-capabilities</c>, <c>/api/pipeline/catalog</c>, and the publish flow.
/// Demo mode is on so the seed bundle gives the assertions data to query.
/// </summary>
public sealed class EndpointSmokeTests
{
    [Fact]
    public async Task GetSinks_WithoutInclude_ReturnsLoadedAndAdvertised()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/sinks");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<SinkCatalogResponse>();
        body.Should().NotBeNull();
        body!.Loaded.Should().NotBeEmpty();
        body.Advertised.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetSinks_LoadedOnly_OmitsAdvertised()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/sinks?include=loaded");
        var body = await response.Content.ReadFromJsonAsync<SinkCatalogResponse>();

        body!.Loaded.Should().NotBeEmpty();
        body.Advertised.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSinks_AdvertisedOnly_OmitsLoaded()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/sinks?include=advertised");
        var body = await response.Content.ReadFromJsonAsync<SinkCatalogResponse>();

        body!.Loaded.Should().BeEmpty();
        body.Advertised.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetEditionCapabilities_ReturnsCommunity_ByDefault()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/system/edition-capabilities");
        var body = await response.Content.ReadFromJsonAsync<EditionCapabilities>();

        body.Should().NotBeNull();
        body!.Edition.Should().Be("Community");
        body.PaidSurfacesAvailable.Should().BeFalse();
        body.Features.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetPipelineCatalog_ReturnsLoadedAndAdvertisedAsFlatList()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/pipeline/catalog");
        var body = await response.Content.ReadFromJsonAsync<PipelineCatalogResponse>();

        body!.Entries.Should().NotBeEmpty();
        body.Entries.Should().Contain(e => e.Loaded);
        body.Entries.Should().Contain(e => !e.Loaded && e.InstallHint != null);
    }

    [Fact]
    public async Task PublishFlow_StageDraftThenPublish_AppliesEdit()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        const string NewConfigJson = """{"name":"default","minimumLevel":"Warning","sinks":[]}""";
        var stage = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/draft",
            new PipelineDraftRequest(NewConfigJson, DisplayName: "Default v2"));
        stage.StatusCode.Should().Be(HttpStatusCode.OK);

        var publish = await client.PostAsJsonAsync(
            "/api/pipeline/default/publish",
            new PipelinePublishRequest(new TenantId("acme")));
        publish.StatusCode.Should().Be(HttpStatusCode.OK);

        var live = await client.GetAsync("/api/tenants/acme/pipelines/default");
        live.StatusCode.Should().Be(HttpStatusCode.OK);
        var pipeline = await live.Content.ReadFromJsonAsync<PipelineModel>(SerializerOptions);
        pipeline!.DisplayName.Should().Be("Default v2");
        pipeline.ConfigJson.Should().Be(NewConfigJson);
    }

    [Fact]
    public async Task PublishFlow_WithoutStagedDraft_Returns404()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var publish = await client.PostAsJsonAsync(
            "/api/pipeline/default/publish",
            new PipelinePublishRequest(new TenantId("acme")));

        publish.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetDraft_WhenNothingStaged_Returns204()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants/acme/pipelines/default/draft");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// JSON options matching the Host's defaults — camelCase + JsonStringEnumConverter so the
    /// <see cref="PipelineStatus"/> enum and other enums round-trip as the strings the wire
    /// format emits.
    /// </summary>
    private static readonly JsonSerializerOptions SerializerOptions = HeraldJson.CreateOptions();
}
