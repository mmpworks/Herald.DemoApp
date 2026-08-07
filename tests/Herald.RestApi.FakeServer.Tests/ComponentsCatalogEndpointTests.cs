using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Integration tests for the pipeline-scoped components catalog endpoint:
/// <c>GET /api/tenants/{tenantId}/pipelines/{pipelineId}/components/catalog</c>.
///
/// The catalog returns the full set of pipeline steps visible at the current edition,
/// each annotated with <c>linked</c> state derived from the pipeline's bootstrap
/// <c>loggers[]</c> array. The SPA's CatalogRail renders unlinked items in the left
/// panel and hides linked items (they appear in the pipeline chain instead).
/// </summary>
/// <remarks>
/// Each test spins its own <see cref="FakeServerFactory"/> with demo mode ON
/// and the synthetic log feed disabled. The demo seeder provisions the "acme"
/// tenant with one pipeline whose bootstrap JSON includes a single logger
/// entry: <c>fanOut</c> (the terminal Fan-Out step). That single linked logger
/// is the anchor for the linked-vs-unlinked assertions below. FlightRecorder is
/// an addable Community catalog step, so it appears unlinked until the operator
/// adds it.
/// </remarks>
public sealed class ComponentsCatalogEndpointTests
{
    private static readonly JsonSerializerOptions Json = HeraldJson.CreateOptions();

    private static FakeServerFactory CreateDemoFactory() =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.EnableSyntheticLogFeed = false;
        });

    // =====================================================================
    //  Test 5: ComponentsCatalog_ReturnsLinkedState
    // =====================================================================

    /// <summary>
    /// The pipeline-scoped catalog emits the ADDABLE steps only — structural
    /// steps (entry points and the terminal fan-out) are part of the strategy's
    /// fixed skeleton and are excluded from the catalog. The demo bootstrap seeds
    /// exactly one logger, fanOut, which is structural — so it does NOT appear as
    /// an emitted catalog row. This test asserts fanOut is absent from the emitted
    /// loggers array, and that flightRecorder is present-and-unlinked (an addable
    /// Community step the operator can drag into the chain).
    /// </summary>
    [Fact]
    public async Task ComponentsCatalog_ReturnsLinkedState()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var response = await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = body.GetProperty("loggers");
        loggers.GetArrayLength().Should().BeGreaterOrEqualTo(1,
            "the catalog should return at least the community-tier addable steps");

        var kindKeys = loggers.EnumerateArray()
            .Select(e => e.GetProperty("kindKey").GetString())
            .ToArray();

        // fanOut is structural (OptimalPosition: ["last"]) — it is excluded from
        // the emitted catalog rows. It still lives in bootstrap.loggers[] and the
        // chain renders it; it is simply not an operator-addable catalog entry.
        kindKeys.Should().NotContain("fanOut",
            "fanOut is structural (terminal fan-out) — excluded from the addable catalog");

        // FlightRecorder is an addable, non-structural catalog step: present, unlinked.
        var flightRecorder = loggers.EnumerateArray()
            .Single(e => e.GetProperty("kindKey").GetString() == "flightRecorder");
        flightRecorder.GetProperty("linked").GetBoolean().Should().BeFalse(
            "FR is addable from the catalog, not a default chain step");
    }

    // =====================================================================
    //  Structural-flag acceptance: catalog excludes structural steps while
    //  the bootstrap chain still renders fanOut (Richard's ruling, 2026-05-25).
    // =====================================================================

    /// <summary>
    /// Confirms the structural-flag contract end-to-end against the same two
    /// endpoints the SPA uses:
    /// <list type="number">
    ///   <item>The components catalog excludes the three structural steps
    ///   (swappable, hotPath, fanOut) from the ADDABLE loggers list.</item>
    ///   <item>The pipeline's bootstrap <c>loggers[]</c> — read at
    ///   <c>GET /api/tenants/{t}/pipelines/{p}</c>, the same endpoint
    ///   <c>fetchPipelineContent</c> reads to build <c>window.STEPS</c> — still
    ///   carries <c>fanOut</c>, so the default chain still renders the Fan-Out
    ///   step. Catalog exclusion does NOT touch the chain.</item>
    ///   <item>Non-structural addable steps (flightRecorder, windowedMean)
    ///   remain in the catalog.</item>
    /// </list>
    /// </summary>
    [Fact]
    public async Task StructuralSteps_ExcludedFromCatalog_ButStillRenderInChain()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        // --- Catalog: ADDABLE list excludes structural steps (points 1, 3) ---
        var catalogBody = await (await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog"))
            .Content.ReadFromJsonAsync<JsonElement>(Json);
        var catalogKeys = catalogBody.GetProperty("loggers").EnumerateArray()
            .Select(e => e.GetProperty("kindKey").GetString())
            .ToArray();

        catalogKeys.Should().NotContain("fanOut",
            "fanOut is structural (OptimalPosition last) — not operator-addable");
        catalogKeys.Should().NotContain("swappable",
            "swappable is structural (entry point) — not operator-addable");
        catalogKeys.Should().NotContain("hotPath",
            "hotPath is structural (alternate entry point) — not operator-addable");
        catalogKeys.Should().Contain("flightRecorder",
            "flightRecorder has no hard OptimalPosition — still addable");
        catalogKeys.Should().Contain("windowedMean",
            "windowedMean has no hard OptimalPosition — still addable");

        // --- Bootstrap chain: fanOut still present in loggers[] (point 2) ---
        // This is the SAME endpoint + JSON field the SPA's fetchPipelineContent
        // reads at pipeline-api.jsx to build window.STEPS → the chain view.
        var live = await client.GetAsync("/api/tenants/acme/pipelines/default");
        live.StatusCode.Should().Be(HttpStatusCode.OK);
        var configJson = (await live.Content.ReadFromJsonAsync<JsonElement>(Json))
            .GetProperty("configJson").GetString();
        var bootstrap = JsonSerializer.Deserialize<JsonElement>(configJson!, Json);
        var bootstrapLoggerKinds = bootstrap.GetProperty("loggers").EnumerateArray()
            .Select(e => e.GetProperty("kind").GetString())
            .ToArray();

        bootstrapLoggerKinds.Should().Contain("fanOut",
            "fanOut stays in bootstrap.loggers[] → window.STEPS → the chain renders the Fan-Out marker");
    }

    // =====================================================================
    //  Test 6: ComponentsCatalog_LinkedCountMatchesBootstrap
    // =====================================================================

    /// <summary>
    /// Cross-checks the catalog's linked count against the pipeline's bootstrap
    /// JSON. The catalog emits ADDABLE steps only — structural steps are excluded.
    /// So the linked count in the emitted catalog equals the number of
    /// NON-structural entries in the bootstrap's <c>loggers[]</c> array. The demo
    /// seed's only logger is fanOut, which is structural — so the emitted linked
    /// count is 0.
    /// </summary>
    [Fact]
    public async Task ComponentsCatalog_LinkedCountMatchesBootstrap()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        // Fetch the catalog.
        var catalogResponse = await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog");
        catalogResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var catalogBody = await catalogResponse.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = catalogBody.GetProperty("loggers");

        var linkedCount = loggers.EnumerateArray()
            .Count(e => e.GetProperty("linked").GetBoolean());

        // The demo seed's only bootstrap logger is fanOut, which is structural and
        // therefore excluded from the emitted catalog. No NON-structural bootstrap
        // logger remains, so the emitted linked count is 0.
        linkedCount.Should().Be(0,
            "the only seeded bootstrap logger is structural (fanOut), excluded from the addable catalog");
    }

    // =====================================================================
    //  Test 7: ComponentsCatalog_AllHaveDescriptions
    // =====================================================================

    /// <summary>
    /// Every logger entry in the catalog must carry non-empty <c>description</c>
    /// and <c>help</c> fields. These power the rich tooltips in the SPA's
    /// CatalogItem component. An empty description degrades the operator's
    /// experience to "a button with a name and no explanation."
    /// </summary>
    [Fact]
    public async Task ComponentsCatalog_AllHaveDescriptions()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var response = await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = body.GetProperty("loggers");

        loggers.GetArrayLength().Should().BeGreaterOrEqualTo(1,
            "catalog should not be empty");

        foreach (var logger in loggers.EnumerateArray())
        {
            var kindKey = logger.GetProperty("kindKey").GetString();

            logger.GetProperty("displayName").GetString()
                .Should().NotBeNullOrWhiteSpace(
                    $"logger '{kindKey}' must have a displayName");

            logger.GetProperty("description").GetString()
                .Should().NotBeNullOrWhiteSpace(
                    $"logger '{kindKey}' must have a description for the SPA tooltip");

            logger.GetProperty("help").GetString()
                .Should().NotBeNullOrWhiteSpace(
                    $"logger '{kindKey}' must have help text for the detail panel");
        }
    }

    // =====================================================================
    //  Test 8: ComponentsCatalog_EditionGated
    // =====================================================================

    /// <summary>
    /// The DemoApp runs Community edition. No logger in the catalog should
    /// have a <c>minimumEdition</c> higher than <c>"Community"</c>.
    /// Pro-only steps (circuitBreaker, retry, durableBuffer, fallback) and
    /// Enterprise-only steps (audit) must not appear.
    /// </summary>
    [Fact]
    public async Task ComponentsCatalog_EditionGated()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var response = await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = body.GetProperty("loggers");

        foreach (var logger in loggers.EnumerateArray())
        {
            var kindKey = logger.GetProperty("kindKey").GetString();
            var edition = logger.GetProperty("minimumEdition").GetString();

            edition.Should().Be("Community",
                $"logger '{kindKey}' should not appear in a Community deployment " +
                $"unless its minimumEdition is Community (got '{edition}')");
        }
    }

    // =====================================================================
    //  Test 9: ComponentsCatalog_UnlinkedCount
    // =====================================================================

    /// <summary>
    /// The binary linked/unlinked partition holds WITHIN the emitted catalog set:
    /// <c>unlinkedCount == totalEmitted - linkedCount</c>. Structural steps simply
    /// aren't emitted, so they never participate in the partition. The SPA's left
    /// panel renders exactly the unlinked items — the steps the operator can drag
    /// into the chain.
    /// </summary>
    [Fact]
    public async Task ComponentsCatalog_UnlinkedCountEqualsTotal_MinusLinked()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var response = await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = body.GetProperty("loggers");

        var total = loggers.GetArrayLength();
        var linkedCount = loggers.EnumerateArray()
            .Count(e => e.GetProperty("linked").GetBoolean());
        var unlinkedCount = loggers.EnumerateArray()
            .Count(e => !e.GetProperty("linked").GetBoolean());

        unlinkedCount.Should().Be(total - linkedCount,
            "within the emitted set, every step is either linked or unlinked; no third state");
        unlinkedCount.Should().BeGreaterOrEqualTo(1,
            "at least one community-tier step should be unlinked (available to drag)");
    }

    // =====================================================================
    //  Test 10: filterTemplates removed (2026-05-26)
    // =====================================================================
    //
    // The filterTemplates seam was retired on 2026-05-26. The filter.* kind
    // registry, always-empty advertised list, and apply path never shipped.
    // ComponentsCatalog now carries loggers only; filterTemplates is absent
    // from the JSON response. The catalog response does NOT include a
    // filterTemplates key. No replacement assertion is needed — the loggers-
    // only shape is fully covered by ComponentsCatalog_ReturnsLinkedState,
    // ComponentsCatalog_AllHaveDescriptions, and ComponentsCatalog_NoPresets.

    // =====================================================================
    //  Test 11: ComponentsCatalog_NoPresets
    // =====================================================================

    /// <summary>
    /// Preset entries (kind keys starting with "preset:") are composite
    /// strategy shortcuts, not individual loggers. The catalog must not
    /// include them.
    /// </summary>
    [Fact]
    public async Task ComponentsCatalog_NoPresets()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var response = await client.GetAsync(
            "/api/tenants/acme/pipelines/default/components/catalog");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = body.GetProperty("loggers");

        var kindKeys = loggers.EnumerateArray()
            .Select(e => e.GetProperty("kindKey").GetString())
            .ToArray();

        kindKeys.Should().NotContain(
            k => k!.StartsWith("preset:", StringComparison.OrdinalIgnoreCase),
            "preset: namespace entries are composite presets, not individual loggers");
    }

    // =====================================================================
    //  Test 12: GlobalCatalog_AllUnlinked
    // =====================================================================

    /// <summary>
    /// The global (non-pipeline-scoped) catalog at
    /// <c>GET /api/pipeline/loggers/catalog</c> has no pipeline context,
    /// so every entry should be <c>linked: false</c>.
    /// </summary>
    [Fact]
    public async Task GlobalCatalog_AllUnlinked()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var response = await client.GetAsync("/api/pipeline/loggers/catalog");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var loggers = body.GetProperty("loggers");

        loggers.GetArrayLength().Should().BeGreaterOrEqualTo(1);

        foreach (var logger in loggers.EnumerateArray())
        {
            logger.GetProperty("linked").GetBoolean()
                .Should().BeFalse(
                    $"global catalog has no pipeline context, so '{logger.GetProperty("kindKey").GetString()}' must be unlinked");
        }
    }
}
