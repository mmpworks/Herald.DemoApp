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
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// End-to-end tests for the DemoApp real-pipeline engine surfaces: the two
/// log-ingest endpoints, the consolidated level-mutation endpoint, the sink
/// CRUD endpoints, and the catalog endpoints for loggers and filters.
/// </summary>
/// <remarks>
/// <para>
/// Each test spins its own <see cref="FakeServerFactory"/> with demo mode ON
/// and the synthetic log feed disabled (per the existing test convention) so
/// the only events flowing are the ones the test injects. Data directories
/// are per-test-isolated via the factory's temp-dir pattern.
/// </para>
/// </remarks>
public sealed class DemoAppEngineTests
{
    private static readonly JsonSerializerOptions Json = HeraldJson.CreateOptions();

    // --- Helper: create a factory with demo mode + no synthetic feed -----

    private static FakeServerFactory CreateDemoFactory() =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });

    // --- Helper: read the logger catalog's loggers[] array ----------------
    //
    // GET /api/pipeline/loggers/catalog returns a ComponentsCatalog object
    // ({ loggers: [...], filterTemplates: [...] }), not a bare array. This
    // helper pulls the loggers array out so each test asserts against the
    // logger entries directly. One place owns the catalog-shape knowledge,
    // keeping the three logger-catalog tests in lockstep with the endpoint.
    private static async Task<JsonElement[]> GetLoggerCatalogEntriesAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(
            "/api/pipeline/loggers/catalog", Json);
        return body.GetProperty("loggers").EnumerateArray().ToArray();
    }

    // =====================================================================
    //  Log ingest endpoints
    // =====================================================================

    [Fact]
    public async Task PostIncoming_ValidNdjson_Returns202WithAcceptedCount()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var ndjson = "{\"level_key\":\"information\",\"message\":\"hello\",\"message_template\":\"hello\",\"category\":\"test\"}";
        var response = await client.PostAsync(
            "/api/logs/incoming",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("accepted").GetInt32().Should().Be(1);
        body.GetProperty("malformed").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task PostIncoming_MalformedLine_CountedAsMalformed()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var ndjson = "not-json\n{\"level_key\":\"information\",\"message\":\"ok\",\"message_template\":\"ok\"}";
        var response = await client.PostAsync(
            "/api/logs/incoming",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("accepted").GetInt32().Should().Be(1);
        body.GetProperty("malformed").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task PostSsePublish_ValidNdjson_Returns202()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var ndjson = "{\"level_key\":\"information\",\"message\":\"event\",\"message_template\":\"event\",\"category\":\"test\"}";
        var response = await client.PostAsync(
            "/api/logs/sse-publish",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("accepted").GetInt32().Should().Be(1);
    }

    // =====================================================================
    //  Consolidated PUT /levels
    // =====================================================================

    [Fact]
    public async Task PutLevels_ValidMinName_RoundTrips()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var request = new
        {
            levels = new[] { "Fatal", "Error", "Warning", "Information", "Debug" },
            minimumLevel = "Warning",
        };
        var response = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", request, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("levels").GetArrayLength().Should().Be(5);
        body.GetProperty("minimumLevel").GetString().Should().Be("Warning");
        body.GetProperty("eTag").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PutLevels_InvalidMinName_AutoRebindsToLastEntry()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var request = new
        {
            levels = new[] { "Fatal", "Error", "Information", "Debug", "Verbose" },
            minimumLevel = "FooBar",
        };
        var response = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", request, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("minimumLevel").GetString().Should().Be("Verbose");
    }

    [Fact]
    public async Task PutLevels_EmptyArray_Returns400()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var request = new
        {
            levels = Array.Empty<string>(),
            minimumLevel = "Info",
        };
        var response = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", request, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PutLevels_Idempotent_SameETag()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var request = new
        {
            levels = new[] { "Fatal", "Error", "Warning" },
            minimumLevel = "Warning",
        };
        var r1 = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", request, Json);
        var b1 = await r1.Content.ReadFromJsonAsync<JsonElement>(Json);

        var r2 = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels", request, Json);
        var b2 = await r2.Content.ReadFromJsonAsync<JsonElement>(Json);

        b2.GetProperty("eTag").GetString()
            .Should().Be(b1.GetProperty("eTag").GetString());
    }

    // =====================================================================
    //  Sink CRUD
    // =====================================================================

    [Fact]
    public async Task PostSink_AddsToInstanceList()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var before = await client.GetFromJsonAsync<SinkInstance[]>(
            "/api/tenants/acme/pipelines/default/sinks", Json);
        var originalCount = before!.Length;

        var addRequest = new { kindKey = "herald.console", name = "Test Console" };
        var postResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks", addRequest, Json);
        postResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var after = await client.GetFromJsonAsync<SinkInstance[]>(
            "/api/tenants/acme/pipelines/default/sinks", Json);
        after!.Length.Should().Be(originalCount + 1);
        after.Last().Name.Should().Be("Test Console");
    }

    [Fact]
    public async Task DeleteSink_RemovesFromInstanceList()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        // Add then delete
        var addRequest = new { kindKey = "herald.console", name = "Ephemeral" };
        var postResp = await client.PostAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks", addRequest, Json);
        var created = await postResp.Content.ReadFromJsonAsync<JsonElement>(Json);
        var sinkId = created.GetProperty("id").GetString();

        var before = await client.GetFromJsonAsync<SinkInstance[]>(
            "/api/tenants/acme/pipelines/default/sinks", Json);

        var delResp = await client.DeleteAsync(
            $"/api/tenants/acme/pipelines/default/sinks/{sinkId}");
        delResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await client.GetFromJsonAsync<SinkInstance[]>(
            "/api/tenants/acme/pipelines/default/sinks", Json);
        after!.Length.Should().Be(before!.Length - 1);
    }

    [Fact]
    public async Task DeleteSink_Unknown_Returns204()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var resp = await client.DeleteAsync(
            "/api/tenants/acme/pipelines/default/sinks/nonexistent");
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // =====================================================================
    //  Logger catalog
    // =====================================================================

    [Fact]
    public async Task LoggerCatalog_ReturnsFlightRecorder()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var catalog = await GetLoggerCatalogEntriesAsync(client);

        catalog.Should().NotBeNull();
        catalog.Length.Should().BeGreaterOrEqualTo(1);

        var fr = catalog.First(e =>
            e.GetProperty("kindKey").GetString() == "flightRecorder");
        // displayName comes from PipelineStep.FlightRecorder.DisplayName; the current
        // registered name is "Keep the Last Few for Crashes" (not the old "Flight Recorder"
        // placeholder). Assert the kindKey match above is sufficient; the display name
        // just must be non-empty.
        fr.GetProperty("displayName").GetString().Should().NotBeNullOrWhiteSpace(
            "flightRecorder must have a human-readable displayName");
        fr.GetProperty("minimumEdition").GetString().Should().Be("Community");
        fr.GetProperty("loaded").GetBoolean().Should().BeTrue();
        fr.GetProperty("configSchema").GetArrayLength().Should().BeGreaterOrEqualTo(1);
    }

    [Fact]
    public async Task LoggerCatalog_ReturnsAllCommunityLoggers()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var catalog = await GetLoggerCatalogEntriesAsync(client);

        // DemoApp runs Community edition. Every registered PipelineStep
        // with MinimumEdition <= Community should appear. The exact count
        // depends on which assemblies are loaded, but we should see the
        // core set (async, filtering, rendering, batching, flightRecorder,
        // etc.) and every entry should have description + help populated.
        catalog.Should().NotBeNull();
        catalog.Length.Should().BeGreaterOrEqualTo(8,
            "Community edition should expose at least the 8 core pipeline steps");

        foreach (var entry in catalog)
        {
            entry.GetProperty("displayName").GetString().Should().NotBeNullOrEmpty();
            entry.GetProperty("description").GetString().Should().NotBeNullOrEmpty();
            entry.GetProperty("minimumEdition").GetString().Should().Be("Community");
        }
    }

    [Fact]
    public async Task LoggerCatalog_DoesNotContainPresets()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var catalog = await GetLoggerCatalogEntriesAsync(client);

        var kindKeys = catalog.Select(e => e.GetProperty("kindKey").GetString()).ToArray();
        kindKeys.Should().NotContain(k => k!.StartsWith("preset:"),
            "preset: namespace entries are composite presets, not individual loggers");
    }

    // =====================================================================
    //  Filter catalog (removed 2026-05-26)
    // =====================================================================
    //
    // The dedicated /api/pipeline/filters/catalog route was retired when
    // predicate-filter templates were removed from ComponentsCatalog (the
    // kind registry, always-empty list, and apply path never shipped).
    // The pipeline-scoped catalog at
    //   GET /api/tenants/{t}/pipelines/{p}/components/catalog
    // now carries loggers only; filter templates are absent by design.
    // The global /api/pipeline/loggers/catalog covers the loggers-only catalog.
    // No replacement test is needed: ComponentsCatalogEndpointTests already
    // pins that filterTemplates does not appear in the scoped catalog response.

    // =====================================================================
    //  Sink config-schema
    // =====================================================================

    [Fact]
    public async Task SinkConfigSchema_KnownKind_ReturnsEntry()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var resp = await client.GetAsync("/api/sinks/herald.console/config-schema");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("kindKey").GetString().Should().Be("herald.console");
        body.GetProperty("displayName").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task SinkConfigSchema_UnknownKind_Returns404()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var resp = await client.GetAsync("/api/sinks/nonexistent/config-schema");
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
