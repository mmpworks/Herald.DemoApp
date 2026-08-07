using MMP.Herald.Licensing;

namespace Herald.RestApi.FakeServer;

/// <summary>
/// The OSS host's <see cref="ILicenseActivation"/>: a host with no verifier. It
/// carries no trusted-key map, no crypto, no NSec — so it can verify nothing and
/// stays in the waiting state forever. Every <see cref="Activate(string)"/> call
/// returns <see cref="ActivationOutcome.NotConfigured(string)"/>, the honest
/// Community default.
/// </summary>
/// <remarks>
/// <para>
/// <b>Same observable behavior as an unconfigured engine.</b> The paid engine
/// (<c>MMP.Licensing.LicenseActivationService</c>) returns the same
/// <c>NotConfigured</c> outcome when its trusted-key map is empty. So the SPA's
/// activation flow is satisfied identically: the route exists, a posted token gets a
/// clean 4xx with a "server stays waiting" message, and no 500 ever surfaces. The
/// difference is purely that the OSS host has no verifier to configure — there is no
/// path here that runs Ed25519, touches libsodium, or reaches the engine IL. That is
/// why dropping the engine reference from the OSS package is safe: this stub is the
/// only <see cref="ILicenseActivation"/> the OSS host needs.
/// </para>
/// <para>
/// A host that wants real activation (the paid build) registers the engine
/// <c>LicenseActivationService</c> against <see cref="ILicenseActivation"/> instead of
/// this stub. The host code that reads the interface — the activation endpoint and the
/// demo-watermark tagger — is identical either way.
/// </para>
/// </remarks>
internal sealed class WaitingLicenseActivation : ILicenseActivation
{
    private const string WaitingMessage =
        "This server has no demo credential configured, so it stays in the waiting state. " +
        "The Community demo runs single-tenant with no license required.";

    /// <summary>Always <see langword="null"/> — this host never activates a license.</summary>
    public LicenseSnapshot? ActiveLicense => null;

    /// <summary>
    /// Always returns <see cref="ActivationOutcome.NotConfigured(string)"/>: with no
    /// verifier, no submitted token can be accepted. The endpoint maps this to a clean
    /// 4xx so the SPA shows the waiting message rather than a stack trace.
    /// </summary>
    public ActivationOutcome Activate(string token) =>
        ActivationOutcome.NotConfigured(WaitingMessage);
}
