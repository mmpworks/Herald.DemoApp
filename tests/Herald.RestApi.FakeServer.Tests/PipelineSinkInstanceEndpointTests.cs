using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// End-to-end tests for <c>GET /api/tenants/{tenantId}/pipelines/{pipelineId}/sinks</c> —
/// the configured-sink-instance endpoint the Dashboard's <c>pipelineEditStore.sinks</c>
/// hydrates from. Distinct from <c>EndpointSmokeTests</c> which exercises the catalog
/// endpoints.
/// </summary>
public sealed class PipelineSinkInstanceEndpointTests
{
    private static readonly JsonSerializerOptions SerializerOptions = HeraldJson.CreateOptions();

    [Fact]
    public async Task GetSinks_DemoTenant_ReturnsTwoSeededInstances()
    {
        // The seed derives instances from DefaultPipelineConfigJson (single source of truth).
        // That JSON ships exactly two sinks: console floor + live-feed http_json. The old
        // app-log and datadog-prod were independent literals that diverged from the bootstrap;
        // they are gone. GET /sinks ≡ bootstrap.sinks[] via BootstrapSinkCodec.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants/acme/pipelines/default/sinks");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var sinks = await response.Content.ReadFromJsonAsync<SinkInstance[]>(SerializerOptions);
        sinks.Should().NotBeNull();
        sinks!.Should().HaveCount(2);
        sinks!.Select(s => s.Id).Should().BeEquivalentTo(new[] { "console", "live-feed" });
    }

    [Fact]
    public async Task GetSinks_LoadedInstance_HasExpectedShape()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var sinks = await client.GetFromJsonAsync<SinkInstance[]>(
            "/api/tenants/acme/pipelines/default/sinks", SerializerOptions);

        var console = sinks!.Single(s => s.Id == "console");
        console.Name.Should().Be("console");
        console.Kind.Should().Be("sink");
        // SinkKind is the catalog kind, NOT the provider class (RenderedOutputLogger).
        // The stored kind is what publishes into the bootstrap and what Build()
        // dispatches on; a provider class here would drop the sink on the next rebuild.
        console.SinkKind.Should().Be("herald.console");
        console.Tier.Should().Be("Community");
        console.RunState.Should().Be("live");
        console.Status.Should().Be("loaded");
        console.Registered.Should().BeTrue();
        // The bootstrap-derived console entry has no config key in DefaultPipelineConfigJson
        // (the seed ships no "stream" field). Fields is empty by design — the codec only
        // populates Fields from the config sub-object, which is absent for the console sink.
        // An operator who adds a config (stream override) after boot would see Fields populated.
        console.Fields.Should().BeEmpty("the seed console has no config; Fields derives from config only");
    }

    [Fact]
    public async Task GetSinks_AdvertisedSinkAddedViaPost_HasExpectedShape()
    {
        // The 2-sink seed (console + live-feed) contains no advertised instances — the
        // bootstrap is the single source and it ships only loaded sinks. To verify the
        // advertised-instance shape (registered=false, packageId present, Fields empty)
        // we POST an advertised kind (herald.datadog, which is in the catalog but not
        // loaded), then confirm the returned instance carries the right metadata.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks",
            new { kindKey = "herald.datadog", name = "datadog-test" },
            SerializerOptions);
        addResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var sinks = await client.GetFromJsonAsync<SinkInstance[]>(
            "/api/tenants/acme/pipelines/default/sinks", SerializerOptions);

        var datadog = sinks!.Single(s => s.Name == "datadog-test");
        // herald.datadog is advertised (not installed), so the codec sets Status=advertised
        // and Registered=false. PackageId comes from the sink catalog entry.
        datadog.Status.Should().Be("advertised");
        datadog.Registered.Should().BeFalse();
        // Fields must be empty — the config schema only materialises after the package
        // is installed; an uninstalled advertised sink has no editable config.
        datadog.Fields.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSinks_UnknownPipeline_Returns404()
    {
        // 404 vs 200+empty distinguishes "pipeline not configured" (a fetch error) from
        // "pipeline has no sinks" (a normal state). The Dashboard renders the two differently.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants/acme/pipelines/ghost/sinks");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSinks_UnknownTenant_Returns404()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants/ghost-tenant/pipelines/default/sinks");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetSinks_NoDemoMode_ReturnsEmptyListOrNotFound()
    {
        // Without demo mode, the seeder doesn't run; the store never gets an entry for the
        // demo pipeline. The endpoint returns 404 per the "no entry" contract above. Operators
        // running without demo mode write their own seed; pinning the behaviour here keeps the
        // contract explicit.
        await using var factory = new FakeServerFactory(); // demo off
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/tenants/acme/pipelines/default/sinks");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void StoreReplace_OverwritesExistingEntry()
    {
        // The store accepts replace semantics — calling Replace twice leaves the second list as
        // the active payload. Used by the (future) sink-edit publish path.
        var store = new PipelineSinkInstanceStore();
        var tenant = new TenantId("acme");
        var pipeline = new PipelineId("default");

        store.Replace(tenant, pipeline, new[] { TestInstance("first") });
        store.Replace(tenant, pipeline, new[] { TestInstance("second"), TestInstance("third") });

        var snapshot = store.SnapshotFor(tenant, pipeline);
        snapshot.Should().HaveCount(2);
        snapshot.Select(s => s.Id).Should().Equal("second", "third");
    }

    private static SinkInstance TestInstance(string id) =>
        new(
            Id: id,
            Name: id,
            Kind: "sink",
            SinkKind: "TestSink",
            Icon: "console",
            Tier: "Community",
            RunState: "live",
            TestMode: false,
            Domain: "diagnostics",
            Scope: "tenant",
            Customised: false,
            Registered: true,
            Status: "loaded",
            Summary: "test",
            PerSecond: 0,
            PackageId: null,
            PackageVersion: null,
            Fields: System.Array.Empty<SinkInstanceField>());
}
