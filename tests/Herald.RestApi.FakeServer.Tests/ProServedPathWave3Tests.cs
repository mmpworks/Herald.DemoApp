using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using MMP.Herald;
using MMP.Herald.Licensing;
using MMP.Herald.Quick;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pro wave-3 defect pins, exercised over a REAL Kestrel host (the
/// <see cref="ProTwoTenantServerFixture"/>) — NOT the in-process TestServer. The
/// browser re-walk found D1 passing on TestServer but failing against the served
/// <c>--pro</c> Kestrel path; the divergence is what these tests lock so a future
/// stale-or-divergent served composition is caught at the same surface a browser hits.
/// </summary>
/// <remarks>
/// <para>
/// <b>D1</b> — activation must flip <c>GET /api/system/edition-capabilities</c> to Pro and
/// stay Pro across a second probe (a browser reload re-runs the boot probe; the server holds
/// activation as session state). The single <see cref="Storage.EditionCapabilityState"/>
/// holder the activate endpoint writes is the same instance the edition-capabilities reader
/// resolves — these tests prove that over the real served graph, not the TestServer one.
/// </para>
/// <para>
/// <b>D2b</b> — a non-seed Pro tenant's per-tenant <c>levels</c> hydration must return 200
/// with a valid shape, before AND after activation. The Pro companies seed with their own
/// bootstrap level set now, so the viewer hydrates the canonical six levels rather than 0
/// entries. A pipeline with genuinely empty levels must return an empty-but-valid shape, never
/// a 500 (the defensive guard in <c>ConsolidatedLevelEndpoints.ReadResolvedAsync</c>).
/// </para>
/// <para>
/// <b>D3</b> — <c>GET .../sinks/editable-config</c> must resolve 200; the literal
/// <c>editable-config</c> segment is not swallowed by the <c>{sinkId}</c> mutation template.
/// </para>
/// <para>
/// These tests mutate the process-global Herald.OSS capability statics on activation, so they
/// run in the non-parallel <see cref="HeraldVersionGlobalStateCollection"/> collection and
/// restore the statics on dispose — same discipline as the other activation tests.
/// </para>
/// </remarks>
[Collection(HeraldVersionGlobalStateCollection.Name)]
public sealed class ProServedPathWave3Tests : IDisposable
{
    private const string Kid = "pro-wave3-served-kid";
    private const string CompanyA = "northwind";
    private const string CompanyB = "contoso";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Snapshot the process-global statics so a failed assertion mid-test can't leak an
    // activated cap-set or installed policy into a sibling test.
    private readonly Action<string> _originalPolicy = HeraldTenant.TenantAdmissionPolicy;

    public void Dispose()
    {
        HeraldTenant.TenantAdmissionPolicy = _originalPolicy;
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        HeraldVersion.CapabilityResolver = null!;
    }

    // --- D1: served-path edition holder flips + survives a reload ---------

    [Fact]
    public async Task D1_Served_activate_flips_edition_capabilities_to_Pro_and_stays_Pro_on_reload()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        // Boot probe over real Kestrel — the locked Community default.
        var before = await GetEditionAsync(client);
        before.Edition.Should().Be("Community");
        before.PaidSurfacesAvailable.Should().BeFalse();

        // Activate. The body reports Pro (the activate path computes Pro) — D1's symptom was
        // that the served edition-capabilities reader still read Community after this.
        var token = minter.MintProToken(
            EditionCapabilityPresets.MultiTenant, EditionCapabilityPresets.DemoWatermark);
        var activate = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token }, Json);
        activate.StatusCode.Should().Be(HttpStatusCode.OK);
        var activateBody = await activate.Content.ReadFromJsonAsync<JsonElement>(Json);
        activateBody.GetProperty("edition").GetString().Should().Be("pro");

        // First post-activation probe — Pro, paid surfaces on. This is the read that was
        // returning Community on the stale served binary.
        var afterProbe = await GetEditionAsync(client);
        afterProbe.Edition.Should().Be("Pro");
        afterProbe.PaidSurfacesAvailable.Should().BeTrue(
            "the served activate endpoint writes the SAME EditionCapabilityState holder the "
            + "edition-capabilities reader resolves");

        // SIMULATED RELOAD: re-run the boot probe against the same Kestrel process.
        var reloadProbe = await GetEditionAsync(client);
        reloadProbe.Edition.Should().Be("Pro");
        reloadProbe.PaidSurfacesAvailable.Should().BeTrue(
            "the server holds activation for the process lifetime, so a browser reload stays unlocked");
    }

    // --- D2b: non-seed Pro tenant levels hydrate 200 ----------------------

    [Fact]
    public async Task D2b_Served_nonseed_Pro_tenant_levels_return_200_with_canonical_set()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        // Both companies hydrate their per-tenant levels even BEFORE activation (the gate
        // locks the live pipeline, not the read-only hydration surface). The Pro seed now
        // projects each company's bootstrap level set into its live-viewer state.
        foreach (var company in new[] { CompanyA, CompanyB })
        {
            var (status, body) = await GetLevelsAsync(client, company);
            status.Should().Be(HttpStatusCode.OK,
                $"the {company} Pro tenant's per-tenant levels must hydrate, not 500");
            body.GetProperty("levels").EnumerateArray()
                .Select(e => e.GetString())
                .Should().BeEquivalentTo(
                    new[] { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" },
                    "the Pro tenant seeds the shared bootstrap's canonical six levels");
            body.GetProperty("minimumLevel").GetString().Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public async Task D2b_Served_nonseed_Pro_tenant_levels_stay_200_after_activation()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        var token = minter.MintProToken(EditionCapabilityPresets.MultiTenant);
        (await client.PostAsJsonAsync("/api/system/license/activate", new { token }, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var (status, body) = await GetLevelsAsync(client, CompanyA);
        status.Should().Be(HttpStatusCode.OK, "activation brings the tenant live; its levels still hydrate");
        body.GetProperty("levels").EnumerateArray().Should().NotBeEmpty();
    }

    [Fact]
    public async Task D2b_Served_pipeline_with_no_levels_returns_empty_but_valid_not_500()
    {
        // Defensive: a pipeline whose live-viewer state was never seeded has an empty level
        // list. The hydration read must return an empty-but-valid shape, never index [^1] on
        // an empty array and surface a 500. A freshly-created pipeline (no live-viewer seed)
        // under the always-present seed tenant is the cleanest way to reach a genuinely
        // level-less pipeline. Pipeline CRUD is not gated by the admission policy (that gates
        // the live pipeline BUILD), so this succeeds on a waiting server.
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        const string seedTenant = "acme"; // DemoSeeder.Apply seeds this tenant in demo mode.
        var createBody = new CreatePipelineBody(
            DisplayName: "levelless",
            // A bootstrap with no levels[] — a hand-edited or partially-configured pipeline.
            ConfigJson: """{"name":"levelless","sinks":[],"levels":[],"loggers":[]}""");
        var create = await client.PostAsJsonAsync(
            $"/api/tenants/{seedTenant}/pipelines", createBody, Json);
        create.StatusCode.Should().Be(HttpStatusCode.Created,
            "pipeline CRUD is not admission-gated, so creating a pipeline succeeds");
        var created = await create.Content.ReadFromJsonAsync<JsonElement>(Json);
        var pipelineId = created.GetProperty("id").GetString();
        pipelineId.Should().NotBeNullOrEmpty();

        var levels = await client.GetAsync(
            $"/api/tenants/{seedTenant}/pipelines/{pipelineId}/levels");
        levels.StatusCode.Should().Be(HttpStatusCode.OK,
            "an empty level list is a valid degenerate state; the read must not 500");
        var body = await levels.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("levels").EnumerateArray().Should().BeEmpty();
        body.GetProperty("minimumLevel").GetString().Should().BeEmpty(
            "no levels means no minimum-level pointer to resolve");
    }

    // --- D3: editable-config GET resolves 200 (literal beats {sinkId}) ----

    [Fact]
    public async Task D3_Served_editable_config_GET_resolves_200_not_405()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        // The literal `editable-config` segment must win over the `{sinkId}` mutation
        // template (which only maps PUT/DELETE). A 405 would mean the GET was shadowed.
        var response = await client.GetAsync(
            $"/api/tenants/{CompanyA}/pipelines/default/sinks/editable-config");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "GET .../sinks/editable-config resolves to its own handler, not the {sinkId} template");
    }

    // --- Helpers ----------------------------------------------------------

    private static void EmptyCaps() =>
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));

    private static async Task<EditionEnvelope> GetEditionAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(
            "/api/system/edition-capabilities", Json);
        return new EditionEnvelope(
            body.GetProperty("edition").GetString() ?? "",
            body.GetProperty("paidSurfacesAvailable").GetBoolean());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetLevelsAsync(
        HttpClient client, string tenant)
    {
        var response = await client.GetAsync(
            $"/api/tenants/{tenant}/pipelines/default/levels");
        // Read the body only on success — an error body is a ProblemDetails shape, not the
        // LevelStateResponse the caller wants to inspect.
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, default);
        }
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        return (response.StatusCode, body);
    }

    private sealed record EditionEnvelope(string Edition, bool PaidSurfacesAvailable);

    private sealed record CreatePipelineBody(string DisplayName, string ConfigJson);
}
