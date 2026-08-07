using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi;
using Herald.RestApi.FakeServer.Sse;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// HTTP-shape smoke for <see cref="ILiveViewerAdminApi"/> wired through the FakeServer DI graph.
/// Proves: (a) the Host's <c>MapLiveViewerAdminEndpoints</c> composes into FakeServer per
/// <see cref="FakeServerHostExtensions.MapHeraldFakeServer"/>; (b) the DI replacement actually
/// installs the broadcaster decorator; (c) every endpoint family round-trips against the seeded
/// demo state without an explicit per-test seed call.
/// </summary>
public sealed class LiveViewerEndpointTests
{
    [Fact]
    public async Task LiveViewerAdminApi_IsRegistered_AsBroadcasterDecorator()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        var resolved = factory.Services.GetRequiredService<ILiveViewerAdminApi>();

        // The broadcaster wraps the InMemory impl. Asserting the type confirms the
        // services.Replace in FakeServerHostExtensions ran ahead of the Host's TryAddSingleton.
        resolved.Should().BeOfType<LiveViewerConfigChangeBroadcaster>();
    }

    [Fact]
    public async Task SetLevelStyle_HappyPath_Returns200()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();
        var body = new UpdateLevelStyleRequest(
            new LevelStyle("#00FFAA", null, Bold: true, false, false, false));

        // Per the NAME-bound identity rule, the level id IS the name verbatim.
        // "Error" is one of the six seeded Serilog levels (Fatal, Error, Warning,
        // Information, Debug, Verbose). "Charles" was a debugging artifact and is
        // no longer seeded; this test uses "Error" — always present in the seed.
        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/Error/style", body);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SetMinLevel_HappyPath_Returns200()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/min",
            new SetMinLevelRequest(Priority: 3));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SetFlightRecorder_HappyPath_Returns200()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Priority 6 = Verbose. The seeded minimum-visible-level is Warning (priority 3),
        // and the SetFlightRecorder contract rejects an FR threshold more severe than the
        // visible floor (priority < min). Priority 6 (6 >= 3) is at-or-above the floor, so valid.
        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/flight-recorder",
            new SetFlightRecorderRequest(Priority: 6, Enabled: true));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReorderLevels_HappyPath_Returns200_AndBumpsETag()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        var (originalETag, ordered) = ReadLevelsETagAndIds(factory, new TenantId("acme"), new PipelineId("default"));

        using var client = factory.NewClient();
        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/order",
            new ReorderLevelsRequest(ordered, originalETag));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var (newETag, _) = ReadLevelsETagAndIds(factory, new TenantId("acme"), new PipelineId("default"));
        // ReorderLevels always bumps the ETag even when the order is unchanged.
        newETag.Value.Should().NotBe(originalETag.Value);
    }

    [Fact]
    public async Task CreateLevel_DuplicateName_Returns409()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();
        // "Verbose" is in the six-level Serilog seed bundle — a second create must conflict.
        // "Charles" was a debugging artifact and is no longer seeded.
        var body = new CreateLevelRequest("Verbose",
            new LevelStyle("#FFFFFF", null, false, false, false, false));

        var response = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", body);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task SetCategoryActive_HappyPath_Returns200()
    {
        // Categories are ZERO seeded — Herald.OSS ships none (the panel fills from the live
        // feed). Create one first so the active-toggle PATCH has a target to mutate.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var createBody = new CreateCategoryRequest("auth",
            new CategoryStyle("#7DD3FC", null, false, false, false, false));
        var createResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/categories", createBody);
        // POST /categories returns 200 OK (Results.Ok) — the endpoint does not distinguish
        // create vs update with a 201; the SPA uses the SSE envelope's "create" verb for that.
        createResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/categories/auth/active",
            new SetCategoryActiveRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SetEnricherConfig_OpaqueJson_RoundTrips()
    {
        // Enrichers are seeded using their emitted FIELD-name (snake_case) as identity —
        // the Core built-in MachineNameLogEnricher emits the field "machine_name", which is
        // active by default. The old "enricher.request-id" was a fabricated demo fixture;
        // the ratified seed only carries the seven Core field expansions.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();
        using var doc = JsonDocument.Parse("""{"format":"short"}""");
        var body = new UpdateEnricherConfigRequest(doc.RootElement.Clone());

        var response = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/enrichers/machine_name/config",
            body);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Reads the current levels-list ETag through the seed-builder accessor and pairs it with
    /// the demo seed's level id set (the seed is deterministic, see <see cref="Seeds.DemoSeeder"/>).
    /// </summary>
    private static (ETag ETag, System.Collections.Generic.List<LevelId> Ids) ReadLevelsETagAndIds(
        FakeServerFactory factory, TenantId tenantId, PipelineId pipelineId)
    {
        ETag etag = default;
        var store = factory.Services.GetRequiredService<InMemoryTenantStore>();
        store.SeedLiveViewerState(tenantId, pipelineId, seed => etag = seed.LevelsETag);
        return (etag, new System.Collections.Generic.List<LevelId>(DefaultLevelIdSet));
    }

    // Per the NAME-bound identity rule, level ids carry the operator/seed name verbatim.
    // The capitalized form here mirrors DemoSeeder.DefaultLevels — Serilog's six levels.
    // "Charles" was a debugging artifact that was never part of the canonical seed and has
    // been removed; the set is now exactly the six Serilog severity names.
    private static readonly LevelId[] DefaultLevelIdSet =
    {
        new("Fatal"), new("Error"), new("Warning"), new("Information"),
        new("Debug"), new("Verbose"),
    };
}
