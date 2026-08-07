using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using MMP.Herald.Licensing;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests;

/// <summary>
/// Pins the OSS host's activation behavior. The OSS DemoApp ships the
/// <see cref="WaitingLicenseActivation"/> stub against the <see cref="ILicenseActivation"/>
/// seam — no verifier, no engine, no crypto. This is the standing regression test for the
/// 2026-06 engine sever: it proves the activation FLOW still works (the route exists and
/// returns a clean classified outcome) without any licensing engine in the package.
/// </summary>
/// <remarks>
/// Replaces the engine-coupled <c>LicenseActivationEndpointTests</c> (which minted real
/// Ed25519 tokens) for the OSS test project. Those engine tests moved to the paid-host
/// follow-on. These tests need no global Herald.OSS capability-static management because the
/// stub never seeds capabilities — it simply never activates.
/// </remarks>
public sealed class WaitingLicenseActivationTests
{
    [Fact]
    public async Task Stub_is_wired_against_the_contracts_seam()
    {
        // The OSS host must resolve ILicenseActivation to the waiting stub — not the engine
        // service (which is no longer referenced). If the DI ever rebinds this to something
        // that drags the engine back in, this fails.
        await using var factory = new FakeServerFactory();

        var activation = factory.Services.GetRequiredService<ILicenseActivation>();

        activation.Should().BeOfType<WaitingLicenseActivation>(
            "the OSS host ships the no-verifier stub, not the engine activation service");
    }

    [Fact]
    public void Stub_never_activates_and_holds_no_active_license()
    {
        var stub = new WaitingLicenseActivation();

        stub.ActiveLicense.Should().BeNull("the OSS host has no verifier, so it never activates");

        var outcome = stub.Activate("any-token-at-all");

        outcome.IsActivated.Should().BeFalse();
        outcome.License.Should().BeNull();
        outcome.ErrorCode.Should().Be(ActivationOutcome.NotConfiguredCode);
        outcome.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Activate_endpoint_returns_clean_400_NotConfigured_for_any_token()
    {
        // The honest Community default: posting a token to an OSS host that cannot verify
        // anything returns a classified 400 — never a 500, never a stack trace. This is the
        // observable behavior a paid-edition unconfigured engine also produces, so the SPA's
        // activation flow is satisfied identically whether or not a verifier is present.
        await using var factory = new FakeServerFactory();
        var client = factory.NewClient();

        var response = await client.PostAsJsonAsync(
            "/api/system/license/activate",
            new { token = "this-is-not-a-real-token" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("status").GetInt32().Should().Be(400);
        problem.GetProperty("licensingErrorCode").GetString()
            .Should().Be(ActivationOutcome.NotConfiguredCode);
        problem.GetProperty("detail").GetString()
            .Should().NotBeNullOrWhiteSpace("the operator gets an actionable waiting-state message");
    }

    [Fact]
    public async Task Activate_endpoint_with_empty_token_still_returns_400_not_500()
    {
        // Defensive: an empty token must not throw. The stub classifies it the same waiting
        // way (it can verify nothing regardless), so the endpoint stays a clean 400.
        await using var factory = new FakeServerFactory();
        var client = factory.NewClient();

        var response = await client.PostAsJsonAsync(
            "/api/system/license/activate",
            new { token = "" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
