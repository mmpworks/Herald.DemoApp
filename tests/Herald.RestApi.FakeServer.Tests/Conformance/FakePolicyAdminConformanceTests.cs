using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Enterprise.Conformance;
using Herald.RestApi.Enterprise.Testing;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>Runs the 6-test <see cref="PolicyAdminApiConformanceTests"/> suite.</summary>
public sealed class FakePolicyAdminConformanceTests : PolicyAdminApiConformanceTests
{
    private static readonly TenantId DefaultTenant = new("acme");

    protected override PolicyAdminFixture CreateFixture()
    {
        var store = new InMemoryTenantStore();
        store.SeedTenant(DefaultTenant, "Acme Corp");
        return new PolicyAdminFixture(new InMemoryPolicyAdmin(store), DefaultTenant);
    }

    protected override IAuthContext CreateAuth(AuthSeed seed)
    {
        var builder = FakeAuthContext.For(seed.UserId);
        foreach (var grant in seed.Capabilities)
        {
            builder = builder.GrantCapability(grant.Capability, grant.TenantId);
        }
        builder = builder.WithClaims(seed.Claims);
        return builder.Build();
    }
}
