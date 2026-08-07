using System.Threading;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MMP.Herald.Licensing;

namespace Herald.RestApi.FakeServer.Endpoints;

/// <summary>
/// Maps <c>POST /api/system/license/activate</c> — the waiting → activated
/// transition the SPA calls with a client-submitted license token.
/// </summary>
/// <remarks>
/// <para>
/// The server boots WAITING: no license, tenancy locked to the default tenant.
/// A client posts a token; <see cref="ILicenseActivation.Activate(string)"/>
/// verifies it, and on success the host swaps its edition envelope and brings up
/// any gated tenants. From that point the activated license drives every paid gate.
/// </para>
/// <para>
/// The OSS host wires the <see cref="WaitingLicenseActivation"/> stub, which has no
/// verifier and always returns <see cref="ActivationOutcome.NotConfigured(string)"/>
/// — so a posted token gets a clean 400 "server stays waiting" rather than a 500.
/// A paid host wires the engine activation service against the SAME
/// <see cref="ILicenseActivation"/> interface; this endpoint is identical either way.
/// </para>
/// <para>
/// On success the endpoint returns 200 with the activated product + capability
/// summary. On failure it returns a 400 ProblemDetails carrying the classified
/// licensing error code and an operator-facing message. The activation service never
/// throws; the <see cref="ActivationOutcome"/> is the contract this endpoint maps to
/// an HTTP response.
/// </para>
/// </remarks>
internal static class LicenseActivationEndpoints
{
    // Stable ProblemDetails `type` anchor base. The activation error code (a string
    // from the documented ActivationOutcome vocabulary) is appended as a fragment so a
    // client can branch on the code without parsing the human-facing detail string.
    private const string LicensingProblemAnchorBase =
        "https://herald.mmpworks.com/problems/licensing";

    internal static IEndpointRouteBuilder MapLicenseActivationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/system/license/activate", async (
            LicenseActivationRequest request,
            ILicenseActivation activation,
            LivePipelineHost liveHost,
            EditionCapabilityState edition,
            CancellationToken ct) =>
        {
            ct.ThrowIfCancellationRequested();

            var result = activation.Activate(request.Token);
            if (!result.IsActivated)
            {
                return ActivationFailureProblem(result);
            }

            var license = result.License!;

            // Swap the edition envelope to the activated edition BEFORE bringing tenants
            // up. This is the fix for the reload-drops-to-locked-gate defect: the boot
            // probe (GET /api/system/edition-capabilities) and the admin summary both read
            // this holder, so once it reports Pro / paidSurfacesAvailable:true a browser
            // reload re-runs the probe and stays unlocked, and every tenant's edition reads
            // the activated label. The features are the capabilities the verified token
            // granted — exactly what the SPA gates its paid surfaces on.
            edition.Activate(license.Edition, ActivatedFeatures(license));

            // Activation seeded the cap-set + installed the admission policy (paid host).
            // Tenants that were gated at boot (a waiting server skipped them) are now
            // admissible, so bring them up in this same request — the SPA's "submit token →
            // companies go live" moment. Already-live tenants are untouched; still-gated
            // ones stay skipped fail-closed. The brought-up list rides in the response so
            // the SPA knows what the token unlocked without a follow-up GET. On the OSS host
            // the stub never activates, so this branch is unreachable there.
            var broughtUp = await liveHost.BringUpPendingTenantsAsync(ct).ConfigureAwait(false);

            return Results.Ok(new LicenseActivationResponse(
                Product: license.Product,
                Edition: license.Edition,
                Capabilities: ActivatedFeatures(license),
                ActivatedTenants: broughtUp));
        })
        .WithTags("System");

        return app;
    }

    // The capability set the verified license granted, as a stable array. One source
    // for both the edition envelope (which the boot probe + admin summary read) and the
    // activation response (which the SPA reads), so the two never disagree on what the
    // token unlocked. Empty when the snapshot carried no caps.
    private static string[] ActivatedFeatures(LicenseSnapshot license) =>
        System.Linq.Enumerable.ToArray(license.Capabilities);

    // Every activation failure is a problem with the submitted token (or an unconfigured
    // host), so it maps to 400. The classified code + message ride in the ProblemDetails
    // so the SPA can show the operator exactly what to fix. Kept as a small helper so the
    // endpoint body stays a single read.
    private static IResult ActivationFailureProblem(ActivationOutcome result)
    {
        var code = result.ErrorCode ?? "Malformed";
        return Results.Problem(
            title: "License activation failed",
            detail: result.Message,
            statusCode: StatusCodes.Status400BadRequest,
            type: $"{LicensingProblemAnchorBase}#{code}",
            extensions: new System.Collections.Generic.Dictionary<string, object?>
            {
                ["licensingErrorCode"] = code,
            });
    }
}

/// <summary>Body for <c>POST /api/system/license/activate</c>.</summary>
/// <param name="Token">The client-submitted license token string.</param>
public sealed record LicenseActivationRequest(string Token);

/// <summary>Success body for <c>POST /api/system/license/activate</c>.</summary>
/// <param name="Product">The verified token's product (e.g. <c>herald-pro</c>).</param>
/// <param name="Edition">The verified token's edition (e.g. <c>pro</c>).</param>
/// <param name="Capabilities">The capability set the activated license granted.</param>
/// <param name="ActivatedTenants">
/// The tenants that came live on THIS activation — the gated companies the token unlocked.
/// Empty for a single-tenant demo (the seed tenant was already live before activation).
/// </param>
public sealed record LicenseActivationResponse(
    string Product,
    string Edition,
    System.Collections.Generic.IReadOnlyList<string> Capabilities,
    System.Collections.Generic.IReadOnlyList<string> ActivatedTenants);
