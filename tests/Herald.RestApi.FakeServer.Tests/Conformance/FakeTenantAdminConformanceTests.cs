using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>Runs the 7-test <see cref="TenantAdminApiConformanceTests"/> suite.</summary>
public sealed class FakeTenantAdminConformanceTests : TenantAdminApiConformanceTests
{
    private static readonly TenantId DefaultTenant = new("acme");

    protected override TenantAdminFixture CreateFixture()
    {
        var store = new InMemoryTenantStore();
        store.SeedTenant(DefaultTenant, "Acme Corp");
        var sut = new InMemoryTenantAdmin(store);

        return new TenantAdminFixture(
            Sut: sut,
            TenantId: DefaultTenant,
            SeedPipeline: (id, name) =>
                store.SeedPipeline(DefaultTenant, id, name));
    }
}
