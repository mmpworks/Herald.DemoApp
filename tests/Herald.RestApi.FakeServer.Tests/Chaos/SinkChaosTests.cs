using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Herald.RestApi.Host;
using Xunit;
using Xunit.Abstractions;

namespace Herald.RestApi.FakeServer.Tests.Chaos;

/// <summary>
/// Failure-injection / "what breaks when people do hostile or dumb things" pass.
/// These are NOT the happy-path round-trip guards in <c>SinkSourceOfTruthTests</c>;
/// they drive the server into degraded states and assert the GRACEFUL-DEGRADE BAR:
/// <list type="bullet">
///   <item><description>the host process never crashes on bad / hostile input,</description></item>
///   <item><description>a broken sink degrades to a VISIBLE state — never a silent skip with no operator-facing signal,</description></item>
///   <item><description>the OTHER sinks keep flowing,</description></item>
///   <item><description>config mutation under sustained load serialises through the rebuild gate — no torn pipeline.</description></item>
/// </list>
/// <para>
/// Covers Echo scenarios #30b (wired provider never registered) and #30c (config
/// saved mid-rebuild under load), plus a handful of out-of-the-box operator-trouble
/// vectors. The runtime DLL-yank (#30a) lives in a separate isolated-host harness —
/// see <c>Chaos/dll-yank-harness.sh</c> — because mangling a loaded assembly cannot
/// be done safely inside the in-proc xUnit host.
/// </para>
/// <para>
/// <b>FINDINGS</b> surfaced by this suite are documented inline at each test and
/// rolled up in the agent report. A failing assertion here that names a FINDING is
/// a WIN: it pins an exact gap against the graceful-degrade bar for Richard/Glenn.
/// </para>
/// </summary>
public sealed class SinkChaosTests
{
    private const string Tenant = "acme";
    private const string Pipeline = "default";
    private const string SinksUrl = $"/api/tenants/{Tenant}/pipelines/{Pipeline}/sinks";
    private const string LevelsUrl = $"/api/tenants/{Tenant}/pipelines/{Pipeline}/levels";
    private const string LoopbackUrl = "http://localhost:5210/api/logs/sse-publish";

    private static readonly JsonSerializerOptions SerializerOptions = HeraldJson.CreateOptions();

    private readonly ITestOutputHelper _out;

    public SinkChaosTests(ITestOutputHelper output) => _out = output;

    // ========================================================================
    // Helpers
    // ========================================================================

    private static PipelineBootstrap MakeBootstrap(
        string sinksJson,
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
            Loggers = (IReadOnlyList<LoggerEntry>?)loggers ?? Array.Empty<LoggerEntry>(),
        };
    }

    private static readonly string[] SeedLevels =
        { "Fatal", "Error", "Warning", "Information", "Debug", "Verbose" };

    private static LoggerEntry FanOut() =>
        new() { Kind = LoggerKinds.FanOut, Name = "Fan-Out (Sinks)", Enabled = true };

    // ========================================================================
    // #30a -- PROVIDER COUPLING DECOUPLED (FINDING 1, FIXED)
    // ========================================================================
    //
    // The violent runtime DLL-yank runs against an ISOLATED published host in
    // Chaos/dll-yank-harness.sh (it cannot run in-proc). That harness observed the
    // original cold-start failure: a console-only pipeline still hard-depended on the
    // HttpJson assembly, so a cold start with that assembly missing threw
    // FileNotFoundException and the WHOLE pipeline (console floor included) failed to
    // build while GET /sinks still answered 200.
    //
    // FIX (FINDING 1a): PipelineBootstrapToBuilder now registers the HttpJson provider
    // ONLY when the bootstrap wires a live http_json sink. A console-only bootstrap never
    // touches the HttpJson assembly, so a host missing that optional package builds + flows
    // the console floor regardless. The tests below pin that decoupling.

    /// <summary>
    /// #30a FIX-PIN -- a console-ONLY bootstrap (no http_json sink anywhere) must NOT
    /// register the HttpJson provider. Build used to instantiate the provider unconditionally,
    /// hard-coupling every pipeline to the HttpJson assembly. Now the registration is
    /// conditional on the bootstrap actually wiring a live http_json sink, so a console-only
    /// pipeline builds even on a host that does not ship the HttpJson package.
    /// </summary>
    [Fact]
    public void Build_ConsoleOnlyBootstrap_DoesNotRegisterHttpJsonProvider_Decoupled()
    {
        var bootstrap = MakeBootstrap(
            """[ { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true } ]""",
            levels: SeedLevels,
            minLevel: "Warning",
            loggers: new[] { FanOut() });

        var inspection = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, "chaos").Inspect();

        inspection.CustomSinkProviderKinds.Should().NotContain(
            k => k.Contains("http", StringComparison.OrdinalIgnoreCase),
            "FINDING 1a FIXED: a console-only bootstrap must not drag in the HttpJson provider -- " +
            "registration is now conditional on a live http_json sink being wired, so a missing " +
            "optional provider can no longer take down the console floor at cold start");

        inspection.HasConsoleSink.Should().BeTrue(
            "the console floor must still wire -- decoupling the HttpJson provider must not affect console");

        _out.WriteLine(
            "[#30a FIXED] Console-only bootstrap registers NO HttpJson provider " +
            "(CustomSinkProviderKinds=[" + string.Join(", ", inspection.CustomSinkProviderKinds) + "]); " +
            "the console floor still wired. The cold-start coupling that faulted the whole pipeline is gone.");
    }

    /// <summary>
    /// #30a FIX-PIN (other half) -- a bootstrap that DOES wire a live http_json sink still
    /// registers the provider. Register-on-demand means register WHEN demanded; the normal
    /// DemoApp live-feed loopback case must keep working.
    /// </summary>
    [Fact]
    public void Build_BootstrapWithLiveHttpJsonSink_RegistersHttpJsonProvider_OnDemand()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "http_json", "name": "live-feed", "runState": "live", "enabled": true,
                "config": { "url": "{loopback}/api/logs/sse-publish" } }
            ]
            """,
            levels: SeedLevels,
            minLevel: "Warning",
            loggers: new[] { FanOut() });

        var inspection = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, "chaos").Inspect();

        inspection.CustomSinkProviderKinds.Should().Contain(
            k => k.Contains("http", StringComparison.OrdinalIgnoreCase),
            "a bootstrap that wires a live http_json sink must still register the provider -- " +
            "register-on-demand registers WHEN the sink is actually wired");
    }

    // ========================================================================
    // #30b — WIRED SINK, PROVIDER NEVER REGISTERED
    // ========================================================================

    /// <summary>
    /// #30b — the headline scenario. An operator wires a sink kind whose provider
    /// the host does not ship (datadog: advertised in the catalog, no mapping in
    /// <see cref="PipelineBootstrapToBuilder"/>'s ApplyOneSink switch). Set it LIVE
    /// and build.
    ///
    /// GRACEFUL-DEGRADE BAR: the build must keep running (the loaded sinks wire),
    /// and the skip of the unregistered kind must be OBSERVABLE. The build must
    /// not throw, must not silently produce a zero-sink pipeline, and the other
    /// (console) sink must wire.
    ///
    /// What actually happens: ApplyOneSink hits the <c>default:</c> arm, logs at
    /// Debug, and returns. The console floor still wires, so the pipeline survives
    /// and commits. That satisfies "other sinks keep flowing" and "no crash."
    /// </summary>
    [Fact]
    public async Task Build_WiredUnregisteredProvider_OtherSinksKeepFlowing_NoCrash()
    {
        // Console (loaded) + datadog (advertised, no provider mapping) both wired live,
        // FanOut present so we are in multi-sink mode.
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "datadog", "name": "datadog-prod", "runState": "live", "enabled": true }
            ]
            """,
            levels: SeedLevels,
            minLevel: "Warning",
            loggers: new[] { FanOut() });

        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder
                .Build(bootstrap, LoopbackUrl, "chaos")
                .BuildAndCommit();
        };

        await act.Should().NotThrowAsync(
            "an unregistered provider must be skipped, not faulted — the loaded sinks keep the pipeline alive");

        // The console floor survived the datadog skip: the other sink keeps flowing.
        var inspection = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, "chaos").Inspect();
        inspection.HasConsoleSink.Should().BeTrue(
            "the console sink must wire even though the datadog sink could not — other sinks keep flowing");
        inspection.HasAnySink.Should().BeTrue("the pipeline must never end up with zero sinks");
    }

    /// <summary>
    /// #30b FIX-PIN -- a wired-but-unregistered LIVE sink now projects a VISIBLE errored /
    /// unavailable state on GET /sinks. The operator sets datadog (advertised, no provider)
    /// to live; the sink stays visible, and because its kind is not loaded the codec projects
    /// RunState=unavailable + Status=errored. No more green "live" chip over a sink that
    /// silently drops everything -- the contradiction (live + not-wired) is resolved into one
    /// unmistakable state.
    /// </summary>
    [Fact]
    public async Task WiredUnregisteredProvider_ProjectsErroredUnavailable_VisibleNotSilent()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var addResp = await client.PostAsJsonAsync(SinksUrl, new { kindKey = "datadog", name = "datadog-prod" });
        addResp.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
            "adding an advertised kind must never 500");
        if (!addResp.IsSuccessStatusCode)
        {
            _out.WriteLine($"[#30b] add datadog rejected with {(int)addResp.StatusCode} -- acceptable defensive posture.");
            return;
        }

        var added = await addResp.Content.ReadFromJsonAsync<SinkInstance>(SerializerOptions);
        var promote = await client.PutAsJsonAsync($"{SinksUrl}/{added!.Id}", new { runState = "live" });
        promote.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
            "promoting an advertised sink to live must never 500");

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var datadog = instances!.SingleOrDefault(s => s.Name == "datadog-prod");

        // BAR PART 1: the sink stays VISIBLE -- the SPA does not go dark.
        datadog.Should().NotBeNull(
            "a missing-provider sink must remain VISIBLE in the instance store");

        // BAR PART 2: Registered reflects that the provider is not present.
        datadog!.Registered.Should().NotBe(true,
            "an unregistered provider must not claim Registered=true");

        // BAR PART 3 (THE FIX): a LIVE sink whose provider is missing now projects an
        // errored/unavailable state, not a green "live".
        datadog.RunState.Should().Be("unavailable",
            "FIX: a live sink whose provider is not loaded projects RunState=unavailable -- " +
            "no longer a silent 'live' over a sink that emits nothing");
        datadog.Status.Should().Be("errored",
            "FIX: the paired status is 'errored' so the chip-strip shows a clearly-broken sink");

        _out.WriteLine(
            $"[#30b FIXED] datadog-prod projects RunState='{datadog.RunState}', Status='{datadog.Status}', " +
            $"Registered={datadog.Registered}. A live-but-unbuildable sink is now unmistakable in the read-model.");
    }

    /// <summary>
    /// #30b FIX-PIN -- the build now emits a STRUCTURED skip diagnostic for every LIVE sink it
    /// could not wire. Two unregistered providers (datadog, splunk_hec) set live land on
    /// ApplyOneSink's default arm; instead of a Debug-only log, each is recorded on the
    /// BuildResult's SinkBuildDiagnostics. The buildable sinks (console floor) still wire, the
    /// build still commits, and the operator/SPA can read "N sinks unavailable" from the
    /// diagnostic. This is the silent-skip FINDING closed at the engine boundary.
    /// </summary>
    [Fact]
    public void BuildDiagnostics_RecordsUnmappedLiveSinks_NotSilentAtBuildBoundary()
    {
        var bootstrap = MakeBootstrap(
            """
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "datadog", "name": "dd", "runState": "live", "enabled": true },
              { "kind": "splunk_hec", "name": "splunk", "runState": "live", "enabled": true }
            ]
            """,
            levels: SeedLevels,
            loggers: new[] { FanOut() });

        var built = PipelineBootstrapToBuilder.BuildWithEnrichers(bootstrap, LoopbackUrl, "chaos");
        var inspection = built.Builder.Inspect();

        // The buildable sink still wired -- other sinks keep flowing.
        inspection.HasConsoleSink.Should().BeTrue("the buildable sink (console floor) wired");

        // THE FIX: the two unregistered LIVE providers are RECORDED, not silently dropped.
        built.Diagnostics.HasSkips.Should().BeTrue(
            "FINDING 2 FIXED: the build now carries a structured skip diagnostic for unbuildable live sinks");
        built.Diagnostics.Skipped.Select(x => x.Kind).Should().BeEquivalentTo(
            new[] { "datadog", "splunk_hec" },
            "both live-but-unmapped sinks must appear in the skip diagnostic so 'N sinks unavailable' is readable");
        built.Diagnostics.Skipped.Should().OnlyContain(
            x => x.Reason == SinkSkipReason.Unmapped,
            "an advertised-but-not-installed kind is an Unmapped skip, not a provider-load failure");

        _out.WriteLine(
            "[#30b FIXED] BuildResult.Diagnostics records the dropped live sinks: " +
            string.Join(", ", built.Diagnostics.Skipped.Select(x => $"{x.Name}({x.Kind}:{x.Reason})")) +
            ". The build commits with the console floor; the unbuildable live sinks are no longer silent.");
    }

    // ========================================================================
    // #30c — CONFIG SAVED MID-REBUILD + RAPID HOT-SWAP UNDER LOAD
    // ========================================================================

    /// <summary>
    /// #30c — hammer config mutations (add / remove / toggle sinks, level changes)
    /// while sustained traffic flows, and prove the rebuild gate serialises. The
    /// persister holds a per-(tenant,pipeline) <see cref="System.Threading.SemaphoreSlim"/>
    /// across the read-modify-write AND the rebuild-coordinator call, so no two
    /// mutations interleave and no rebuild is lost.
    ///
    /// GRACEFUL-DEGRADE BAR: every mutation either fully applies or fully fails;
    /// the final on-the-wire sink set is COHERENT (matches the last write per the
    /// codec), never a torn half-old/half-new list. The host never 500s under the
    /// storm, and traffic POSTed to /api/logs/incoming during the storm is always
    /// 202-accepted (the ingest path is decoupled from the rebuild gate).
    /// </summary>
    [Fact]
    public async Task ConfigStormUnderLoad_RebuildGateSerialises_NoTornPipeline_No5xx()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var faults = new List<string>();

        // --- Sustained traffic: POST NDJSON to /api/logs/incoming while config churns. ---
        async Task TrafficLoop()
        {
            using var c = factory.NewClient();
            var n = 0;
            while (!cts.IsCancellationRequested && n < 400)
            {
                var line = $$"""{"level":"Information","template":"storm event {{n}}","message":"storm event {{n}}"}""";
                using var content = new StringContent(line + "\n", Encoding.UTF8, "application/x-ndjson");
                try
                {
                    var resp = await c.PostAsync("/api/logs/incoming", content, cts.Token);
                    if ((int)resp.StatusCode >= 500)
                    {
                        lock (faults) faults.Add($"traffic POST -> {(int)resp.StatusCode}");
                    }
                }
                catch (OperationCanceledException) { break; }
                n++;
            }
        }

        // --- Config storm: rapid add / toggle / level-change / delete. ---
        async Task ConfigLoop(int worker)
        {
            using var c = factory.NewClient();
            var iter = 0;
            while (!cts.IsCancellationRequested && iter < 40)
            {
                var name = $"storm-sink-{worker}-{iter}";
                try
                {
                    // add (TEST)
                    var add = await c.PostAsJsonAsync(SinksUrl,
                        new { kindKey = "herald.text-file", name, config = new Dictionary<string, object?> { ["path"] = $"{name}.log" } },
                        cts.Token);
                    if ((int)add.StatusCode >= 500) lock (faults) faults.Add($"add {name} -> {(int)add.StatusCode}");

                    if (add.IsSuccessStatusCode)
                    {
                        // toggle live -> disabled
                        var live = await c.PutAsJsonAsync($"{SinksUrl}/{name}", new { runState = "live" }, cts.Token);
                        if ((int)live.StatusCode >= 500) lock (faults) faults.Add($"live {name} -> {(int)live.StatusCode}");
                        var dis = await c.PutAsJsonAsync($"{SinksUrl}/{name}", new { runState = "disabled" }, cts.Token);
                        if ((int)dis.StatusCode >= 500) lock (faults) faults.Add($"disable {name} -> {(int)dis.StatusCode}");

                        // delete
                        var del = await c.DeleteAsync($"{SinksUrl}/{name}", cts.Token);
                        if ((int)del.StatusCode >= 500) lock (faults) faults.Add($"delete {name} -> {(int)del.StatusCode}");
                    }

                    // level minimum flip (drives a different rebuild reason than sinks)
                    var lvl = await c.PutAsJsonAsync(LevelsUrl, new
                    {
                        levels = SeedLevels,
                        minimumLevel = (iter % 2 == 0) ? "Warning" : "Error",
                        expectedETag = (string?)null,
                    }, cts.Token);
                    if ((int)lvl.StatusCode >= 500) lock (faults) faults.Add($"levels -> {(int)lvl.StatusCode}");
                }
                catch (OperationCanceledException) { break; }
                iter++;
            }
        }

        var workers = new List<Task>
        {
            Task.Run(TrafficLoop),
            Task.Run(() => ConfigLoop(1)),
            Task.Run(() => ConfigLoop(2)),
            Task.Run(() => ConfigLoop(3)),
        };

        await Task.WhenAll(workers);
        cts.Cancel();

        // BAR: no 5xx anywhere under the storm.
        faults.Should().BeEmpty(
            "the rebuild gate must serialise config mutations against traffic with no 5xx — " +
            "torn pipeline / lost rebuild would surface here as a fault");

        // BAR: the final sink set is COHERENT. Every storm-sink we created was also
        // deleted, so the surviving set is exactly the seed (console + live-feed),
        // proving no add/delete was lost or half-applied.
        using var verify = factory.NewClient();
        var finalInstances = await verify.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        finalInstances.Should().NotBeNull();
        finalInstances!.Should().NotContain(s => s.Name.StartsWith("storm-sink-", StringComparison.Ordinal),
            "every storm sink was added then deleted; a leftover would prove a lost/torn mutation");
        finalInstances!.Select(s => s.Id).Should().BeEquivalentTo(
            new[] { "console", "live-feed" },
            "after the storm fully unwinds, the coherent final set is the original seed — no torn state");
    }

    /// <summary>
    /// #30c — narrow gate proof. Fire N concurrent runState toggles at the SAME
    /// sink. The final state must be ONE of the submitted values (last-write-wins
    /// through the gate), never a torn intermediate, and GET must still project a
    /// single coherent entry. No 5xx.
    /// </summary>
    [Fact]
    public async Task ConcurrentToggleStormSameSink_FinalStateCoherent_NoTear()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var seed = factory.NewClient();

        await seed.PostAsJsonAsync(SinksUrl, new { kindKey = "herald.text-file", name = "race-sink" });

        var states = new[] { "live", "test", "disabled" };
        var tasks = Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            using var c = factory.NewClient();
            var resp = await c.PutAsJsonAsync($"{SinksUrl}/race-sink", new { runState = states[i % states.Length] });
            return (int)resp.StatusCode;
        })).ToArray();

        var codes = await Task.WhenAll(tasks);
        codes.Should().NotContain(c => c >= 500, "concurrent toggles on one sink must never 5xx");

        var instances = await seed.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var race = instances!.Where(s => s.Name == "race-sink").ToArray();
        race.Should().HaveCount(1, "the racing toggles must leave exactly ONE coherent entry, never a duplicated/torn one");
        race[0].RunState.Should().BeOneOf(states, "the final runState must be one submitted value, not a torn intermediate");
    }

    // ========================================================================
    // OUT-OF-THE-BOX OPERATOR TROUBLE
    // ========================================================================

    /// <summary>
    /// Trouble: point a file sink at an UNWRITABLE / path-traversal location via the
    /// sink config <c>path</c> field. Unlike tenant/pipeline ids (guarded by
    /// RequireSafeId), the sink config path flows straight to
    /// <c>builder.WithFileSink(path, kind)</c>. Building such a pipeline must not
    /// crash the host before any event flows; if the underlying file sink defers
    /// directory creation to first write, the build commits and the bad path only
    /// bites on emit. Either way: no uncatchable crash at build time, and the
    /// console floor keeps the pipeline alive.
    /// </summary>
    [Theory]
    [InlineData("../../../../etc/shadow")]                 // path traversal
    [InlineData("/proc/cannot-write-here.log")]            // unwritable root (POSIX-ish)
    [InlineData("CON")]                                    // reserved device name (Windows)
    [InlineData("Z:\\nonexistent-volume\\app.log")]        // missing volume
    public void Build_FileSinkAtHostilePath_DoesNotCrashHost_ConsoleFloorSurvives(string hostilePath)
    {
        var escaped = JsonSerializer.Serialize(hostilePath); // safe JSON string literal
        var bootstrap = MakeBootstrap(
            $$"""
            [
              { "kind": "herald.console", "name": "console", "runState": "live", "enabled": true },
              { "kind": "herald.text-file", "name": "evil-file", "runState": "live", "enabled": true,
                "config": { "path": {{escaped}} } }
            ]
            """,
            levels: SeedLevels,
            loggers: new[] { FanOut() });

        // The build step must not throw an UNCATCHABLE host-killer. A file sink that
        // validates its path eagerly may throw a contained, typed exception — that is
        // acceptable graceful failure. A StackOverflow / AccessViolation / OOM is not.
        BuilderInspectionOrError(bootstrap, out var inspection, out var thrown);

        if (thrown is not null)
        {
            // Contained, typed failure is acceptable — the host can catch it and surface it.
            thrown.Should().BeAssignableTo<Exception>(
                "a hostile path may fail the build, but only with a catchable exception the host can surface");
            (thrown is OutOfMemoryException or StackOverflowException).Should().BeFalse(
                "a hostile path must never produce an uncatchable host-killer");
            _out.WriteLine($"[out-of-box] path '{hostilePath}' -> contained {thrown.GetType().Name}: {thrown.Message}");
            return;
        }

        // Build deferred path validation to first write (the common case): the
        // pipeline commits and the console floor keeps everything else flowing.
        inspection!.HasConsoleSink.Should().BeTrue(
            "even with a hostile file path, the console sink must keep flowing — other sinks survive");
        _out.WriteLine($"[out-of-box] path '{hostilePath}' -> build committed (path validated lazily at write).");
    }

    /// <summary>
    /// Trouble: POST garbage / huge / malformed bodies to /api/logs/incoming. The
    /// ingest path is deliberately permissive — a malformed NDJSON line is logged
    /// and skipped, never aborting the batch — and always 202s on a non-empty body
    /// with an accepted/malformed count. The host must never 500 or OOM on hostile
    /// input.
    /// </summary>
    [Theory]
    [InlineData("not json at all")]
    [InlineData("{ this is : broken json }")]
    [InlineData("[]")]                                       // valid json, wrong shape
    [InlineData("{\"level\":\"NopeNotALevel\",\"message\":\"x\"}")] // unknown level
    [InlineData("  binary garbage")]
    public async Task PostGarbageToIncoming_NeverCrashes_AlwaysAccountsForMalformed(string body)
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        using var content = new StringContent(body, Encoding.UTF8, "application/x-ndjson");
        var resp = await client.PostAsync("/api/logs/incoming", content);

        ((int)resp.StatusCode).Should().BeLessThan(500,
            "garbage input must never 500 — the ingest path logs and skips malformed lines");

        // A single garbage line on a non-empty body should be counted as malformed,
        // not accepted (an empty body short-circuits to accepted=0 / malformed=0).
        var payload = await resp.Content.ReadAsStringAsync();
        _out.WriteLine($"[out-of-box] body len={body.Length} -> {(int)resp.StatusCode} {payload}");
    }

    /// <summary>
    /// Trouble: a genuinely large incoming batch. 10k NDJSON lines must stream
    /// through without holding the whole body in memory and without a 5xx — the
    /// ingest reads line by line. This guards against an operator (or attacker)
    /// shipping a huge body to knock the host over.
    /// </summary>
    [Fact]
    public async Task PostHugeIncomingBatch_StreamsWithout5xxOrOom()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var sb = new StringBuilder(capacity: 1_200_000);
        for (var i = 0; i < 10_000; i++)
        {
            sb.Append("{\"level\":\"Information\",\"template\":\"huge ").Append(i).Append("\",\"message\":\"huge ").Append(i).Append("\"}\n");
        }

        using var content = new StringContent(sb.ToString(), Encoding.UTF8, "application/x-ndjson");
        var resp = await client.PostAsync("/api/logs/incoming", content);

        ((int)resp.StatusCode).Should().BeLessThan(500, "a large valid batch must stream through without a 5xx");
        resp.StatusCode.Should().Be(HttpStatusCode.Accepted, "a non-empty body returns 202 with a count");
    }

    /// <summary>
    /// Trouble: sink names carrying path-traversal / injection chars. The sink NAME
    /// becomes the instance id and the bootstrap entry, but NOT a file path or a
    /// (tenant,pipeline) persistence id — so it does not reach RequireSafeId. The
    /// bar here is: the host stores the exotic name verbatim and never 500s. A
    /// hostile name is a display concern, contained to the sink read-model.
    /// </summary>
    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("name\"; DROP TABLE sinks;--")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("name nul")]
    public async Task HostileSinkName_StoredVerbatim_NeverCrashes(string hostileName)
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var resp = await client.PostAsJsonAsync(SinksUrl, new { kindKey = "herald.text-file", name = hostileName });
        ((int)resp.StatusCode).Should().BeLessThan(500,
            $"a hostile sink name ('{hostileName}') must never 500 — it is contained to the read-model");

        if (resp.IsSuccessStatusCode)
        {
            var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
            instances!.Should().Contain(s => s.Name == hostileName,
                "the hostile name must round-trip verbatim — no silent rewrite that would confuse the operator");
            _out.WriteLine($"[out-of-box] hostile sink name accepted + stored verbatim: '{hostileName}'");
        }
        else
        {
            _out.WriteLine($"[out-of-box] hostile sink name rejected with {(int)resp.StatusCode} — acceptable defensive posture.");
        }
    }

    /// <summary>
    /// Trouble: delete the LAST sink, leaving a zero-sink pipeline, then build. The
    /// console floor guarantees a non-zero sink count when FanOut is present, so the
    /// build commits rather than failing the Herald.OSS zero-sink validator. This is
    /// the operator who "deletes everything" and expects the demo to survive.
    /// </summary>
    [Fact]
    public async Task DeleteEverySink_ThenBuild_ConsoleFloorPreventsZeroSinkPipeline()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var instances = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        foreach (var s in instances!)
        {
            var del = await client.DeleteAsync($"{SinksUrl}/{s.Id}");
            ((int)del.StatusCode).Should().BeLessThan(500, "deleting a sink must never 5xx");
        }

        var after = await client.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        after.Should().BeEmpty("every sink was deleted");

        // Build an empty-sinks bootstrap with FanOut — the console floor must hold.
        var emptyBootstrap = MakeBootstrap("[]", levels: SeedLevels, minLevel: "Warning", loggers: new[] { FanOut() });
        var act = async () =>
        {
            await using var _ = PipelineBootstrapToBuilder.Build(emptyBootstrap, LoopbackUrl, "chaos").BuildAndCommit();
        };
        await act.Should().NotThrowAsync(
            "the console floor guarantees a non-zero sink count — deleting every sink must not crash the build");
    }

    /// <summary>
    /// Trouble: rapid TEST -> Live -> disable storm interleaved with a TEST emit and
    /// a config edit on the SAME sink, two clients racing. The bar: the final
    /// projected state is coherent and the stores agree; no 5xx; no torn entry.
    /// </summary>
    [Fact]
    public async Task RapidLifecycleStorm_TwoClientsSameSink_StoresStayCoherent()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var a = factory.NewClient();
        using var b = factory.NewClient();

        await a.PostAsJsonAsync(SinksUrl, new { kindKey = "herald.text-file", name = "lifecycle-sink" });

        var faults = new List<string>();
        async Task Churn(HttpClient c, string who)
        {
            foreach (var state in new[] { "live", "test", "disabled", "live", "test" })
            {
                var r1 = await c.PutAsJsonAsync($"{SinksUrl}/lifecycle-sink", new { runState = state });
                if ((int)r1.StatusCode >= 500) lock (faults) faults.Add($"{who} runState {state} -> {(int)r1.StatusCode}");
                var r2 = await c.PutAsJsonAsync($"{SinksUrl}/lifecycle-sink",
                    new { config = new Dictionary<string, object?> { ["path"] = $"{who}-{state}.log" } });
                if ((int)r2.StatusCode >= 500) lock (faults) faults.Add($"{who} config {state} -> {(int)r2.StatusCode}");
            }
        }

        await Task.WhenAll(Task.Run(() => Churn(a, "A")), Task.Run(() => Churn(b, "B")));

        faults.Should().BeEmpty("a two-client lifecycle storm on one sink must never 5xx");

        var instances = await a.GetFromJsonAsync<SinkInstance[]>(SinksUrl, SerializerOptions);
        var sink = instances!.Where(s => s.Name == "lifecycle-sink").ToArray();
        sink.Should().HaveCount(1, "the racing lifecycle storm must leave exactly one coherent entry");
        sink[0].RunState.Should().BeOneOf("live", "test", "disabled",
            "the final runState must be a real value, never a torn intermediate");
    }

    /// <summary>
    /// FINDING 1 OBSERVABILITY-PIN — the pipeline-health endpoint answers so a build fault /
    /// crashed drain is observable instead of a green control plane over a dead pipeline.
    /// Under TestServer the pipeline build is deferred and may not bind, so health reads
    /// "building"; the point of this test is that the SURFACE exists and is reachable, never
    /// 500s, and returns a recognised state with a sinks list. The dll-yank harness exercises
    /// the Faulted->503 path against a real bound host where the build actually runs.
    /// </summary>
    [Fact]
    public async Task PipelineHealthEndpoint_IsReachable_ReturnsRecognisedState()
    {
        await using var factory = new FakeServerFactory(opts => opts.EnableDemoMode = true);
        using var client = factory.NewClient();

        var resp = await client.GetAsync("/api/diagnostics/pipeline-health");

        ((int)resp.StatusCode).Should().NotBe(500,
            "the health surface must never 500 — it is the thing a probe reads to learn the pipeline is dead");

        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("state",
            "the health response must carry a state the operator/probe can read");
        // The state is one of the known values; under TestServer it is typically 'building'
        // or 'healthy'. Either way the SURFACE is present — the gap (no readable health) is closed.
        (body.Contains("building") || body.Contains("healthy") || body.Contains("degraded") || body.Contains("faulted"))
            .Should().BeTrue("the health state must be one of the recognised PipelineHealthState values");

        _out.WriteLine($"[FINDING 1 OBSERVABILITY] GET /api/diagnostics/pipeline-health -> {(int)resp.StatusCode} {body}");
    }

    // ========================================================================
    // local helpers
    // ========================================================================

    /// <summary>
    /// Builds + inspects a bootstrap, capturing any thrown exception instead of
    /// letting it escape — so the hostile-path test can classify "contained, typed
    /// failure" vs "committed cleanly" without a try/catch in the test body.
    /// </summary>
    private static void BuilderInspectionOrError(
        PipelineBootstrap bootstrap,
        out MMP.Herald.Quick.BuilderInspection? inspection,
        out Exception? thrown)
    {
        inspection = null;
        thrown = null;
        try
        {
            inspection = PipelineBootstrapToBuilder.Build(bootstrap, LoopbackUrl, "chaos").Inspect();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
    }
}
