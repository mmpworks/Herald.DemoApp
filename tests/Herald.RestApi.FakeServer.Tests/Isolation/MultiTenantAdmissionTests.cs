using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Demo;
using MMP.Herald;
using MMP.Herald.Licensing;
using MMP.Herald.Quick;
using MMP.Licensing;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Isolation;

/// <summary>
/// The licensing → per-tenant-host link: the additional (non-seed) tenants of the
/// two-tenant proof are gated on the live <c>multi-tenant</c> grant. A waiting server
/// rejects them at admission so only the seed pipeline comes up; activating a
/// multi-tenant token unlocks them, and they come up over the SAME shared bootstrap.
/// </summary>
/// <remarks>
/// These tests mutate the process-global Herald.OSS capability statics + the installed
/// admission policy, so they run in the non-parallel <c>HeraldVersionGlobalState</c>
/// collection and restore the statics on dispose — same discipline as
/// <c>LicenseActivationEndpointTests</c>.
/// </remarks>
[Collection(HeraldVersionGlobalStateCollection.Name)]
public sealed class MultiTenantAdmissionTests : IDisposable
{
    private readonly Action<string> _originalPolicy = HeraldTenant.TenantAdmissionPolicy;

    public void Dispose()
    {
        HeraldTenant.TenantAdmissionPolicy = _originalPolicy;
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        HeraldVersion.CapabilityResolver = null!;
    }

    [Fact]
    public async Task WaitingServer_RejectsAdditionalTenants_OnlySeedComesUp()
    {
        // Waiting: empty cap-set + the license-aware admission policy installed.
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        LicenseAwareTenantAdmissionPolicy.InstallFromCurrentCapabilities();

        await using var harness = await AdmissionHarness.StartAsync(seedTenant: "acme");

        // The seed tenant (acme) is the demo's own tenant — always admissible — so it
        // comes up even on a waiting server. The two ADDITIONAL tenants are gated and
        // rejected, so they do NOT come up.
        harness.Host.LiveTenants.Should().BeEquivalentTo(new[] { "acme" },
            "a waiting server admits only the seed tenant; the additional tenants are license-gated");
    }

    [Fact]
    public async Task ActivatedMultiTenantToken_UnlocksAdditionalTenants()
    {
        // Activate a token that grants multi-tenant via the public LicenseTokenFormatV2
        // surface, exactly as Max's tests + a future demo host do.
        using var minter = new EphemeralTokenMinter("isolation-test-kid");
        var activation = new LicenseActivationService(
            kidMap: new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["isolation-test-kid"] = minter.PublicKey },
            acceptedProducts: new[] { "herald-pro" },
            callerName: "isolation-test");

        var token = minter.MintProToken(EditionCapabilityPresets.MultiTenant);
        activation.Activate(token).IsActivated.Should().BeTrue("the minted multi-tenant token must verify");

        await using var harness = await AdmissionHarness.StartAsync(seedTenant: "acme");

        // With the grant live, the additional tenants are admitted and come up over the
        // same shared bootstrap — alongside the seed.
        harness.Host.LiveTenants.Should().BeEquivalentTo(
            new[] { "acme", AdmissionHarness.CompanyA, AdmissionHarness.CompanyB },
            "activating a multi-tenant token unlocks the additional tenants at the admission gate");
    }
}
