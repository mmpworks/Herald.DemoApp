using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using MMP.Herald;
using MMP.Herald.Licensing;
using MMP.Herald.Quick;
using MMP.Licensing;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Isolation;

/// <summary>
/// Wave-3 — the coordinator's tenant-aware dispatch. These drive the REAL
/// <see cref="PipelineRebuildCoordinator"/> (not the host directly) over the
/// two-tenant harness, so each claim is read off the actual live pipelines the
/// coordinator routed to:
/// <list type="bullet">
///   <item><description>A config mutation on Company A rebuilds ONLY A's pipeline; B is untouched.</description></item>
///   <item><description>A runtime-irrelevant (categories-only) mutation rebuilds nothing — seed/any tenant behaviour unchanged.</description></item>
///   <item><description>A delete on Company A tears down ONLY A's pipeline; B is untouched.</description></item>
///   <item><description>On a WAITING server, a non-seed mutation/delete is reported not-applied (no live pipeline), never silently applied.</description></item>
/// </list>
/// </summary>
/// <remarks>
/// A coordinator-driven rebuild runs the PRODUCTION translation
/// (<see cref="PipelineBootstrapToBuilder.BuildWithEnrichers"/>), which does NOT re-attach
/// the test capture-sink bridge — the bridge is a boot-time per-tenant leaf. So the
/// positive signal "A was the tenant rebuilt" is that A's capture sink STOPS receiving
/// after the swap (its bridge was dropped by the production rebuild), while B's capture
/// sink — never rebuilt — keeps receiving. That differential is exactly what proves the
/// coordinator routed to A and left B alone, rather than rebuilding nothing or the wrong
/// tenant.
/// </remarks>
public sealed class PipelineRebuildCoordinatorTenantRoutingTests
{
    [Fact]
    public async Task MutatingCompanyA_RebuildsOnlyA_LeavesBUntouched()
    {
        await using var harness = await MultiTenantHarness.StartAsync();
        var coordinator = harness.NewCoordinator();

        // Baseline: both capture sinks flow.
        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-before");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-before");
        harness.SinkA.Count.Should().Be(1);
        harness.SinkB.Count.Should().Be(1);

        // Mutate A's config: a runtime-relevant change (raise the min level) so the
        // coordinator's diff requires a rebuild. before == A's current bootstrap.
        var before = harness.BootstrapFor(MultiTenantHarness.CompanyA);
        var after = before with { MinimumLevel = "Information" };

        await coordinator.OnBootstrapMutatedAsync(
            new TenantId(MultiTenantHarness.CompanyA), new PipelineId("default"),
            before, after, CancellationToken.None);

        // Both tenants are still live — A was rebuilt in place, not removed.
        harness.Host.LiveTenants.Should().BeEquivalentTo(
            new[] { MultiTenantHarness.CompanyA, MultiTenantHarness.CompanyB },
            "a rebuild swaps A's pipeline in place; it does not change the live-tenant set");

        // A was the tenant rebuilt: its capture bridge was dropped by the production
        // rebuild, so A's events no longer reach A's capture sink.
        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-after");
        harness.SinkA.Received.Should().NotContain(e => e.Message == "A-after",
            "A's pipeline was rebuilt — the test capture bridge is not re-attached by the production rebuild");

        // B was NOT touched: its pipeline + capture bridge are intact, so B keeps flowing.
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-after");
        harness.SinkB.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "B-before", "B-after" },
            "rebuilding A must leave B's pipeline + capture sink fully operational");
    }

    [Fact]
    public async Task RuntimeIrrelevantMutation_RebuildsNothing_BehaviourUnchanged()
    {
        await using var harness = await MultiTenantHarness.StartAsync();
        var coordinator = harness.NewCoordinator();

        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-1");
        harness.SinkA.Count.Should().Be(1);

        // Categories-only diff: pass-through structured JSON, no runtime impact. The
        // coordinator must skip the rebuild, so A's capture bridge stays attached.
        var before = harness.BootstrapFor(MultiTenantHarness.CompanyA);
        var after = before with { Categories = new[] { "billing", "auth" } };

        await coordinator.OnBootstrapMutatedAsync(
            new TenantId(MultiTenantHarness.CompanyA), new PipelineId("default"),
            before, after, CancellationToken.None);

        // No rebuild happened: A's original pipeline (with its capture bridge) still flows.
        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-2");
        harness.SinkA.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "A-1", "A-2" },
            "a categories-only mutation is runtime-irrelevant — the coordinator must not rebuild");
    }

    [Fact]
    public async Task DeletingCompanyA_TearsDownOnlyA_LeavesBOperational()
    {
        await using var harness = await MultiTenantHarness.StartAsync();
        var coordinator = harness.NewCoordinator();

        await harness.PushAsync(MultiTenantHarness.CompanyA, "A-1");
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-1");

        // Delete A through the coordinator's delete verb.
        await coordinator.OnPipelineDeletedAsync(
            new TenantId(MultiTenantHarness.CompanyA), new PipelineId("default"), CancellationToken.None);

        // Only B remains live — A's pipeline was cascade-removed.
        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { MultiTenantHarness.CompanyB },
            "deleting A through the coordinator removes only A's live pipeline");

        // B is fully operational after A's deletion.
        await harness.PushAsync(MultiTenantHarness.CompanyB, "B-after-delete");
        harness.SinkB.Received.Select(e => e.Message)
            .Should().BeEquivalentTo(new[] { "B-1", "B-after-delete" },
            "deleting A must leave B fully operational");

        // An event for the deleted A is dropped, never cross-routed into B.
        var beforeB = harness.SinkB.Count;
        harness.PushNoWait(MultiTenantHarness.CompanyA, "A-after-delete");
        harness.Pump();
        harness.SinkB.Count.Should().Be(beforeB,
            "an event for the deleted tenant must be dropped, never cross-routed into B");
    }

    [Fact]
    public async Task DeletingAbsentTenant_IsBenignNoOp()
    {
        await using var harness = await MultiTenantHarness.StartAsync();
        var coordinator = harness.NewCoordinator();

        // A tenant that was never brought up has no live pipeline; deleting it must not
        // throw and must not disturb the live tenants.
        await coordinator.OnPipelineDeletedAsync(
            new TenantId("ghost-tenant"), new PipelineId("default"), CancellationToken.None);

        harness.Host.LiveTenants.Should().BeEquivalentTo(
            new[] { MultiTenantHarness.CompanyA, MultiTenantHarness.CompanyB },
            "deleting a tenant with no live pipeline is a benign no-op");
    }
}

/// <summary>
/// The admission seam under coordinator dispatch: on a WAITING server, a non-seed tenant
/// never entered the live host's map, so a coordinator mutation/delete on it is reported
/// not-applied — never silently applied past the gate. The seed tenant, always admissible,
/// is unaffected.
/// </summary>
/// <remarks>
/// Mutates the process-global Herald.OSS capability statics + the installed admission
/// policy, so it runs in the non-parallel <c>HeraldVersionGlobalState</c> collection and
/// restores the statics on dispose — same discipline as <see cref="MultiTenantAdmissionTests"/>.
/// </remarks>
[Collection(HeraldVersionGlobalStateCollection.Name)]
public sealed class PipelineRebuildCoordinatorAdmissionTests : IDisposable
{
    private readonly Action<string> _originalPolicy = HeraldTenant.TenantAdmissionPolicy;

    public void Dispose()
    {
        HeraldTenant.TenantAdmissionPolicy = _originalPolicy;
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        HeraldVersion.CapabilityResolver = null!;
    }

    [Fact]
    public async Task WaitingServer_NonSeedMutation_IsNotSilentlyApplied()
    {
        // Waiting: empty cap-set + the license-aware admission policy installed.
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        LicenseAwareTenantAdmissionPolicy.InstallFromCurrentCapabilities();

        await using var harness = await AdmissionHarness.StartAsync(seedTenant: "acme");
        var coordinator = harness.NewCoordinator();

        // Only the seed came up; the non-seed Company A was rejected at the admission gate.
        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { "acme" });

        // A coordinator mutation targeting the rejected non-seed tenant finds no live
        // pipeline to swap. It must NOT bring one up (that would bypass the gate) — the
        // live-tenant set stays exactly the seed.
        var before = harness.BootstrapFor(AdmissionHarness.CompanyA);
        var after = before with { MinimumLevel = "Information" };

        await coordinator.OnBootstrapMutatedAsync(
            new TenantId(AdmissionHarness.CompanyA), new PipelineId("default"),
            before, after, CancellationToken.None);

        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { "acme" },
            "a mutation on a tenant the admission gate rejected must not be silently applied — "
            + "the coordinator finds no live pipeline and brings none up");

        // A delete on the same rejected tenant is likewise a benign no-op.
        await coordinator.OnPipelineDeletedAsync(
            new TenantId(AdmissionHarness.CompanyA), new PipelineId("default"), CancellationToken.None);

        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { "acme" },
            "deleting a never-admitted tenant removes nothing");
    }

    [Fact]
    public async Task WaitingServer_SeedMutation_IsUnchanged()
    {
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        LicenseAwareTenantAdmissionPolicy.InstallFromCurrentCapabilities();

        await using var harness = await AdmissionHarness.StartAsync(seedTenant: "acme");
        var coordinator = harness.NewCoordinator();

        // The seed (acme) is always admissible — it is live even on a waiting server.
        harness.Host.LiveTenants.Should().Contain("acme");

        // A mutation on the seed rebuilds the seed's pipeline in place; the seed stays
        // live and no other tenant is brought up. Seed behaviour is unchanged from the
        // pre-Wave-3 seed-only coordinator.
        var before = harness.BootstrapFor("acme");
        var after = before with { MinimumLevel = "Information" };

        await coordinator.OnBootstrapMutatedAsync(
            new TenantId("acme"), new PipelineId("default"),
            before, after, CancellationToken.None);

        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { "acme" },
            "the seed tenant rebuilds in place on a waiting server, exactly as before Wave 3");
    }
}
