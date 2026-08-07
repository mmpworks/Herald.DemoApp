using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>
/// Runs the 24-test <see cref="PipelineAdminApiConformanceTests"/> suite against the
/// in-memory double the fake composes against.
/// </summary>
public sealed class FakePipelineAdminConformanceTests : PipelineAdminApiConformanceTests
{
    private static readonly TenantId DefaultTenant = new("acme");

    protected override PipelineAdminFixture CreateFixture()
    {
        var store = new InMemoryTenantStore();
        store.SeedTenant(DefaultTenant, "Acme Corp");
        var sut = new InMemoryPipelineAdmin(store);

        return new PipelineAdminFixture(
            Sut: sut,
            TenantId: DefaultTenant,
            SeedPipeline: (id, name, status, configJson) =>
                store.SeedPipeline(DefaultTenant, id, name, status, configJson));
    }
}
