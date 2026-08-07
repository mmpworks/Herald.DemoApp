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
using Herald.RestApi.Host;
using MMP.Herald.Levels;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Ingest;

/// <summary>
/// Regression cover for the DemoApp "empty live feed" data-plane drift (2026-06-03).
/// </summary>
/// <remarks>
/// <para>
/// <b>The bug.</b> The DI <see cref="ILogLevelRegistry"/> is resolved when
/// <c>LogEventSource</c> constructs — a hosted service registered BEFORE
/// <c>DemoSeedStartupApplier</c>. On that first resolve the tenant store is still empty,
/// so the registry factory hit its fallback. The OLD fallback was
/// <c>LogLevelRegistry.CreateDefault()</c>, whose keys are the LONG canonical forms
/// (information / warning / verbose) and which omits Fatal entirely.
/// </para>
/// <para>
/// But the live pipeline registers its levels through
/// <c>PipelineBootstrapToBuilder.NameToKey</c> — SHORT keys (info / warn / trace / fatal) —
/// and the http_json loopback sink emits those short keys as <c>level_key</c>. The loopback
/// re-parse (<c>LogEventJsonParser.GetByKeyOrNull</c>) ran against the long-key registry,
/// so every admitted event was silently dropped at the loopback boundary: the feed showed
/// nothing even though the pipeline drained the event. The side symptom was
/// <c>level_key:"fatal"</c> returning <c>malformed:1</c> at /api/logs/incoming because the
/// fallback registry had no Fatal level.
/// </para>
/// <para>
/// <b>The fix.</b> The boot-race fallback now seeds from the SAME seed constant the seeder
/// parses (<c>DemoSeeder.DefaultPipelineConfigJson</c>) instead of <c>CreateDefault()</c>,
/// keeping the DI registry's keys in lockstep with the pipeline's regardless of hosted-
/// service start order. A second guard makes the loopback parser fall back to the display
/// "level" name when "level_key" is present-but-unresolvable, so a future drift degrades
/// to a recoverable resolve rather than a silent drop.
/// </para>
/// <para>
/// <b>Why the old suite missed it.</b> Every prior ingest test used the LONG key
/// "information", which resolves in BOTH the seeded registry and the CreateDefault fallback,
/// and asserted only the <c>accepted</c> count — never that the event reached
/// /api/logs/recent. These tests use the SHORT keys the sink actually emits and assert the
/// end-to-end landing.
/// </para>
/// </remarks>
public sealed class LoopbackLevelRegistryRegressionTests
{
    private static readonly JsonSerializerOptions Json = HeraldJson.CreateOptions();

    private static FakeServerFactory CreateDemoFactory() =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            // No synthetic feed: the only events flowing are the ones the test injects.
            opts.Demo.EnableSyntheticLogFeed = false;
        });

    // The short keys the live pipeline registers (via NameToKey) and the http_json sink
    // emits as level_key. The DI registry MUST know all of these or the loopback drops them.
    private static readonly string[] PipelineEmittedKeys =
        { "fatal", "error", "warn", "info", "debug", "trace" };

    /// <summary>
    /// Root-cause pin: the DI level registry resolved out of the container carries the SHORT
    /// keys the pipeline emits — including <c>fatal</c> — not the long-key CreateDefault set.
    /// This fails pre-fix (the boot race froze the registry on CreateDefault) and passes post-
    /// fix (the constant-seeded fallback). Resolving the registry first is what reproduces the
    /// LogEventSource-before-seeder ordering the bug rode in on.
    /// </summary>
    [Fact]
    public async Task DiLevelRegistry_KnowsEveryKeyThePipelineEmits()
    {
        await using var factory = CreateDemoFactory();

        var registry = (ILogLevelRegistry)factory.Services.GetService(typeof(ILogLevelRegistry))!;

        registry.Should().NotBeNull("the fake server registers ILogLevelRegistry");
        foreach (var key in PipelineEmittedKeys)
        {
            registry!.GetByKeyOrNull(key).Should().NotBeNull(
                "the loopback parser resolves the http_json sink's level_key '{0}'; a registry " +
                "that does not know it silently drops every event at that level", key);
        }
    }

    /// <summary>
    /// End-to-end pin through the loopback boundary: an event whose <c>level_key</c> is the
    /// SHORT form the sink emits (<c>warn</c>) must reach /api/logs/recent. <c>accepted:1</c>
    /// alone is NOT sufficient — the assertion is that the SSE buffer actually received it.
    /// This is the exact path that was silently dropping every event before the fix.
    /// </summary>
    [Theory]
    [InlineData("warn")]
    [InlineData("info")]
    [InlineData("fatal")]
    public async Task SsePublish_ShortLevelKey_ReachesRecentFeed(string shortKey)
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var marker = $"REG-{shortKey}-{Guid.NewGuid():N}";
        var ndjson =
            $"{{\"level_key\":\"{shortKey}\",\"message\":\"{marker}\",\"message_template\":\"{marker}\"}}";

        var response = await client.PostAsync(
            "/api/logs/sse-publish",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("accepted").GetInt32().Should().Be(
            1, "the loopback parser must resolve the short level_key '{0}'", shortKey);

        var recent = await client.GetStringAsync("/api/logs/recent?count=200");
        recent.Should().Contain(
            marker,
            "an event POSTed to the loopback with short level_key '{0}' must land in the SSE " +
            "buffer the feed reads — accepted:1 without a recent landing is the silent-drop bug",
            shortKey);
    }

    /// <summary>
    /// Side-symptom pin: <c>level_key:"fatal"</c> at /api/logs/incoming is accepted, not
    /// counted malformed. Pre-fix the fallback registry had no Fatal level, so fatal ingest
    /// returned <c>malformed:1</c> while error/warning/info did not. Asserting fatal here locks
    /// the Fatal-level presence the constant-seeded fallback restores.
    /// </summary>
    [Fact]
    public async Task PostIncoming_FatalLevelKey_IsAcceptedNotMalformed()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var ndjson = "{\"level_key\":\"fatal\",\"message\":\"boom\",\"message_template\":\"boom\"}";
        var response = await client.PostAsync(
            "/api/logs/incoming",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("accepted").GetInt32().Should().Be(1, "fatal is a registered seed level");
        body.GetProperty("malformed").GetInt32().Should().Be(0);
    }

    /// <summary>
    /// Defense-in-depth pin: when <c>level_key</c> is present but the registry does not know it,
    /// the parser retries the lookup against the second "level" field before declaring the line
    /// malformed. Sends a nonsense <c>level_key</c> alongside a <c>level</c> that IS a registry
    /// key (the short form the seeded registry holds) and asserts the event still lands. This
    /// guards the silent-drop class: a future registry/pipeline key-form drift degrades to a
    /// recoverable second-field resolve instead of a vanished event.
    /// </summary>
    [Fact]
    public async Task SsePublish_UnresolvableKeyButResolvableLevelField_FallsBackAndLands()
    {
        await using var factory = CreateDemoFactory();
        using var client = factory.NewClient();

        var marker = $"FALLBACK-{Guid.NewGuid():N}";
        // level_key is a nonsense form no registry knows; "level" carries a value the registry
        // CAN resolve (the seeded registry's "warn" key). The parser must try the second field.
        var ndjson =
            $"{{\"level_key\":\"wrn_drifted\",\"level\":\"warn\",\"message\":\"{marker}\"," +
            $"\"message_template\":\"{marker}\"}}";

        var response = await client.PostAsync(
            "/api/logs/sse-publish",
            new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("accepted").GetInt32().Should().Be(
            1, "the parser falls back to the 'level' field when the key does not resolve");

        var recent = await client.GetStringAsync("/api/logs/recent?count=200");
        recent.Should().Contain(marker, "the second-field fallback keeps the event from vanishing");
    }
}
