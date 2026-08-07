using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Enterprise.Conformance;
using Herald.RestApi.Enterprise.Testing;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>Runs the 8-test <see cref="AuditQueryApiConformanceTests"/> suite.</summary>
public sealed class FakeAuditQueryConformanceTests : AuditQueryApiConformanceTests
{
    private static readonly TenantId DefaultTenant = new("acme");
    private static readonly PipelineId DefaultPipeline = new("audit-pipe");

    protected override AuditQueryFixture CreateFixture()
    {
        var store = new InMemoryTenantStore();
        store.SeedTenant(DefaultTenant, "Acme Corp");
        var sut = new InMemoryAuditQuery(store);

        return new AuditQueryFixture(
            Sut: sut,
            TenantId: DefaultTenant,
            PipelineId: DefaultPipeline,
            AppendAudit: envelope => sut.Append(DefaultTenant, envelope),
            SeedChainStatus: (pipelineId, status) => sut.SeedChainStatus(DefaultTenant, pipelineId, status));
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
