using System.IO;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Storage;

/// <summary>
/// Pins the sink run-state round-trip through publish. A PUT that sets a sink's
/// run-state to disabled must reach the persisted bootstrap as <c>enabled: false</c>;
/// re-enabling must restore <c>enabled: true</c>. The bootstrap sink entry shape is
/// <c>{ kind, name, enabled, config }</c> — the <c>enabled</c> boolean is the contract
/// that carries Live/Disabled from the SPA toggle to the live pipeline.
/// </summary>
public sealed class SinkRunStatePersistenceTests
{
    private record UpdateSinkBody(string? RunState = null, string? Name = null);

    [Fact]
    public async Task SeededBootstrap_HasConsoleAndLiveFeedEnabled()
    {
        // Bug A: the seeded sinks must start live. The persister writes the seed
        // bootstrap on first boot; console + live-feed must read enabled:true so the
        // out-of-box demo flows data through both (the live view depends on live-feed).
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Touch a mutation so the persister flushes the seed bootstrap to disk.
        await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks/console",
            new UpdateSinkBody(RunState: "live"));

        var sinks = ReadPersistedSinks(factory);

        SinkEnabled(sinks, "console").Should().BeTrue("console must seed live");
        SinkEnabled(sinks, "live-feed").Should().BeTrue("live-feed must seed live or the live view goes dark");
    }

    [Fact]
    public async Task DisableSink_PersistsEnabledFalse_OthersStayEnabled()
    {
        // Bug B: toggling Disabled in the SPA must reach the persisted bootstrap. The
        // 2-sink seed (console + live-feed) no longer includes app-log — use live-feed,
        // which IS seeded and starts live. Disabling it must persist enabled:false while
        // console stays enabled:true.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks/live-feed",
            new UpdateSinkBody(RunState: "disabled"));
        response.IsSuccessStatusCode.Should().BeTrue();

        var sinks = ReadPersistedSinks(factory);
        SinkEnabled(sinks, "live-feed").Should().BeFalse("the disable must persist");
        SinkEnabled(sinks, "console").Should().BeTrue("only the toggled sink changes");
    }

    [Fact]
    public async Task ReEnableSink_PersistsEnabledTrue()
    {
        // Bug B continued: disable then re-enable must round-trip back to enabled:true.
        // Uses live-feed (seeded and starts live) instead of the now-removed app-log.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks/live-feed",
            new UpdateSinkBody(RunState: "disabled"));
        SinkEnabled(ReadPersistedSinks(factory), "live-feed").Should().BeFalse("disable lands first");

        var reEnable = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks/live-feed",
            new UpdateSinkBody(RunState: "live"));
        reEnable.IsSuccessStatusCode.Should().BeTrue();

        SinkEnabled(ReadPersistedSinks(factory), "live-feed").Should().BeTrue("re-enable must persist");
    }

    [Fact]
    public async Task DisablingLiveFeed_PersistsEnabledFalse_ButSeedStartedLive()
    {
        // The operator may disable live-feed — that's their choice and it persists.
        // The guard is that the SEED starts it live (covered by SeededBootstrap test),
        // so the out-of-box demo always works; only a deliberate operator action takes
        // the live view dark.
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var response = await client.PutAsJsonAsync(
            "/api/tenants/acme/pipelines/default/sinks/live-feed",
            new UpdateSinkBody(RunState: "disabled"));
        response.IsSuccessStatusCode.Should().BeTrue();

        SinkEnabled(ReadPersistedSinks(factory), "live-feed").Should().BeFalse(
            "a deliberate operator disable persists");
    }

    // --- Helpers ---------------------------------------------------------

    private static JsonElement ReadPersistedSinks(FakeServerFactory factory)
    {
        var path = Path.Combine(factory.DataRoot, "pipelines", "acme", "default.json");
        File.Exists(path).Should().BeTrue("the persister wrote a file after the mutation");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("config").GetProperty("sinks").Clone();
    }

    private static bool SinkEnabled(JsonElement sinks, string name)
    {
        var entry = sinks.EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);
        return entry.GetProperty("enabled").GetBoolean();
    }
}
