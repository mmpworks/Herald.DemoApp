using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>Runs the 4-test <see cref="ComponentsApiConformanceTests"/> suite.</summary>
public sealed class FakeComponentsConformanceTests : ComponentsApiConformanceTests
{
    protected override IComponentsApi CreateSut(params ComponentKindSeed[] seeds)
    {
        var sut = new InMemoryComponents();
        foreach (var seed in seeds)
        {
            sut.RegisterKind(seed.Kind, seed.Registry, seed.DisplayName, seed.Description, seed.SchemaJson);
        }
        return sut;
    }
}
