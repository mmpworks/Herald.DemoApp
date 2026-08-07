using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using MMP.Herald;
using MMP.Herald.Licensing;
using MMP.Herald.Quick;
using MMP.Licensing;
using NSec.Cryptography;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pins the waiting → activated transition through the live FakeServer process:
/// <c>POST /api/system/license/activate</c> verifies a client-submitted token,
/// seeds the process capability set, and installs the license-aware tenant
/// admission policy. The bug this guards is the Herald.OSS type-identity split:
/// if the FakeServer carried two Herald.OSS copies, the activation endpoint
/// (running through MMP.Licensing) would seed one copy's
/// <see cref="HeraldVersion"/> / <see cref="HeraldTenant"/> statics while the
/// pipeline gate read the other, so the seeded grant would never be visible.
/// These tests read the gate from the SAME statics the endpoint seeds — that
/// only agrees when the process has ONE Herald.OSS identity.
/// </summary>
/// <remarks>
/// <para>
/// The token is minted with an ephemeral Ed25519 keypair through the public
/// <see cref="LicenseTokenFormatV2"/> surface — no shipped demo credential. The
/// host's trusted-key map is filled with the matching public key per test, which
/// is exactly the seam a future demo host fills with the real demo key.
/// </para>
/// <para>
/// The tests mutate the process-global capability statics, so they run in the
/// non-parallel <c>HeraldVersionGlobalState</c> collection and restore the
/// statics on dispose.
/// </para>
/// </remarks>
[Collection(HeraldVersionGlobalStateCollection.Name)]
public sealed class LicenseActivationEndpointTests : IDisposable
{
    private const string Kid = "fakeserver-test-2026";
    private const string NonDefaultTenant = "acme";

    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web);

    // Snapshot the process-global statics so a failed assertion mid-test can't
    // leak an activated cap-set or an installed policy into a sibling test.
    private readonly Action<string> _originalPolicy = HeraldTenant.TenantAdmissionPolicy;

    public void Dispose()
    {
        HeraldTenant.TenantAdmissionPolicy = _originalPolicy;
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
        HeraldVersion.CapabilityResolver = null!;
    }

    [Fact]
    public async Task Server_boots_waiting_so_non_default_tenant_is_locked()
    {
        EmptyCaps();
        await using var factory = NewFactory(trustedKey: null);
        // Force the host to start so the boot-time admission-policy installer runs.
        _ = factory.NewClient();

        var act = () => HeraldTenant.TenantAdmissionPolicy(NonDefaultTenant);
        act.Should().Throw<HeraldLicenseException>(
            "the server boots waiting with an empty cap-set, so the installed policy locks tenancy");
    }

    [Fact]
    public async Task Activate_with_multi_tenant_token_unlocks_tenancy()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var factory = NewFactory(trustedKey: (Kid, minter.PublicKey));
        using var client = factory.NewClient();

        var token = minter.MintProToken(EditionCapabilityPresets.MultiTenant);
        var response = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        body.GetProperty("product").GetString().Should().Be("herald-pro");

        // The gate the test reads is the gate the endpoint seeded — only true with
        // ONE Herald.OSS identity in the process.
        var act = () => HeraldTenant.TenantAdmissionPolicy(NonDefaultTenant);
        act.Should().NotThrow(
            "activation seeded the multi-tenant grant onto the same statics the gate reads");
    }

    [Fact]
    public async Task Activate_with_invalid_token_stays_locked()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var factory = NewFactory(trustedKey: (Kid, minter.PublicKey));
        using var client = factory.NewClient();

        var response = await client.PostAsJsonAsync(
            "/api/system/license/activate",
            new { token = minter.MintTokenWithCorruptSignature() },
            Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var act = () => HeraldTenant.TenantAdmissionPolicy(NonDefaultTenant);
        act.Should().Throw<HeraldLicenseException>(
            "a token that fails verification must not unlock tenancy");
    }

    [Fact]
    public async Task Activate_with_absent_token_stays_locked()
    {
        EmptyCaps();
        await using var factory = NewFactory(trustedKey: null);
        using var client = factory.NewClient();

        var response = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token = "   " }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var act = () => HeraldTenant.TenantAdmissionPolicy(NonDefaultTenant);
        act.Should().Throw<HeraldLicenseException>(
            "an empty submission leaves the server waiting");
    }

    // --- Activation-service hardening (Max flagged): empty trusted-key map ---

    [Fact]
    public async Task Activate_with_empty_kid_map_returns_clean_400_not_500()
    {
        // A host that ships no demo credential has an EMPTY trusted-key map (the default).
        // The verifier constructor throws ArgumentException on an empty map BEFORE the
        // HeraldLicenseException catch — so a non-empty token submission used to surface as
        // an unhandled 500. The guard classifies it as a clean activation failure.
        EmptyCaps();
        await using var factory = NewFactory(trustedKey: null); // empty kid-map
        using var client = factory.NewClient();

        // A non-empty, well-formed-looking token so the service reaches the verifier
        // construction (the empty-token short-circuit does NOT fire).
        var response = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token = "MMP-LIC-v2.not-a-real-token.sig" }, Json);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "an empty trusted-key map is a host misconfiguration that must return a clean 400, not a 500");

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        problem.GetProperty("licensingErrorCode").GetString().Should().Be("KidUnknown");

        var act = () => HeraldTenant.TenantAdmissionPolicy(NonDefaultTenant);
        act.Should().Throw<HeraldLicenseException>(
            "a server that cannot verify anything stays waiting");
    }

    // --- D1: activation updates the edition envelope + survives a reload ---

    [Fact]
    public async Task Edition_capabilities_reports_Community_before_activation()
    {
        EmptyCaps();
        await using var factory = NewFactory(trustedKey: null);
        using var client = factory.NewClient();

        var envelope = await client.GetFromJsonAsync<JsonElement>(
            "/api/system/edition-capabilities", Json);

        envelope.GetProperty("edition").GetString().Should().Be("Community");
        envelope.GetProperty("paidSurfacesAvailable").GetBoolean().Should().BeFalse(
            "an unactivated server is the Community default — the locked gate");
    }

    [Fact]
    public async Task Activate_flips_edition_capabilities_to_Pro_and_survives_a_reload()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        await using var factory = NewFactory(trustedKey: (Kid, minter.PublicKey));
        using var client = factory.NewClient();

        // Boot probe (the SPA's first read on mount) — locked.
        var beforeProbe = await client.GetFromJsonAsync<JsonElement>(
            "/api/system/edition-capabilities", Json);
        beforeProbe.GetProperty("paidSurfacesAvailable").GetBoolean().Should().BeFalse();

        var token = minter.MintProToken(EditionCapabilityPresets.MultiTenant);
        var activate = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token }, Json);
        activate.StatusCode.Should().Be(HttpStatusCode.OK);

        // First post-activation probe — Pro, paid surfaces on.
        var afterProbe = await client.GetFromJsonAsync<JsonElement>(
            "/api/system/edition-capabilities", Json);
        afterProbe.GetProperty("edition").GetString().Should().Be("Pro");
        afterProbe.GetProperty("paidSurfacesAvailable").GetBoolean().Should().BeTrue();

        // SIMULATED RELOAD: the browser re-runs the boot probe against the SAME
        // process. The activation is session state the holder keeps, so the second
        // probe stays unlocked rather than dropping to the locked gate.
        var reloadProbe = await client.GetFromJsonAsync<JsonElement>(
            "/api/system/edition-capabilities", Json);
        reloadProbe.GetProperty("edition").GetString().Should().Be("Pro");
        reloadProbe.GetProperty("paidSurfacesAvailable").GetBoolean().Should().BeTrue(
            "activation is held for the life of the process, so a reload stays unlocked");
    }

    [Fact]
    public async Task Activate_flips_admin_summary_tenant_edition_to_Pro()
    {
        EmptyCaps();
        using var minter = new EphemeralTokenMinter(Kid);
        // Demo mode ON so the seeder lays down tenants the admin summary can list — the
        // edition label is what this test asserts, not the gate, so the static admin
        // principal demo path is the right host shape here.
        await using var factory = NewDemoFactory(trustedKey: (Kid, minter.PublicKey));
        using var client = factory.NewClient();

        // Before activation every tenant reads Community.
        var before = await GetTenantEditionsAsync(client);
        before.Should().NotBeEmpty("demo mode seeds tenants the admin summary lists");
        before.Should().OnlyContain(e => e == "Community");

        var token = minter.MintProToken(EditionCapabilityPresets.MultiTenant);
        var activate = await client.PostAsJsonAsync(
            "/api/system/license/activate", new { token }, Json);
        activate.StatusCode.Should().Be(HttpStatusCode.OK);

        // After activation the admin summary reads the activated edition — the
        // same holder the boot probe reads, so the two never disagree.
        var after = await GetTenantEditionsAsync(client);
        after.Should().NotBeEmpty();
        after.Should().OnlyContain(e => e == "Pro",
            "the admin summary reads the same edition holder activation updates");
    }

    private static async Task<string[]> GetTenantEditionsAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>("/api/admin/tenants", Json);
        return body.GetProperty("tenants").EnumerateArray()
            .Select(t => t.GetProperty("edition").GetString() ?? string.Empty)
            .ToArray();
    }

    private static FakeServerFactory NewFactory((string Kid, byte[] PublicKey)? trustedKey) =>
        new(opts =>
        {
            opts.Demo.PrintStartupBanner = false;
            opts.Demo.EnableSyntheticLogFeed = false;
            if (trustedKey is { } key)
            {
                opts.LicenseActivation.TrustedKeys[key.Kid] = key.PublicKey;
            }
        });

    // Demo-mode variant: seeds tenants so the admin summary has rows to read. Used by the
    // edition-label test, which asserts the per-tenant edition rather than the gate.
    private static FakeServerFactory NewDemoFactory((string Kid, byte[] PublicKey)? trustedKey) =>
        new(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.PrintStartupBanner = false;
            opts.Demo.EnableSyntheticLogFeed = false;
            if (trustedKey is { } key)
            {
                opts.LicenseActivation.TrustedKeys[key.Kid] = key.PublicKey;
            }
        });

    private static void EmptyCaps() =>
        HeraldVersion.ReplaceCurrentCapabilities(new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// Serialises every test that mutates the process-global Herald.OSS capability
/// statics (<see cref="HeraldVersion"/> / <see cref="HeraldTenant"/>). xUnit runs
/// one collection's classes without overlap, so these tests never race each
/// other's seed-then-read of the shared static state. Mirrors the same-named
/// collection in MMP.Licensing.Tests, scoped to this assembly.
/// </summary>
[CollectionDefinition(Name)]
public sealed class HeraldVersionGlobalStateCollection
{
    public const string Name = "HeraldVersionGlobalState";
}

/// <summary>
/// Mints v2 license tokens with an ephemeral Ed25519 keypair using only the
/// public <see cref="LicenseTokenFormatV2"/> surface. The two-pass encode keeps
/// the signing input byte-identical to what the verifier checks: encode once
/// with a placeholder signature to obtain the canonical payload segment, sign
/// that segment, then re-encode with the real signature.
/// </summary>
internal sealed class EphemeralTokenMinter : IDisposable
{
    private readonly Key _key;
    private readonly string _kid;

    public EphemeralTokenMinter(string kid)
    {
        _key = Key.Create(SignatureAlgorithm.Ed25519, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        PublicKey = _key.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        _kid = kid;
    }

    public byte[] PublicKey { get; }

    public string MintProToken(params string[] capabilities)
    {
        var payload = new LicenseTokenFormatV2.Payload(
            CustomerId: "fakeserver-test",
            Product: "herald-pro",
            Edition: "pro",
            Flavor: "pro-25svc",
            IssuedAt: DateTimeOffset.UtcNow,
            Expiry: DateTimeOffset.UtcNow.AddYears(1),
            Issuer: "mmpworks-test",
            KeyId: _kid,
            Capabilities: capabilities);

        return Sign(payload);
    }

    public string MintTokenWithCorruptSignature()
    {
        var token = MintProToken();
        var dot = token.LastIndexOf('.');
        var sig = token.Substring(dot + 1);
        var flipped = sig[0] == 'A' ? 'B' : 'A';
        return token.Substring(0, dot + 1) + flipped + sig.Substring(1);
    }

    // Two-pass encode so the signed bytes match the verifier's signing input
    // exactly without reaching the engine's private serializer.
    private string Sign(LicenseTokenFormatV2.Payload payload)
    {
        var placeholder = new byte[64];
        var firstPass = LicenseTokenFormatV2.Encode(payload, placeholder);
        var segment = SegmentOf(firstPass);
        var signature = SignatureAlgorithm.Ed25519.Sign(
            _key, LicenseTokenFormatV2.GetSigningInput(segment));
        return LicenseTokenFormatV2.Encode(payload, signature);
    }

    private static string SegmentOf(string token)
    {
        var body = token.Substring(LicenseTokenFormatV2.Prefix.Length);
        return body.Substring(0, body.IndexOf('.'));
    }

    public void Dispose() => _key.Dispose();
}
