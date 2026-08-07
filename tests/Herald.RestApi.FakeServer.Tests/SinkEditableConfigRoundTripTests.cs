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
/// Pins the D3 sink-edit round-trip: the SPA reads the SYMMETRIC editable sink config,
/// edits it, stages it as a draft, publishes, and the admin summary shows the EDITED sinks
/// rather than "no destinations yet". The bug this guards is the shape asymmetry — the
/// summary exposes instance shape but the configJson edit needs bootstrap shape, so a draft
/// of bare-string sinks parsed to null and wiped the destination list on publish.
/// </summary>
/// <remarks>
/// HTTP-driven through <see cref="FakeServerFactory"/> with the synthetic feed off, matching
/// the <see cref="AdminTenantSummaryEndpointTests"/> convention so the only state is the seed
/// plus what the test edits. The round-trip exercises the real composition end to end:
/// editable-config GET → draft PUT → publish POST → admin-summary GET.
/// </remarks>
public sealed class SinkEditableConfigRoundTripTests
{
    private const string Tenant = "acme";
    private const string Pipeline = "default";

    private static readonly JsonSerializerOptions Json = HeraldJson.CreateOptions();

    private static FakeServerFactory CreateDemoFactory() =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });

    [Fact]
    public async Task EditableConfig_isReadable_andMatchesSeedSinks()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var editable = await GetEditableSinksAsync(client);

        // The seed ships console + http_json. The editable config is a pure function of the
        // authoritative bootstrap, so it carries the same kinds GET /sinks shows.
        var kinds = editable.Select(s => s.GetProperty("kind").GetString()).ToArray();
        kinds.Should().Contain("herald.console");
        kinds.Should().Contain("http_json");
    }

    [Fact]
    public async Task EditSinks_throughDraftPublish_restoresSinks_notWipesThem()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        // 1. Read the symmetric editable config and re-project it to the shape the SPA sends
        //    back (kind/name/runState/config) — proving the read shape IS the send shape.
        var editable = await GetEditableSinksAsync(client);
        var seedCount = editable.Length;
        seedCount.Should().BeGreaterThan(0, "the seed pipeline ships sinks");

        var roundTripped = editable.Select(ReprojectEditable).ToList();

        // 2. Edit: add one editable sink (the round-trippable shape, NOT a bare string).
        roundTripped.Add(BuildEditableSink("http_json", "northwind-audit", "live"));
        var edited = roundTripped.ToArray();

        // 3. Stage the edited config as a draft (the SPA sends the editable sinks inside
        //    configJson.sinks — exactly the shape it just read).
        var configJson = BuildConfigJson(edited);
        var stage = await client.PutAsJsonAsync(
            $"/api/tenants/{Tenant}/pipelines/{Pipeline}/draft",
            new { configJson },
            Json);
        stage.StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Publish the draft.
        var publish = await client.PostAsJsonAsync(
            $"/api/pipeline/{Pipeline}/publish",
            new { tenantId = Tenant },
            Json);
        publish.StatusCode.Should().Be(HttpStatusCode.OK);

        // 5. The admin summary shows the EDITED sinks — restored, not wiped.
        var summarySinks = await GetAdminSummarySinkNamesAsync(client);
        summarySinks.Should().NotBeEmpty("editing sinks must restore them, not wipe the list");
        summarySinks.Should().Contain("northwind-audit", "the newly edited sink round-trips into the summary");
        summarySinks.Length.Should().Be(seedCount + 1);
    }

    [Fact]
    public async Task Publish_withBareStringSinks_doesNotWipeDestinations()
    {
        // The legacy-shape defensive belt: even if the editor stages bare-string sinks
        // (the pre-fix shape), publish heals them into the canonical bootstrap shape and the
        // summary still shows them instead of "no destinations yet".
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var configJson = "{\"sinks\":[\"northwind-audit\",\"acme-console\"]}";
        var stage = await client.PutAsJsonAsync(
            $"/api/tenants/{Tenant}/pipelines/{Pipeline}/draft",
            new { configJson },
            Json);
        stage.StatusCode.Should().Be(HttpStatusCode.OK);

        var publish = await client.PostAsJsonAsync(
            $"/api/pipeline/{Pipeline}/publish",
            new { tenantId = Tenant },
            Json);
        publish.StatusCode.Should().Be(HttpStatusCode.OK);

        var summarySinks = await GetAdminSummarySinkNamesAsync(client);
        summarySinks.Should().Contain("northwind-audit");
        summarySinks.Should().Contain("acme-console");
    }

    // --- helpers ---

    private static async Task<JsonElement[]> GetEditableSinksAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(
            $"/api/tenants/{Tenant}/pipelines/{Pipeline}/sinks/editable-config", Json);
        return body.GetProperty("sinks").EnumerateArray().ToArray();
    }

    private static async Task<string[]> GetAdminSummarySinkNamesAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>("/api/admin/tenants", Json);
        var acme = body.GetProperty("tenants").EnumerateArray()
            .Single(t => t.GetProperty("id").GetString() == Tenant);
        return acme.GetProperty("sinks").EnumerateArray()
            .Select(s => s.GetProperty("name").GetString() ?? string.Empty)
            .ToArray();
    }

    // Builds the editable sink shape the codec round-trips — kind/name/runState/config.
    private static object BuildEditableSink(string kind, string name, string runState) =>
        new { kind, name, runState, config = new System.Collections.Generic.Dictionary<string, object?>() };

    // Re-projects a read editable sink back to the send shape — what the SPA reads IS what it
    // sends. Proves the round-trip is symmetric: the GET output feeds the PUT input verbatim.
    private static object ReprojectEditable(JsonElement sink) => new
    {
        kind = sink.GetProperty("kind").GetString(),
        name = sink.GetProperty("name").GetString(),
        runState = sink.GetProperty("runState").GetString(),
        config = new System.Collections.Generic.Dictionary<string, object?>(),
    };

    // Serializes a minimal pipeline config carrying the edited editable sinks. The publish
    // path normalizes sinks[] through the codec; every other field is irrelevant to this test.
    private static string BuildConfigJson(object[] editableSinks) =>
        JsonSerializer.Serialize(new { sinks = editableSinks });
}
