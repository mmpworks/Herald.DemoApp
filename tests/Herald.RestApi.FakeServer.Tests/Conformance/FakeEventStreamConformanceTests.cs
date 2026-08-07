using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Host.Sse;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>
/// Runs the 4-test <see cref="EventStreamApiConformanceTests"/> suite against the Host's
/// <see cref="BufferedEventStream"/> / <see cref="EventStreamBuffer"/> pair the fake server
/// inherits unchanged.
/// </summary>
public sealed class FakeEventStreamConformanceTests : EventStreamApiConformanceTests
{
    private static readonly TenantId DefaultTenant = new("acme");

    protected override EventStreamFixture CreateFixture()
    {
        var buffer = new EventStreamBuffer();
        var sut = new BufferedEventStream(buffer);

        return new EventStreamFixture(
            Sut: sut,
            TenantId: DefaultTenant,
            Publish: envelope => buffer.Publish(envelope),
            StaleResumeToken: BufferedEventStream.EncodeResumeToken(0));
    }
}
