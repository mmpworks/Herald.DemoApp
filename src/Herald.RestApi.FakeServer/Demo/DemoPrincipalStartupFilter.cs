using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Herald.RestApi.Auth.Bearer;
using Herald.RestApi.Enterprise;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// Injects a fully-authorized static principal on every request when demo mode is on.
/// </summary>
/// <remarks>
/// <para>
/// The Herald.RestApi.Auth.Bearer package ships a <c>HeraldStaticPrincipal</c> authentication
/// scheme that reads whatever <see cref="HttpContext.User"/> contains rather than validating a
/// JWT. This filter populates that user with admin + every tenant + every Pro/Enterprise
/// capability so the Dashboard can exercise the full surface without minting tokens.
/// </para>
/// <para>
/// The filter sits in the request pipeline before authentication/authorization. The order matches
/// the Host.Tests fixture pattern — the principal must be on <c>HttpContext.User</c> before the
/// static-principal handler runs.
/// </para>
/// <para>
/// Production hosts never use this. The startup banner makes that explicit.
/// </para>
/// </remarks>
internal sealed class DemoPrincipalStartupFilter : IStartupFilter
{
    private readonly IOptions<FakeServerOptions> _options;

    public DemoPrincipalStartupFilter(IOptions<FakeServerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InjectPrincipal);
        next(app);
    };

    private Task InjectPrincipal(HttpContext context, RequestDelegate next)
    {
        var options = _options.Value;
        if (!options.EnableDemoMode)
        {
            return next(context);
        }

        context.User = BuildPrincipal(options.Demo, options.EnableEnterpriseSurface);
        return next(context);
    }

    private static ClaimsPrincipal BuildPrincipal(DemoOptions demo, bool includeEnterpriseCapabilities)
    {
        var map = BearerClaimMap.Default;
        var claims = new List<Claim>
        {
            new(map.UserIdClaim, demo.DemoPrincipalUserId),
            new(map.AdminClaim, map.AdminClaimValue),
            new(map.TenantClaim, demo.SeedTenantId.Value),
        };

        // System-wide capability grants (the `@*` suffix is the bearer pipeline's wildcard for
        // "every tenant the caller can see"). The demo principal holds every documented capability
        // so paid-Dashboard development against the fake exercises the full feature surface.
        AddSystemCapability(claims, map, Capabilities.Administer);
        AddSystemCapability(claims, map, Capabilities.ReadTenant);
        AddSystemCapability(claims, map, Capabilities.WriteTenant);
        if (includeEnterpriseCapabilities)
        {
            AddEnterpriseCapabilities(claims, map);
        }

        var identity = new ClaimsIdentity(claims, authenticationType: "HeraldStaticPrincipal");
        return new ClaimsPrincipal(identity);
    }

    // Isolated (and never inlined) so the Community demo path — which ships
    // WITHOUT the Herald.RestApi.Contracts.Enterprise assembly on disk — never
    // JITs a method body that references an Enterprise type. Folding these
    // grants back into BuildPrincipal crashes the OSS tool on first request.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AddEnterpriseCapabilities(List<Claim> claims, BearerClaimMap map)
    {
        AddSystemCapability(claims, map, EnterpriseCapabilities.ReadAudit);
        AddSystemCapability(claims, map, EnterpriseCapabilities.ManagePolicy);
        AddSystemCapability(claims, map, EnterpriseCapabilities.ManageGate);
    }

    private static void AddSystemCapability(List<Claim> claims, BearerClaimMap map, Capability capability) =>
        claims.Add(new Claim(map.CapabilityClaim, capability.Value + "@*"));
}
