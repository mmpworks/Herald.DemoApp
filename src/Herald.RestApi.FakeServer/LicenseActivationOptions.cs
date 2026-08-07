using System;
using System.Collections.Generic;

namespace Herald.RestApi.FakeServer;

/// <summary>
/// Host configuration for the license-activation endpoint
/// (<c>POST /api/system/license/activate</c>). The host owns the trust
/// decision: it supplies the trusted-key map the verifier checks a submitted
/// token against, plus the set of products this server accepts.
/// </summary>
/// <remarks>
/// <para>
/// The default is an EMPTY trusted-key map. A FakeServer that ships no demo
/// credential cannot verify any token, so it stays in the waiting state — the
/// honest Community default. The real demo token + its trusted kid are a later
/// wave held on Steve's go-ahead; when that lands, the demo host fills
/// <see cref="TrustedKeys"/> with the demo public key and the activation flow
/// works end-to-end with the shipped credential.
/// </para>
/// <para>
/// Tests fill <see cref="TrustedKeys"/> with an ephemeral Ed25519 public key and
/// mint a matching token, exercising the full waiting → activated transition
/// without any shipped secret.
/// </para>
/// </remarks>
public sealed class LicenseActivationOptions
{
    /// <summary>
    /// Trusted-key map (<c>kid</c> → raw 32-byte Ed25519 public key). The
    /// verifier rejects any submitted token whose <c>kid</c> is absent from this
    /// map. Empty by default — an empty map means the server can verify nothing
    /// and stays waiting.
    /// </summary>
    public IDictionary<string, byte[]> TrustedKeys { get; } =
        new Dictionary<string, byte[]>(StringComparer.Ordinal);

    /// <summary>
    /// The <c>prd</c> values this server accepts. A submitted token for a
    /// different product is rejected with a product-not-accepted result.
    /// Defaults to the single Pro product.
    /// </summary>
    public IList<string> AcceptedProducts { get; } = new List<string> { "herald-pro" };

    /// <summary>
    /// Diagnostic name used in activation error messages so an operator can tell
    /// which server rejected a token. Defaults to the demo tool's name.
    /// </summary>
    public string CallerName { get; set; } = "Herald.DemoApp";
}
