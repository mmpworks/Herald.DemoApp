using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Isolation;

/// <summary>
/// Echo's M2.1–M2.5 — the isolation chapter of the Pro multi-tenant proof. Each test
/// drives the REAL <see cref="LivePipelineHost"/> per-tenant routing through the
/// <see cref="MultiTenantHarness"/>: Company A + Company B over ONE shared bootstrap,
/// each with its own <see cref="PerTenantControllableSink"/>. The claims are read off
/// what actually landed in each capture sink, so a routing defect fails here loudly.
/// </summary>
/// <remarks>
/// These are independent of global license state: the harness marks both tenants
/// always-admissible, so the per-tenant host never consults the process-global
/// admission policy here. Admission itself is exercised in MultiTenantAdmissionTests.
/// </remarks>
public sealed class MultiTenantIsolationTests
{
    // ── M2.1 — the credibility-critical one ──────────────────────────────

    /// <summary>
    /// A's events land ONLY in A's sink, never B's — and vice versa. This is the headline
    /// isolation guarantee: an institution's chain never leaks into another's.
    /// </summary>
    [Fact]
    public async Task M2_1_TenantEvents_LandOnlyInOwnSink_NeverCrossRoute()
    {
        await using var harness = await MultiTenantHarness.StartAsync();

        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-only-1");
        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-only-2");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-only-1");

        // A's sink has exactly A's two events; B's has exactly B's one. No cross-routing.
        harness.SinkA.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "A-only-1", "A-only-2" });
        harness.SinkB.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "B-only-1" });

        // The credibility assertion, stated negatively: nothing of A's is in B's sink.
        harness.SinkB.Received.Should().NotContain(e => e.Message.StartsWith("A-only"),
            "Company A's events must never reach Company B's sink");
        harness.SinkA.Received.Should().NotContain(e => e.Message.StartsWith("B-only"),
            "Company B's events must never reach Company A's sink");
    }

    // ── M2.2 — one shared pipeline, not two parallel ones ────────────────

    /// <summary>
    /// Both tenants flow through ONE shared pipeline shape — same topology / config
    /// identity — and differ only by the sink leaf. The shared bootstrap is identical
    /// across both specs; only the named sink differs. That is the structural proof the
    /// two are the same pipeline with different destinations, not two pipelines pretending.
    /// </summary>
    [Fact]
    public async Task M2_2_BothTenants_ShareOnePipelineTopology_DifferOnlyBySink()
    {
        await using var harness = await MultiTenantHarness.StartAsync();

        var specs = harness.TenantSource.Resolve("http://localhost:5999/api/logs/sse-publish");
        var a = specs.Single(s => s.Tenant == MultiTenantHarness.CompanyA);
        var b = specs.Single(s => s.Tenant == MultiTenantHarness.CompanyB);

        // Shared topology identity: levels + enrichers + min-level + logger chain are
        // byte-identical across both tenants. Only the sink leaf differs.
        a.Bootstrap.Levels.Should().BeEquivalentTo(b.Bootstrap.Levels, o => o.WithStrictOrdering(),
            "both tenants share the same level set — one pipeline shape");
        a.Bootstrap.Enrichers.Should().BeEquivalentTo(b.Bootstrap.Enrichers, o => o.WithStrictOrdering(),
            "both tenants share the same enricher chain — one pipeline shape");
        a.Bootstrap.MinimumLevel.Should().Be(b.Bootstrap.MinimumLevel);
        a.Bootstrap.Loggers.Select(l => l.Kind)
            .Should().BeEquivalentTo(b.Bootstrap.Loggers.Select(l => l.Kind), o => o.WithStrictOrdering(),
            "both tenants share the same logger chain — one pipeline shape");

        // The ONLY thing that differs is the named sink leaf.
        var sinkNameA = a.Bootstrap.Sinks!.Value.EnumerateArray().First().GetProperty("name").GetString();
        var sinkNameB = b.Bootstrap.Sinks!.Value.EnumerateArray().First().GetProperty("name").GetString();
        sinkNameA.Should().NotBe(sinkNameB, "the per-tenant leaf is the distinct named sink");

        // And both pipelines came up live and flow — proven by routing one event each.
        await harness.PushAsync(MultiTenantHarness.CompanyA, "a");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "b");
        harness.SinkA.Count.Should().Be(1);
        harness.SinkB.Count.Should().Be(1);
        harness.Host.LiveTenants.Should().BeEquivalentTo(
            new[] { MultiTenantHarness.CompanyA, MultiTenantHarness.CompanyB });
    }

    // ── M2.3 — mutating A's config leaves B byte-identical ───────────────

    /// <summary>
    /// Rebuilding A's pipeline (a config mutation) takes effect on A AND leaves B's pipeline
    /// untouched. A's mutation actually applies (A keeps flowing after the swap); B is not
    /// rebuilt, keeps its own sink, and keeps flowing exactly as before.
    /// </summary>
    [Fact]
    public async Task M2_3_MutatingTenantAConfig_LeavesTenantBOperational()
    {
        await using var harness = await MultiTenantHarness.StartAsync();

        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-before");
        harness.SinkB.Count.Should().Be(1);

        // Rebuild ONLY tenant A from a fresh translation of its bootstrap (the same shape
        // a config PATCH would produce). The rebuild keeps A's capture-sink bridge.
        var aSpec = harness.TenantSource.Resolve("http://localhost:5999/api/logs/sse-publish")
            .Single(s => s.Tenant == MultiTenantHarness.CompanyA);
        var built = PipelineBootstrapToBuilder.BuildWithEnrichers(
            aSpec.Bootstrap, "http://localhost:5999/api/logs/sse-publish", builderName: "rebuild-a");
        aSpec.ConfigureBuilder!(built.Builder); // re-attach A's capture bridge

        var swapped = await harness.Host.RebuildAsync(
            MultiTenantHarness.CompanyA, built, System.Threading.CancellationToken.None);
        swapped.Should().BeTrue("tenant A's pipeline must hot-swap");

        // A's mutation took effect — A flows through the rebuilt pipeline.
        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-after-rebuild");
        harness.SinkA.Received.Should().Contain(e => e.Message == "A-after-rebuild",
            "A's rebuild must take effect — A keeps flowing");

        // B is byte-identical: untouched by A's rebuild, still flowing into its OWN sink.
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-after");
        harness.SinkB.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "B-before", "B-after" },
            "rebuilding A must leave B's pipeline + sink fully operational and unchanged");
        harness.SinkA.Received.Should().NotContain(e => e.Message.StartsWith("B-"),
            "A's rebuild must not capture any of B's events");
    }

    // ── M2.4 — concurrent reload stays isolated under contention ─────────

    /// <summary>
    /// While B is mid-dispatch under sustained load, A reloads. No drop, no cross-routing:
    /// every B event still lands in B's sink, A's reload takes effect, and the two never
    /// bleed. Drives concurrent traffic + a rebuild through the real routing path.
    /// </summary>
    [Fact]
    public async Task M2_4_ConcurrentReloadOfA_WhileBDispatches_StaysIsolated()
    {
        await using var harness = await MultiTenantHarness.StartAsync();

        const int bEvents = 200;
        var done = false;

        // B traffic loop — sustained enqueue.
        var bLoop = Task.Run(() =>
        {
            for (var i = 0; i < bEvents; i++)
            {
                harness.PushNoWait(MultiTenantHarness.CompanyB, $"B-{i}");
            }
        });

        // Dispatch loop — routes queued events CONCURRENTLY with A's reloads, so a B event
        // is genuinely being routed into B's pipeline while A swaps. This is the
        // "reload mid-dispatch" contention the barrier fixture exists to prove.
        var pumpLoop = Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
            {
                harness.Pump();
            }
            harness.Pump();
        });

        // A reload mid-flight — fired repeatedly while B is dispatching.
        var aLoop = Task.Run(async () =>
        {
            var spec = harness.TenantSource.Resolve("http://localhost:5999/api/logs/sse-publish")
                .Single(s => s.Tenant == MultiTenantHarness.CompanyA);
            for (var r = 0; r < 5; r++)
            {
                var built = PipelineBootstrapToBuilder.BuildWithEnrichers(
                    spec.Bootstrap, "http://localhost:5999/api/logs/sse-publish", builderName: $"reload-a-{r}");
                spec.ConfigureBuilder!(built.Builder);
                await harness.Host.RebuildAsync(
                    MultiTenantHarness.CompanyA, built, System.Threading.CancellationToken.None);
                harness.PushNoWait(MultiTenantHarness.CompanyA, $"A-{r}");
                await Task.Delay(2);
            }
        });

        await Task.WhenAll(bLoop, aLoop);
        Volatile.Write(ref done, true);
        await pumpLoop;
        // All B events + the 5 A events must have flowed.
        await harness.WaitForTotalAsync(bEvents + 5);

        // No drop: every B event landed in B's sink.
        harness.SinkB.Count.Should().Be(bEvents,
            "no B event may be dropped while A reloads concurrently");
        // No cross-routing: B's sink has ONLY B events, A's sink has ONLY A events.
        harness.SinkB.Received.Should().OnlyContain(e => e.Message.StartsWith("B-"),
            "B's sink must contain only B's events even under a concurrent A reload");
        harness.SinkA.Received.Should().OnlyContain(e => e.Message.StartsWith("A-"),
            "A's reloads must not capture any of B's in-flight events");
    }

    // ── M2.5 — deleting A leaves B operational ───────────────────────────

    /// <summary>
    /// Tearing down Company A (cascade) leaves Company B fully operational — B still routes
    /// into its own sink, and an event for the now-gone A is dropped, never cross-routed.
    /// </summary>
    [Fact]
    public async Task M2_5_DeletingTenantA_LeavesTenantBOperational()
    {
        await using var harness = await MultiTenantHarness.StartAsync();

        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-1");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-1");

        // Cascade-delete A.
        var removed = await harness.Host.RemoveTenantAsync(MultiTenantHarness.CompanyA);
        removed.Should().BeTrue("Company A's pipeline must tear down cleanly");
        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { MultiTenantHarness.CompanyB },
            "after deleting A, only B remains live");

        // B is fully operational after A's deletion.
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-after-delete");
        harness.SinkB.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "B-1", "B-after-delete" },
            "deleting A must leave B fully operational");

        // An event for the deleted A is dropped, NEVER cross-routed into B.
        var beforeB = harness.SinkB.Count;
        harness.PushNoWait(MultiTenantHarness.CompanyA, "A-after-delete");
        await Task.Delay(200);
        harness.SinkB.Count.Should().Be(beforeB,
            "an event for the deleted tenant must be dropped, never cross-routed into B");
        harness.SinkA.Received.Should().NotContain(e => e.Message == "A-after-delete",
            "A's pipeline is gone — its post-delete event reaches no sink");
    }

    // ── Demo-mode tagging — Steve's hard requirement ─────────────────────

    /// <summary>
    /// In demo mode EVERY emitted event — both tenants — carries the demo watermark
    /// (LicenseTier=Demo + LicenseDemoSource=IssuedDemo). When demo mode is off, none do.
    /// </summary>
    [Fact]
    public async Task DemoMode_TagsEveryEvent_BothTenants_WithIssuedDemoWatermark()
    {
        await using var harness = await MultiTenantHarness.StartAsync(demoActive: true);

        await harness.PushAsync(MultiTenantHarness.CompanyA, "a-1");
        await harness.PushAsync(MultiTenantHarness.CompanyA, "a-2");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "b-1");

        harness.SinkA.AllCarryDemoWatermark(harness.DemoSourceName).Should().BeTrue(
            "every event in demo mode carries the watermark — Company A");
        harness.SinkB.AllCarryDemoWatermark(harness.DemoSourceName).Should().BeTrue(
            "every event in demo mode carries the watermark — Company B");
    }

    /// <summary>When demo mode is off, no event carries the watermark — the tag is demo-only.</summary>
    [Fact]
    public async Task NonDemoMode_TagsNoEvent()
    {
        await using var harness = await MultiTenantHarness.StartAsync(demoActive: false);

        await harness.PushAsync(MultiTenantHarness.CompanyA, "a-1");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "b-1");

        harness.SinkA.NoneCarryDemoWatermark().Should().BeTrue("no watermark when demo mode is off — A");
        harness.SinkB.NoneCarryDemoWatermark().Should().BeTrue("no watermark when demo mode is off — B");
    }
}
