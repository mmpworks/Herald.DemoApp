using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>Runs the 8-test <see cref="AuthContextConformanceTests"/> suite against <see cref="FakeAuthContext"/>.</summary>
public sealed class FakeAuthContextConformanceTests : AuthContextConformanceTests
{
    protected override IAuthContext CreateAuth(AuthSeed seed)
    {
        var builder = FakeAuthContext.For(seed.UserId).WithClaims(seed.Claims);
        foreach (var grant in seed.Capabilities)
        {
            builder = builder.GrantCapability(grant.Capability, grant.TenantId);
        }
        return builder.Build();
    }
}
