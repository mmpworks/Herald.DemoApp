using FluentAssertions;
using Herald.RestApi.FakeServer;
using Herald.RestApi.FakeServer.Demo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMP.Herald.Quick;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Demo;

/// <summary>
/// Regression guard for the DemoApp "live feed renders zero rows" break: the
/// per-tenant refactor registered the populated <see cref="LogEventSourceOptions"/>
/// as a BARE singleton, but <see cref="LogEventSource"/> consumes it through
/// <see cref="IOptions{T}"/>. A bare registration is invisible to the options
/// system, so <c>IOptions&lt;LogEventSourceOptions&gt;</c> resolved a
/// default-constructed instance (SeedTenant = null). The source then tagged every
/// Fake/Outside event for <see cref="HeraldTenant.Default"/> while the live host
/// keyed its only pipeline under the seed tenant, so the drain dropped every event
/// at the "no live pipeline" branch — a silent no-feed behind a green health probe.
///
/// This test asserts the DI container resolves <c>IOptions&lt;LogEventSourceOptions&gt;</c>
/// with the CONFIGURED seed tenant, which is the contract the source's routing tag
/// depends on.
/// </summary>
public sealed class LogEventSourceOptionsWiringTests
{
    [Fact]
    public void IOptions_LogEventSourceOptions_carries_the_configured_seed_tenant()
    {
        var services = new ServiceCollection();
        services.AddHeraldFakeServer(opts =>
        {
            opts.EnableDemoMode = true;
            opts.Demo.SeedTenantId = new Herald.RestApi.TenantId("acme");
        });

        using var provider = services.BuildServiceProvider();

        var resolved = provider.GetRequiredService<IOptions<LogEventSourceOptions>>().Value;

        resolved.SeedTenant.Should().Be(
            HeraldTenant.Normalize("acme"),
            "the source tags events with this tenant; if it falls back to the default tenant " +
            "the live host drops every event because its only pipeline is keyed under the seed tenant");
    }
}
