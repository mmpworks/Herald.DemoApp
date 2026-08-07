using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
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
/// The HTTP-level two-tenant proof — the backbone of the Pro install e2e walk. Runs the
/// FakeServer over a REAL Kestrel port with the Pro two-tenant source, boots WAITING, then
/// activates a multi-tenant + demo-watermark token over HTTP and asserts the two companies
/// come live with their distinct sinks, healthy, demo-tagged — and that before activation
/// they are NOT live and a non-seed event is dropped (never cross-routed).
/// </summary>
/// <remarks>
/// These tests mutate the process-global Herald.OSS capability statics (the activation seeds
/// them), so they run in the non-parallel <see cref="HeraldVersionGlobalStateCollection"/>
/// collection and restore the statics on dispose — same discipline as
/// <see cref="LicenseActivationEndpointTests"/> and the admission tests. A real socket is
/// required because the http_json loopback (how the test observes each company's events over
/// HTTP) only resolves against a bound port.
/// </remarks>
[Collection(HeraldVersionGlobalStateCollection.Name)]
public sealed class ProTwoTenantHttpTests : IDisposable
{
    private const string Kid = "pro-2tenant-test-kid";
    private const string CompanyA = "northwind";
    private const string CompanyB = "contoso";
    private const string CompanyASink = "northwind-audit";
    private const string CompanyBSink = "contoso-archive";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Snapshot the global statics so a failed assertion mid-test can't leak an activated
    // cap-set or installed policy into a sibling test.
    private readonly Action<string> _originalPolicy = HeraldTenant.TenantAdmissionPolicy;

    public void Dispose()
    {
        HeraldTenant.TenantAdmissionPolicy = _originalPolicy;
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        HeraldVersion.CapabilityResolver = null!;
    }

    [Fact]
    public async Task BootWaiting_CompaniesPresentButNotLive_ThenActivation_BringsThemLive()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        // --- Boot WAITING: companies are seeded (present + distinct sinks) but NOT live ---
        var before = await GetTenantSummariesAsync(client);
        var beforeA = before.Single(t => t.Id == CompanyA);
        var beforeB = before.Single(t => t.Id == CompanyB);

        beforeA.Live.Should().BeFalse("a waiting server has not admitted the gated companies yet");
        beforeB.Live.Should().BeFalse("a waiting server has not admitted the gated companies yet");
        beforeA.Sinks.Should().Contain(s => s == CompanyASink,
            "the company's distinct sink is visible from its seeded bootstrap even before it comes live");
        beforeB.Sinks.Should().Contain(s => s == CompanyBSink);

        // --- Activate over HTTP with a multi-tenant + demo-watermark token ---
        var token = minter.MintProToken(
            EditionCapabilityPresets.MultiTenant, EditionCapabilityPresets.DemoWatermark);
        var activateResponse = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token }, Json);

        activateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var activateBody = await activateResponse.Content.ReadFromJsonAsync<JsonElement>(Json);
        activateBody.GetProperty("product").GetString().Should().Be("herald-pro");
        var activated = activateBody.GetProperty("activatedTenants")
            .EnumerateArray().Select(e => e.GetString()).ToArray();
        activated.Should().BeEquivalentTo(new[] { CompanyA, CompanyB },
            "activation must bring up exactly the two gated companies");

        // --- After activation: both companies live, healthy, demo-tagged, distinct sinks ---
        var after = await GetTenantSummariesAsync(client);
        var afterA = after.Single(t => t.Id == CompanyA);
        var afterB = after.Single(t => t.Id == CompanyB);

        afterA.Live.Should().BeTrue("activation unlocked the multi-tenant grant; A's pipeline built");
        afterB.Live.Should().BeTrue("activation unlocked the multi-tenant grant; B's pipeline built");
        afterA.Health.Should().BeOneOf("healthy", "degraded");
        afterB.Health.Should().BeOneOf("healthy", "degraded");
        afterA.DemoMode.Should().BeTrue("the activated token grants demo-watermark");
        afterB.DemoMode.Should().BeTrue();
        afterA.Sinks.Should().Contain(s => s == CompanyASink);
        afterB.Sinks.Should().Contain(s => s == CompanyBSink);
    }

    [Fact]
    public async Task AfterActivation_EventsAreIsolatedPerCompany_AndDemoWatermarked()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        var token = minter.MintProToken(
            EditionCapabilityPresets.MultiTenant, EditionCapabilityPresets.DemoWatermark);
        (await client.PostAsJsonAsync("/api/system/license/activate", new { token }, Json))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Drive distinct events per company through the tenant-scoped producer endpoint.
        await PostEventAsync(client, CompanyA, "alpha-from-northwind");
        await PostEventAsync(client, CompanyB, "beta-from-contoso");

        // Each company's events flow: its pipeline -> its http_json loopback (carrying its
        // tenant) -> /api/logs/sse-publish -> the SSE buffer tagged with that tenant. Poll the
        // recent feed until both arrive (real socket round-trip is async).
        var feed = await PollRecentUntilAsync(client,
            ready: logs => logs.Any(l => l.Message.Contains("alpha-from-northwind"))
                        && logs.Any(l => l.Message.Contains("beta-from-contoso")));

        var alpha = feed.Single(l => l.Message.Contains("alpha-from-northwind"));
        var beta = feed.Single(l => l.Message.Contains("beta-from-contoso"));

        // Isolation: A's event is tagged tenant=A, B's tenant=B — never cross-routed.
        alpha.TenantId.Should().Be(CompanyA, "Northwind's event must reach only Northwind's tenant feed");
        beta.TenantId.Should().Be(CompanyB, "Contoso's event must reach only Contoso's tenant feed");
        feed.Where(l => l.Message.Contains("alpha-from-northwind"))
            .Should().OnlyContain(l => l.TenantId == CompanyA,
                "no copy of A's event may appear under B's tenant");
        feed.Where(l => l.Message.Contains("beta-from-contoso"))
            .Should().OnlyContain(l => l.TenantId == CompanyB);

        // Demo watermark on the wire: every routed event carries the LicenseTier=Demo property.
        alpha.LicenseTier.Should().Be("Demo", "the demo tagger stamps every routed event");
        beta.LicenseTier.Should().Be("Demo");
    }

    [Fact]
    public async Task BeforeActivation_NonSeedEventIsDropped_NotCrossRouted()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var fixture = new ProTwoTenantServerFixture(minter.PublicKey, Kid);
        using var client = fixture.NewClient();

        // No activation yet — the companies are gated, no live pipeline for either.
        var summaries = await GetTenantSummariesAsync(client);
        summaries.Single(t => t.Id == CompanyA).Live.Should().BeFalse();
        summaries.Single(t => t.Id == CompanyB).Live.Should().BeFalse();

        // Drive an event for a gated company. With no live pipeline the drain drops it; it must
        // NEVER surface under another tenant. Give the async drain a beat, then assert the feed
        // carries no copy of the dropped event under any tenant.
        await PostEventAsync(client, CompanyA, "dropped-before-activation");
        await Task.Delay(750);

        var feed = await GetRecentAsync(client);
        feed.Should().NotContain(l => l.Message.Contains("dropped-before-activation"),
            "a gated company's event has no live pipeline; it is dropped, never cross-routed");
    }

    // --- Helpers ----------------------------------------------------------

    private static void EmptyCaps() =>
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));

    private static async Task PostEventAsync(HttpClient client, string tenant, string message)
    {
        // The producer's NDJSON shape; ?tenant= routes it into that company's pipeline.
        var ndjson = JsonSerializer.Serialize(new
        {
            level_key = "error",
            message,
            message_template = message,
            category = "test",
        });
        var response = await client.PostAsync(
            $"/api/logs/incoming?tenant={tenant}",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private static async Task<IReadOnlyList<TenantSummary>> GetTenantSummariesAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>("/api/admin/tenants", Json);
        var list = new List<TenantSummary>();
        foreach (var t in body.GetProperty("tenants").EnumerateArray())
        {
            var sinks = t.GetProperty("sinks").EnumerateArray()
                .Select(s => s.GetProperty("name").GetString() ?? "")
                .ToArray();
            list.Add(new TenantSummary(
                Id: t.GetProperty("id").GetString() ?? "",
                Live: t.GetProperty("live").GetBoolean(),
                DemoMode: t.GetProperty("demoMode").GetBoolean(),
                Health: t.GetProperty("health").GetProperty("state").GetString() ?? "",
                Sinks: sinks));
        }
        return list;
    }

    private static async Task<IReadOnlyList<FeedLog>> GetRecentAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>("/api/logs/recent?count=500", Json);
        var list = new List<FeedLog>();
        foreach (var e in body.EnumerateArray())
        {
            var tenantId = e.TryGetProperty("tenantId", out var t) ? t.GetString() ?? "" : "";
            var message = e.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            // The wire options camelCase dictionary KEYS, so the LicenseTier watermark
            // property surfaces as "licenseTier" in the payload's properties map.
            var licenseTier = ReadProperty(e, "licenseTier");
            list.Add(new FeedLog(tenantId, message, licenseTier));
        }
        return list;
    }

    // The watermark rides in the payload's "properties" map. Read it tolerantly — absent until
    // an event is demo-tagged and round-trips through the loopback.
    private static string? ReadProperty(JsonElement envelope, string name)
    {
        if (!envelope.TryGetProperty("properties", out var props)
            || props.ValueKind != JsonValueKind.Object
            || !props.TryGetProperty(name, out var value))
        {
            return null;
        }
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static async Task<IReadOnlyList<FeedLog>> PollRecentUntilAsync(
        HttpClient client, Func<IReadOnlyList<FeedLog>, bool> ready, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var feed = await GetRecentAsync(client);
            if (ready(feed))
            {
                return feed;
            }
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"Recent feed did not reach the expected state within {timeoutMs}ms " +
                    $"(saw {feed.Count} log(s)).");
            }
            await Task.Delay(50);
        }
    }

    private sealed record TenantSummary(
        string Id, bool Live, bool DemoMode, string Health, IReadOnlyList<string> Sinks);

    private sealed record FeedLog(string TenantId, string Message, string? LicenseTier);
}
