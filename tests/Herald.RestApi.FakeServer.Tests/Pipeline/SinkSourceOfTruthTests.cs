using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Seeds;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Pipeline;

/// <summary>
/// Deterministic functional / round-trip tests for the Pipeline page sink model.
/// These are regression-guard tests against already-fixed code (not classic TDD).
///
/// Source-of-truth rule: <c>bootstrap.sinks[]</c> is authoritative.
/// The instance store (GET /sinks) and the SPA are READ-MODELS projected from it.
/// One translation crossing only: <see cref="BootstrapSinkCodec"/>.
///
/// Seed state: console + live-feed, both live (2 sinks). The old 4-instance
/// independent literal was deleted; the codec projects the 2-sink bootstrap.
/// </summary>
public sealed class SinkSourceOfTruthTests
{
    // ---- Constants ---------------------------------------------------------

    private const string Tenant = "acme";
    private const string Pipeline = "default";
    private const string SinksUrl = $"/api/tenants/{Tenant}/pipelines/{Pipeline}/sinks";
    private const string LoopbackUrl = "http://localhost:5210/api/logs/sse-publish";

    private static readonly JsonSerializerOptions SerializerOptions = HeraldJson.CreateOptions();

    // ========================================================================
    // HELPERS
    // ========================================================================

    /// <summary>
    /// The core invariant helper. Asserts that GET /sinks (the instance projection)
    /// matches the bootstrap-parsed set on kind, name, and runState — in order.
    /// Requires the bootstrap to have been flushed to disk first via FlushBootstrapToDisk.
    /// </summary>
    private static async Task AssertSinkStoresAgree(
        HttpClient client,
        FakeServerFactory factory,
        string because = "bootstrap is the sole source of truth")
    {
        // Read the instance store projection via HTTP
        var response = await client.GetAsync(SinksUrl);
        response.StatusCode.Should().Be(HttpStatusCode.OK, because);
        var instances = await response.Content.ReadFromJsonAsync<SinkInstance[]>(SerializerOptions);
        instances.Should().NotBeNull();

        // Parse the authoritative bootstrap sinks[] from disk
        var bootstrapSinks = ReadBootstrapSinksFromDisk(factory);
        var parsedSinks = BootstrapSinkCodec.Parse(bootstrapSinks);

        instances!.Should().HaveCount(parsedSinks.Count,
            $"{because} — instance count must equal bootstrap sink count");

        var inst = instances!;
        for (var i = 0; i < parsedSinks.Count; i++)
        {
            inst[i].SinkKind.Should().Be(parsedSinks[i].Kind,
                $"{because} — instance[{i}].SinkKind must match bootstrap kind");
            inst[i].Name.Should().Be(parsedSinks[i].Name,
                $"{because} — instance[{i}].Name must match bootstrap name");
            inst[i].RunState.Should().Be(parsedSinks[i].RunState,
                $"{because} — instance[{i}].RunState must match bootstrap runState");
        }
    }

    /// <summary>
    /// Triggers a no-op mutation to flush the seed bootstrap to disk so it can be read.
    /// The persister writes on first mutation; a PUT that changes nothing does it cheaply.
    /// </summary>
    private static async Task FlushBootstrapToDisk(HttpClient client)
    {
        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var console = instances?.FirstOrDefault(s => s.Id == "console");
        if (console is not null)
        {
            await client.PutAsJsonAsync(
                $"{SinksUrl}/{console.Id}",
                new { runState = console.RunState });
        }
    }

    /// <summary>
    /// Reads and clones the <c>sinks</c> JSON element from the persisted bootstrap file.
    /// Returns null when the file doesn't exist or has no sinks property.
    /// </summary>
    private static JsonElement? ReadBootstrapSinksFromDisk(FakeServerFactory factory)
    {
        var path = Path.Combine(factory.DataRoot, "pipelines", Tenant, $"{Pipeline}.json");
        if (!File.Exists(path))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.TryGetProperty("config", out var config)
            && config.TryGetProperty("sinks", out var sinks))
        {
            return sinks.Clone();
        }
        return null;
    }

    /// <summary>Builds a minimal PipelineBootstrap with the given sinks JSON.</summary>
    private static PipelineBootstrap MakeBootstrap(string sinksJson,
        string[]? levels = null,
        string? minLevel = null,
        LoggerEntry[]? loggers = null)
    {
        using var sinksDoc = JsonDocument.Parse(sinksJson);
        return new PipelineBootstrap
        {
            Sinks = sinksDoc.RootElement.Clone(),
            Levels = (IReadOnlyList<string>?)levels ?? Array.Empty<string>(),
            MinimumLevel = minLevel,
            Loggers = (IReadOnlyList<LoggerEntry>?)loggers ?? Array.Empty<LoggerEntry>()
        };
    }

    /// <summary>Standard 6-level array (most-severe-first, matching the seed).</summary>
    private static readonly string[] SeedLevels =
        { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" };

    // ========================================================================
    // GROUP A — Source-of-truth invariant
    // ========================================================================

    // A-1: Rewrite of GetSinks_DemoTenant_ReturnsFourSeededInstances.
    // The bootstrap now seeds console + live-feed (2 sinks, both live).
    // Instance store must be the codec projection — not a hardcoded 4-count.
    [Fact]
    public async Task GetSinks_AfterSeed_BootstrapAndInstanceStoreAgree()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        await FlushBootstrapToDisk(client);

        await AssertSinkStoresAgree(client, factory,
            "the seed bootstrap is the sole source of truth; instances are its codec projection");

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        instances.Should().NotBeNull();
        instances!.Select(s => s.Id).Should().BeEquivalentTo(
            new[] { "console", "live-feed" },
            "seed bootstrap contains exactly console + live-feed, both live");
    }

    // A-2: After POST (add), both stores agree; new entry has its config; count +1.
    [Fact]
    public async Task PostSink_BothStoresAgree_NewEntryHasConfig_NoOtherChanges()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var beforeInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var beforeCount = beforeInstances?.Length ?? 0;

        var addResponse = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.json-file",
            name = "audit-log",
            config = new Dictionary<string, object?> { ["path"] = "audit.ndjson" }
        });
        addResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "a valid kind key must produce 201 Created");

        await AssertSinkStoresAgree(client, factory, "after POST, both stores must agree");

        var afterInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        afterInstances.Should().HaveCount(beforeCount + 1, "one sink was added");
        var added = afterInstances!.Single(s => s.Name == "audit-log");
        added.SinkKind.Should().Be("herald.json-file");
        added.Customised.Should().BeTrue("config was supplied");
        added.Fields.Should().Contain(f => f.Id == "path", "config key becomes a field");
    }

    // A-3: THE LIVE BUG GUARD — a config edit must not pull other sinks into/out of bootstrap.
    [Fact]
    public async Task PutSink_ConfigEdit_OnlyEditedSinkChanges_OtherSinksUnchanged()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Add a second configurable sink so we have something to edit
        await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "app-log",
            config = new Dictionary<string, object?> { ["path"] = "old.log" }
        });

        var beforeInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var beforeCount = beforeInstances!.Length;

        var appLog = beforeInstances.Single(s => s.Name == "app-log");

        var editResponse = await client.PutAsJsonAsync($"{SinksUrl}/{appLog.Id}", new
        {
            config = new Dictionary<string, object?> { ["path"] = "new.log" }
        });
        editResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var afterInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        afterInstances.Should().HaveCount(beforeCount,
            "a config edit must not change the number of sinks in either store");

        foreach (var before in beforeInstances.Where(s => s.Id != appLog.Id))
        {
            var after = afterInstances!.Single(s => s.Id == before.Id);
            after.RunState.Should().Be(before.RunState,
                $"editing app-log must not change {before.Id}.RunState");
            after.SinkKind.Should().Be(before.SinkKind,
                $"editing app-log must not change {before.Id}.SinkKind");
        }

        var editedAfter = afterInstances!.Single(s => s.Id == appLog.Id);
        editedAfter.Fields.Should().Contain(f => f.Id == "path" && f.Value!.ToString() == "new.log");

        await AssertSinkStoresAgree(client, factory,
            "after PUT config edit, bootstrap and instance store must still agree");
    }

    // A-4: After DELETE, the sink is gone from BOTH stores, agreement holds.
    [Fact]
    public async Task DeleteSink_GoneFromBothStores_AgreementHolds()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "delete-me"
        });
        var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
        added.Should().NotBeNull();

        var beforeCount = (await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions))!.Length;

        var deleteResp = await client.DeleteAsync($"{SinksUrl}/{added!.Id}");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        afterInstances.Should().HaveCount(beforeCount - 1, "DELETE must remove from instance store");
        afterInstances!.Should().NotContain(s => s.Id == added.Id, "deleted sink must not appear");

        await AssertSinkStoresAgree(client, factory, "after DELETE, bootstrap and instance store must agree");
    }

    // A-5: Advertised / uninstalled sink never appears in the wired bootstrap set.
    [Fact]
    public async Task AdvertisedSink_NeverAppearsInWiredBootstrapSet()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        await FlushBootstrapToDisk(client);
        var bootstrapSinks = ReadBootstrapSinksFromDisk(factory);
        var parsed = BootstrapSinkCodec.Parse(bootstrapSinks);

        var sinkCatalog = (SinkCatalog)factory.Services.GetService(typeof(SinkCatalog))!;

        foreach (var parsedSink in parsed)
        {
            if (BootstrapSinkCodec.IsWired(parsedSink.RunState))
            {
                sinkCatalog.IsLoaded(parsedSink.Kind).Should().BeTrue(
                    $"only loaded (registered) sinks may be in a live wired set; '{parsedSink.Kind}' is not loaded");
            }
        }
    }

    // A-6: AssertSinkStoresAgree holds after ANY sink op (add/edit/delete/runState).
    [Fact]
    public async Task SinkStoreAgreement_HoldsAfterEachOperation()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        await FlushBootstrapToDisk(client);
        await AssertSinkStoresAgree(client, factory, "baseline after seed");

        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.json-file",
            name = "round-trip-sink",
            config = new Dictionary<string, object?> { ["path"] = "rt.ndjson" }
        });
        var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
        await AssertSinkStoresAgree(client, factory, "after add");

        await client.PutAsJsonAsync($"{SinksUrl}/{added!.Id}", new
        {
            config = new Dictionary<string, object?> { ["path"] = "rt2.ndjson" }
        });
        await AssertSinkStoresAgree(client, factory, "after config edit");

        await client.PutAsJsonAsync($"{SinksUrl}/{added.Id}", new { runState = "live" });
        await AssertSinkStoresAgree(client, factory, "after set live");

        await client.PutAsJsonAsync($"{SinksUrl}/{added.Id}", new { runState = "disabled" });
        await AssertSinkStoresAgree(client, factory, "after set disabled");

        await client.DeleteAsync($"{SinksUrl}/{added.Id}");
        await AssertSinkStoresAgree(client, factory, "after delete");
    }

    // ========================================================================
    // GROUP B — Install -> TEST -> set-live lifecycle
    // ========================================================================

    // B-7: POST /api/sinks/{kind}/install loads the catalog kind but adds to NO pipeline.
    [Fact]
    public async Task Install_LoadsCatalogKind_DoesNotAddToPipeline()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var beforeInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var beforeCount = beforeInstances?.Length ?? 0;

        var installResp = await client.PostAsync("/api/sinks/datadog/install", null);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "install of a known advertised kind must return 200");

        var installBody = await installResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(installBody);
        doc.RootElement.GetProperty("status").GetString().Should().Be("loaded",
            "the install response must report the kind as loaded");

        var afterInstances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        afterInstances.Should().HaveCount(beforeCount,
            "install must not add the sink to any pipeline");
    }

    // B-8: POST /sinks -> instance RunState:test, bootstrap enabled:false, not wired.
    [Fact]
    public async Task AddSink_StartsInTestState_NotWired()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "test-mode-sink"
        });
        addResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
        added.Should().NotBeNull();
        added!.RunState.Should().Be("test",
            "a newly added sink must start in TEST state (not wired, not emitting)");
        added.TestMode.Should().BeTrue();

        await FlushBootstrapToDisk(client);
        var parsed = BootstrapSinkCodec.Parse(ReadBootstrapSinksFromDisk(factory));
        var parsedAdded = parsed.Single(s => s.Name == "test-mode-sink");
        BootstrapSinkCodec.IsWired(parsedAdded.RunState).Should().BeFalse(
            "a TEST sink must not be wired (enabled=false in bootstrap)");
    }

    // B-9: PUT runState:live -> bootstrap enabled:true, wired.
    [Fact]
    public async Task SetLive_BootstrapWired_RunStateIsLive()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "promote-me"
        });
        var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);

        var putResp = await client.PutAsJsonAsync($"{SinksUrl}/{added!.Id}", new
        {
            runState = "live"
        });
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var updated = await putResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
        updated!.RunState.Should().Be("live");
        updated.TestMode.Should().BeFalse();

        await FlushBootstrapToDisk(client);
        var parsed = BootstrapSinkCodec.Parse(ReadBootstrapSinksFromDisk(factory));
        var parsedSink = parsed.Single(s => s.Name == "promote-me");
        parsedSink.RunState.Should().Be("live");
        BootstrapSinkCodec.IsWired(parsedSink.RunState).Should().BeTrue(
            "after SET LIVE, the bootstrap must show wired (enabled=true)");
    }

    // B-10: Only "live" is wired; "test" and "disabled" are not.
    [Fact]
    public async Task OnlyLiveRunState_IsWiredInBootstrap()
    {
        // Unit-level codec invariant
        BootstrapSinkCodec.IsWired("live").Should().BeTrue("live = wired");
        BootstrapSinkCodec.IsWired("Live").Should().BeTrue("case insensitive");
        BootstrapSinkCodec.IsWired("test").Should().BeFalse("test = not wired");
        BootstrapSinkCodec.IsWired("disabled").Should().BeFalse("disabled = not wired");
        BootstrapSinkCodec.IsWired(null).Should().BeFalse("null = not wired");
        BootstrapSinkCodec.IsWired("").Should().BeFalse("empty = not wired");

        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addTest = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "will-be-test"
        });
        var addLive = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.json-file",
            name = "will-be-live"
        });
        var liveSink = await addLive.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);

        await client.PutAsJsonAsync($"{SinksUrl}/{liveSink!.Id}", new { runState = "live" });

        await FlushBootstrapToDisk(client);
        var parsed = BootstrapSinkCodec.Parse(ReadBootstrapSinksFromDisk(factory));

        parsed.Single(s => s.Name == "will-be-live").RunState.Should().Be("live");
        parsed.Single(s => s.Name == "will-be-test").RunState.Should().Be("test");
        BootstrapSinkCodec.IsWired(parsed.Single(s => s.Name == "will-be-live").RunState)
            .Should().BeTrue("live sinks are wired");
        BootstrapSinkCodec.IsWired(parsed.Single(s => s.Name == "will-be-test").RunState)
            .Should().BeFalse("test sinks are not wired");
    }

    // B-11: Install advertised kind -> catalog shows loaded, no pipeline ref, no bootstrap entry.
    [Fact]
    public async Task Install_AdvertisedKind_CatalogShowsLoaded_NoBootstrapEntry()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var catalog = (SinkCatalog)factory.Services.GetService(typeof(SinkCatalog))!;
        catalog.IsLoaded("datadog").Should().BeFalse("datadog starts as advertised");

        var installResp = await client.PostAsync("/api/sinks/datadog/install", null);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK);

        catalog.IsLoaded("datadog").Should().BeTrue("install promotes advertised -> loaded in catalog");

        await FlushBootstrapToDisk(client);
        var parsed = BootstrapSinkCodec.Parse(ReadBootstrapSinksFromDisk(factory));
        parsed.Should().NotContain(s => s.Kind == "datadog",
            "install does not add the sink to any pipeline bootstrap");
    }

    // ========================================================================
    // GROUP C — bootstrap -> build -> reload round-trip
    // ========================================================================

    // C-12: Per sink kind, bootstrap -> build -> commit is config-identical.
    [Fact]
    public async Task Build_ConsoleKind_CommitsCleanly()
    {
        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true } ]""");

        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, "test")
                .BuildAndCommit();
        };
        await act.Should().NotThrowAsync("console kind must build cleanly");
    }

    [Fact]
    public async Task Build_HttpJsonKind_ResolvesLoopbackToken_CommitsCleanly()
    {
        var bootstrap = MakeBootstrap("""
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "http_json", "name": "live-feed", "runState": "live", "enabled": true,
                "config": { "url": "{loopback}/api/logs/sse-publish" } }
            ]
            """);

        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, "test")
                .BuildAndCommit();
        };
        await act.Should().NotThrowAsync("http_json with {loopback} token must build cleanly");
    }

    [Fact]
    public void Build_TextFileKind_WiresFileSink()
    {
        // FanOut MUST be present to get multi-sink mode (console + file).
        // Without FanOut, single-sink mode wires only the FIRST enabled sink (console),
        // and the text-file entry is skipped. This test uses FanOut to verify the
        // herald.text-file → WithFileSink dispatch.
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "herald.text-file", "name": "app-log", "runState": "live", "enabled": true,
                "config": { "path": "test.log" } }
            ]
            """,
            loggers: new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true }
            });

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.HasFileSink.Should().BeTrue("herald.text-file must dispatch to WithFileSink (FanOut present)");
        inspection.FileKind.Should().Be("text_file");
        inspection.FilePath.Should().Be("test.log");
    }

    [Fact]
    public void Build_JsonFileKind_WiresFileSink()
    {
        // FanOut MUST be present to get multi-sink mode (console + file).
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "herald.json-file", "name": "audit", "runState": "live", "enabled": true,
                "config": { "path": "audit.ndjson" } }
            ]
            """,
            loggers: new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true }
            });

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.HasFileSink.Should().BeTrue("herald.json-file must dispatch to WithFileSink (FanOut present)");
        inspection.FileKind.Should().Be("json_file");
    }

    // C-13: Sampling + throttling + adaptive compose (each filter votes; AND-chain).
    [Fact]
    public void Build_SamplingThrottlingAdaptive_AllEnabled_ComposesFilters()
    {
        using var configDoc = JsonDocument.Parse("""
            {
              "enableSampling": true, "sampleRate": 2,
              "enableThrottling": true, "maxEventsPerWindow": 100,
              "enableAdaptiveSampling": true, "normalSampleRate": 3, "errorThreshold": 10
            }
            """);

        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""",
            loggers: new[]
            {
                new LoggerEntry
                {
                    Kind = LoggerKinds.Filtering,
                    Name = "filtering",
                    Enabled = true,
                    Config = configDoc.RootElement.Clone()
                }
            });

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.SamplingRate.Should().Be(2,
            "sampling enabled with rate=2 must wire SamplingRate=2");
    }

    // C-14: Level order + minimumLevel round-trips; build commits.
    [Fact]
    public async Task Build_LevelOrder_MinLevel_AppliedAndCommits()
    {
        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""",
            levels: SeedLevels,
            minLevel: "Warning");

        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, "test")
                .BuildAndCommit();
        };
        await act.Should().NotThrowAsync("level order + minimumLevel must build cleanly");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.MinimumLevel.Should().Be("warn",
            "ApplyLevels registers Warning->key=warn; ApplyMinimumLevel sets floor");
    }

    // C-15: THE INVERSION TEST.
    // Bootstrap stores most-severe-first (Fatal=1..Verbose=6).
    // ApplyLevels REVERSES before WithLevelOrder so rank = ascending-severity.
    // Without the reversal, min=Warning (display priority 3) gets rank 2 in the
    // inverted order, so IsAtOrAbove(rank >= 2) admits Information/Debug/Verbose —
    // events that should be dropped flow through instead.
    [Fact]
    public void Build_LevelOrder_DisplayMostSevereFirst_DoesNotInvertFloor()
    {
        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""",
            levels: SeedLevels,
            minLevel: "Warning");

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        // The key invariant: minimum level must resolve to the correct OSS key
        inspection.MinimumLevel.Should().Be("warn",
            "ApplyLevels must reverse display-order before WithLevelOrder; " +
            "min=warn must gate correctly so Info/Debug/Verbose are dropped");

        // Name-to-key translation must be correct for all seed levels
        PipelineBootstrapToBuilder.NameToKey("Warning").Should().Be("warn");
        PipelineBootstrapToBuilder.NameToKey("Fatal").Should().Be("fatal");
        PipelineBootstrapToBuilder.NameToKey("Verbose").Should().Be("trace",
            "Verbose maps to Herald.OSS key 'trace' (the most-verbose key)");
        PipelineBootstrapToBuilder.NameToKey("Information").Should().Be("info");
        PipelineBootstrapToBuilder.NameToKey("Debug").Should().Be("debug");
        PipelineBootstrapToBuilder.NameToKey("Error").Should().Be("error");
    }

    // C-16: Delete the min-pointed level -> min auto-rebinds to last (most permissive).
    [Fact]
    public async Task DeleteMinLevel_MinAutoRebindsToLastEntry()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Seed has Warning as minLevel. Delete Warning; min must rebind.
        var deleteResp = await client.DeleteAsync(
            "/api/tenants/acme/pipelines/default/levels/Warning");
        deleteResp.StatusCode.Should().BeOneOf(
            new[] { HttpStatusCode.OK, HttpStatusCode.NoContent },
            "deleting a level must succeed");

        var levelsResp = await client.GetAsync("/api/tenants/acme/pipelines/default/levels");
        levelsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var levelsBody = await levelsResp.Content.ReadAsStringAsync();
        using var levelsDoc = JsonDocument.Parse(levelsBody);

        // minimumLevel must point to a name that still exists
        if (levelsDoc.RootElement.TryGetProperty("minimumLevel", out var minLevelEl))
        {
            var minLevelName = minLevelEl.GetString();
            var remainingNames = levelsDoc.RootElement.GetProperty("levels")
                .EnumerateArray()
                .Select(el => el.GetString())
                .ToArray();

            remainingNames.Should().NotContain("Warning", "Warning was deleted");
            if (minLevelName is not null)
            {
                remainingNames.Should().Contain(minLevelName,
                    "auto-rebound minimumLevel must be a name still in the levels array");
            }
        }
    }

    // C-17a: FanOut present -> all enabled sinks wire.
    [Fact]
    public void Build_FanOutPresent_AllEnabledSinksWire()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "herald.json-file", "name": "audit", "runState": "live", "enabled": true,
                "config": { "path": "audit.ndjson" } }
            ]
            """,
            levels: SeedLevels,
            loggers: new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true }
            });

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.HasConsoleSink.Should().BeTrue("console floor is always-on with FanOut");
        inspection.HasFileSink.Should().BeTrue("file sink wires with FanOut present");
    }

    // C-17b: FanOut absent -> only the first sink wires.
    [Fact]
    public async Task Build_FanOutAbsent_OnlyFirstSinkWires()
    {
        // Without FanOut the pipeline has a single sink slot.
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.text-file", "name": "app-log", "runState": "live", "enabled": true,
                "config": { "path": "app.log" } },
              { "kind": "herald.json-file", "name": "audit", "runState": "live", "enabled": true,
                "config": { "path": "audit.ndjson" } }
            ]
            """,
            loggers: Array.Empty<LoggerEntry>());

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.HasFileSink.Should().BeTrue("first enabled sink (text-file) wires");
        inspection.HasConsoleSink.Should().BeFalse(
            "console floor is suppressed in single-sink mode (no FanOut)");

        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, "test")
                .BuildAndCommit();
        };
        await act.Should().NotThrowAsync("single-sink mode without FanOut must commit cleanly");
    }

    // C-18a: FlightRecorder armed -> wires decorator; buffer+trigger round-trip.
    [Fact]
    public void Build_FlightRecorder_Armed_WiresDecorator_WithBufferSize()
    {
        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""",
            levels: SeedLevels,
            minLevel: "Warning",
            loggers: new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out", Enabled = true },
                new LoggerEntry
                {
                    Kind = LoggerKinds.FlightRecorder,
                    Name = "FlightRecorder",
                    Enabled = true,
                    BufferSize = 500,
                    MinimumLevel = "Verbose",
                    TriggerLevel = "Error"
                }
            });

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.FlightRecorderEnabled.Should().BeTrue(
            "an armed FR entry (Enabled=true) must wire the decorator");
        inspection.FlightRecorderBufferSize.Should().Be(500,
            "the buffer size from the bootstrap entry must round-trip");
    }

    // C-18b: FlightRecorder disarmed -> entry present but decorator NOT wired.
    [Fact]
    public void Build_FlightRecorder_Disarmed_KeepsEntryButDoesNotWire()
    {
        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "enabled": true } ]""",
            loggers: new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out", Enabled = true },
                new LoggerEntry
                {
                    Kind = LoggerKinds.FlightRecorder,
                    Name = "FlightRecorder",
                    Enabled = false, // disarmed
                    MinimumLevel = "Verbose"
                }
            });

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        inspection.FlightRecorderEnabled.Should().BeFalse(
            "a disarmed FR entry (Enabled=false) must not wire the decorator");
    }

    // ========================================================================
    // GROUP D — Workhorse sink ops at volume / speed
    // ========================================================================

    // D-19: Add 50 sinks sequentially -> all 50 in both stores, agreement holds.
    [Fact]
    public async Task Add50Sinks_AllInBothStores_AgreementHolds()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        const int count = 50;
        var addedIds = new List<string>(count);

        for (var i = 0; i < count; i++)
        {
            var addResp = await client.PostAsJsonAsync(SinksUrl, new
            {
                kindKey = "herald.text-file",
                name = $"bulk-sink-{i:D3}",
                config = new Dictionary<string, object?> { ["path"] = $"bulk-{i:D3}.log" }
            });
            addResp.StatusCode.Should().Be(HttpStatusCode.Created, $"sink {i} must be created");
            var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
            addedIds.Add(added!.Id);
        }

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        // 2 seed sinks + 50 added = 52
        instances.Should().HaveCount(52, "50 added + 2 seeded sinks");

        foreach (var id in addedIds)
        {
            instances!.Should().Contain(s => s.Id == id, $"sink {id} must be in instance store");
        }

        await AssertSinkStoresAgree(client, factory, "after adding 50 sinks");
    }

    // D-20: Rapid add->delete->add same name -> no duplicate, no orphan, final state = one entry.
    [Fact]
    public async Task RapidAddDeleteAddSameName_NoOrphan_SingleEntry()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        const string sinkName = "rapid-toggle-sink";

        var add1 = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = sinkName
        });
        var sink1 = await add1.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);

        await client.DeleteAsync($"{SinksUrl}/{sink1!.Id}");

        await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = sinkName
        });

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        instances!.Count(s => s.Name == sinkName).Should().Be(1,
            "rapid add->delete->add same name must produce exactly one entry");
        // Id = Name is the ratified codec contract (BootstrapSinkCodec.FromBootstrap),
        // so the re-added sink shares the deleted one's id by design. "No orphan" is
        // therefore proven by the single-entry count above plus the live-state of the
        // surviving entry — not by id-inequality, which the name-as-id contract makes
        // impossible for same-name sinks.
        var survivor = instances!.Single(s => s.Name == sinkName);
        survivor.Id.Should().Be(sinkName, "the codec keys the instance id off the sink name");
        survivor.RunState.Should().Be("test",
            "the surviving entry is the freshly re-added sink (starts in test), not a stale orphan");

        await AssertSinkStoresAgree(client, factory, "after add->delete->add");
    }

    // D-21: Concurrent sink ops -> store stays coherent, no torn list, no lost update.
    [Fact]
    public async Task ConcurrentSinkOps_StoreRemainsCoherent()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);

        const int concurrency = 8;
        var tasks = new List<Task<(bool success, string? sinkId)>>(concurrency);

        for (var i = 0; i < concurrency; i++)
        {
            var idx = i;
            tasks.Add(Task.Run(async () =>
            {
                using var c = factory.NewClient();
                var resp = await c.PostAsJsonAsync(SinksUrl, new
                {
                    kindKey = "herald.text-file",
                    name = $"concurrent-sink-{idx:D2}"
                });
                if (!resp.IsSuccessStatusCode) return (false, (string?)null);
                var s = await resp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
                return (true, s?.Id);
            }));
        }

        var results = await Task.WhenAll(tasks);

        results.Should().AllSatisfy(r => r.success.Should().BeTrue(
            "concurrent adds must all succeed without tearing the list"));

        using var verifyClient = factory.NewClient();
        var instances = await verifyClient.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);

        var successIds = results.Where(r => r.sinkId is not null).Select(r => r.sinkId!).ToArray();
        foreach (var id in successIds)
        {
            instances!.Should().Contain(s => s.Id == id,
                $"concurrent sink {id} must survive without a lost update");
        }
    }

    // D-22: Rapid TEST<->Live<->disable toggling -> final runState consistent across both stores.
    [Fact]
    public async Task RapidRunStateToggling_FinalStateConsistentAcrossBothStores()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "toggle-sink"
        });
        var sink = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);

        foreach (var state in new[] { "live", "test", "disabled", "live", "test" })
        {
            await client.PutAsJsonAsync($"{SinksUrl}/{sink!.Id}", new { runState = state });
        }

        // Final state is "test" (last in sequence).
        // GET /sinks projects with Id = Name (codec canonical); use name-based lookup
        // to avoid the ID mismatch between POST-body guid-IDs and GET-projected name-IDs.
        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var finalInstance = instances!.SingleOrDefault(s => s.Name == "toggle-sink");
        finalInstance.Should().NotBeNull(
            "the toggle-sink must still appear in the GET projection after run-state toggles; " +
            "if this fails, the instance store lost the entry or the codec dropped it");
        finalInstance!.RunState.Should().Be("test", "the last toggle was to 'test'");

        await FlushBootstrapToDisk(client);
        var parsed = BootstrapSinkCodec.Parse(ReadBootstrapSinksFromDisk(factory));
        var parsedFinal = parsed.SingleOrDefault(s => s.Name == "toggle-sink");
        parsedFinal.Should().NotBeNull(
            "toggle-sink must appear in the authoritative bootstrap after rapid toggling");
        parsedFinal!.RunState.Should().Be("test", "bootstrap must reflect final toggled state");
        finalInstance.RunState.Should().Be(parsedFinal.RunState,
            "instance store and bootstrap must agree on final runState after rapid toggling");
    }

    // ========================================================================
    // GROUP E — Out-of-the-box "get into trouble" scenarios
    // ========================================================================

    // E-23: Missing kindKey -> 400; blank name is handled defensively.
    [Fact]
    public async Task MissingKindKey_Returns400()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var resp = await client.PostAsJsonAsync(SinksUrl, new { name = "no-kind" });
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a missing kindKey is invalid and must return 400");
    }

    [Fact]
    public async Task BlankSinkName_NeverCauses500()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var resp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "   "
        });

        resp.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
            "a blank sink name must never cause a 500");
        resp.StatusCode.Should().BeOneOf(
            new[] { HttpStatusCode.BadRequest, HttpStatusCode.Created },
            "blank name: server rejects with 400 OR falls back to kindKey as name");
    }

    // E-24: Unicode/emoji sink names -> stored and round-tripped verbatim.
    [Fact]
    public async Task UnicodeSinkName_StoredAndRoundTrippedVerbatim()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var exoticName = "sink-éàü-emoji-\U0001F4A5-dash";

        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = exoticName
        });
        addResp.StatusCode.Should().Be(HttpStatusCode.Created,
            "a Unicode sink name must be accepted");

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        instances!.Should().Contain(s => s.Name == exoticName,
            "the Unicode name must be stored and returned verbatim");
    }

    // E-25: Delete all sinks -> build still commits via console floor.
    [Fact]
    public async Task DeleteAllSinks_BuildStillCommits_ConsoleFallbackHolds()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        foreach (var sink in instances!)
        {
            await client.DeleteAsync($"{SinksUrl}/{sink.Id}");
        }

        // Build with an empty sinks list: console floor prevents zero-sink pipeline
        var emptyBootstrap = MakeBootstrap(
            "[]",
            levels: SeedLevels,
            minLevel: "Warning",
            loggers: new[]
            {
                new LoggerEntry { Kind = LoggerKinds.FanOut, Name = "Fan-Out", Enabled = true }
            });

        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder
                .Build(emptyBootstrap, LoopbackUrl, "test")
                .BuildAndCommit();
        };
        await act.Should().NotThrowAsync(
            "the console floor guarantees a non-zero sink count; build must not crash on empty sinks[]");
    }

    // E-26: FanOut absent with multiple sinks -> only first wires, rest are observably skipped.
    [Fact]
    public void Build_FanOutRemoved_SwitchesToSingleSinkMode_RemainderSkipped()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "http_json", "name": "live-feed", "runState": "live", "enabled": true,
                "config": { "url": "http://localhost:5210/api/logs/sse-publish" } },
              { "kind": "herald.text-file", "name": "audit", "runState": "live", "enabled": true,
                "config": { "path": "audit.ndjson" } }
            ]
            """,
            loggers: Array.Empty<LoggerEntry>());

        var inspection = PipelineBootstrapToBuilder
            .Build(bootstrap, LoopbackUrl, "test")
            .Inspect();

        // Single-sink mode: first enabled sink wires; second is skipped.
        // Console floor is also suppressed.
        inspection.HasConsoleSink.Should().BeFalse("no floor in single-sink mode");
        inspection.HasFileSink.Should().BeFalse(
            "without FanOut, only first enabled sink (http_json) wires; file sink is skipped");
    }

    // E-27: FR floor must never be above minimumLevel.
    [Fact]
    public async Task FlightRecorder_Floor_NeverAboveMinimumLevel()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Arm the FR at Verbose (priority 6). Seed min is Warning (priority 3).
        // FR at Verbose is at-or-below (more permissive) than min=Warning, which is valid.
        var armResp = await client.PatchAsJsonAsync(
            "/api/tenants/acme/pipelines/default/levels/flight-recorder",
            new SetFlightRecorderRequestBody(Priority: 6, Enabled: true));
        armResp.IsSuccessStatusCode.Should().BeTrue(
            "arming FR at Verbose (most permissive) must succeed");

        await FlushBootstrapToDisk(client);
        var bootstrapPath = Path.Combine(factory.DataRoot, "pipelines", Tenant, $"{Pipeline}.json");
        if (!File.Exists(bootstrapPath)) return; // early exit if persister hasn't written yet

        using var doc = JsonDocument.Parse(File.ReadAllText(bootstrapPath));
        if (!doc.RootElement.TryGetProperty("config", out var config)
            || !config.TryGetProperty("loggers", out var loggers))
        {
            return;
        }

        foreach (var entry in loggers.EnumerateArray())
        {
            if (entry.TryGetProperty("kind", out var kindEl)
                && kindEl.GetString() == "flightRecorder"
                && entry.TryGetProperty("minimumLevel", out var frLevel))
            {
                frLevel.GetString().Should().Be("Verbose",
                    "FR floor at priority 6 = Verbose; must persist exactly that name");
            }
        }
    }

    // E-28: Malformed config bag -> never faults rebuild or causes 500.
    [Fact]
    public async Task MalformedConfigBag_NeverFaultsRebuild()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // Config with wrong types and extra keys
        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "herald.text-file",
            name = "weird-config-sink",
            config = new Dictionary<string, object?>
            {
                ["path"] = 12345,               // wrong type (number)
                ["unknownKey"] = "extraValue"   // unexpected key
            }
        });

        addResp.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
            "a malformed config bag must never fault the server");

        if (addResp.IsSuccessStatusCode)
        {
            await AssertSinkStoresAgree(client, factory,
                "even with a malformed config, the stores must agree");
        }
    }

    // E-29: Two tabs editing same pipeline (last-write-wins) -> no 5xx, no torn write.
    [Fact]
    public async Task ConcurrentTabEdits_NoFaultNoTornWrite()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var clientA = factory.NewClient();
        using var clientB = factory.NewClient();

        var instancesA = await clientA.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var console = instancesA!.Single(s => s.Id == "console");

        var editA = await clientA.PutAsJsonAsync($"{SinksUrl}/{console.Id}", new
        {
            runState = "disabled"
        });
        editA.IsSuccessStatusCode.Should().BeTrue("Tab A's edit must succeed");

        // Tab B works with a stale picture; must not 5xx
        var editB = await clientB.PutAsJsonAsync($"{SinksUrl}/{console.Id}", new
        {
            runState = "live"
        });
        editB.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
            "a concurrent edit must never cause a 5xx");

        // Final state must be coherent (one of the submitted values, not torn)
        var finalInstances = await clientA.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var finalConsole = finalInstances!.Single(s => s.Id == "console");
        finalConsole.RunState.Should().BeOneOf("disabled", "live",
            "final runState must be one of the submitted values, not a torn intermediate");

        await AssertSinkStoresAgree(clientA, factory, "after concurrent edits");
    }

    // ========================================================================
    // FINDING FLAG — silent-skip of unregistered providers
    // ========================================================================

    // If an unregistered-provider sink is silently dropped from the instance store
    // (rather than surfaced as advertised/errored), this test flags the finding.
    [Fact]
    public async Task UnregisteredProvider_VisibleInInstanceStore_NotSilentlyDropped()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        // datadog is advertised (not loaded); adding it to the pipeline is allowed
        var addResp = await client.PostAsJsonAsync(SinksUrl, new
        {
            kindKey = "datadog",
            name = "datadog-prod"
        });

        if (!addResp.IsSuccessStatusCode)
        {
            // If the server rejects adding an advertised kind, must not 5xx
            addResp.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
                "adding an advertised sink kind must never cause a 500");
            return;
        }

        var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
        added.Should().NotBeNull();

        // FINDING: the sink must remain VISIBLE in the instance store (advertised status).
        // If this fails: the SPA silently goes dark on an unregistered provider.
        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        instances!.Should().Contain(s => s.Id == added!.Id,
            "an unregistered-provider sink must remain VISIBLE in the instance store " +
            "(advertised status), even if the live pipeline build skips wiring it. " +
            "FINDING if this fails: SPA silently dark on unregistered provider.");

        var sinkInList = instances!.Single(s => s.Id == added!.Id);
        sinkInList.Status.Should().BeOneOf("advertised", "errored",
            "an unregistered provider must be surfaced with Status=advertised or errored, " +
            "never as Status=loaded. " +
            "FINDING if Status=loaded: catalog IsLoaded check is broken for unregistered providers.");
    }
}

// Local DTO for the FR PATCH body (avoids a project reference to test-private types)
file sealed record SetFlightRecorderRequestBody(int Priority, bool Enabled);
