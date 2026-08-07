using System;
using System.Collections.Generic;
using Herald.RestApi;
using Herald.RestApi.Conformance;
using Herald.RestApi.Testing;

namespace Herald.RestApi.FakeServer.Tests.Conformance;

/// <summary>Runs the 10-test <see cref="SystemApiConformanceTests"/> suite.</summary>
public sealed class FakeSystemApiConformanceTests : SystemApiConformanceTests
{
    protected override SystemApiFixture CreateFixture(SystemApiSeed seed)
    {
        var caller = BuildAuth(seed.CallerUserId, seed.CallerCapabilities, claims: new Dictionary<string, string>());

        Func<IReadOnlyDictionary<string, string>, IAuthContext>? projector = null;
        if (seed.Projector is { } project)
        {
            projector = claims =>
            {
                var auth = project(claims);
                return BuildAuth(auth.UserId, auth.Capabilities, auth.Claims);
            };
        }

        var sut = new InMemorySystemApi(currentAuthAccessor: () => caller, projector: projector)
        {
            License = seed.License,
            Health = seed.Health,
            Version = seed.Version,
            Capabilities = seed.Capabilities,
            WhoAmISchemaVersion = seed.WhoAmISchemaVersion,
        };

        return new SystemApiFixture(sut);
    }

    private static IAuthContext BuildAuth(
        string userId,
        IReadOnlyList<CapabilityGrant> grants,
        IReadOnlyDictionary<string, string> claims)
    {
        var builder = FakeAuthContext.For(userId);
        foreach (var grant in grants)
        {
            builder = builder.GrantCapability(grant.Capability, grant.TenantId);
        }
        builder = builder.WithClaims(claims);
        return builder.Build();
    }
}
