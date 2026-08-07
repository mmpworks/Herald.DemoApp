using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer;
using Herald.RestApi.FakeServer.Demo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Herald.RestApi.FakeServer.Tests.Fixtures;

/// <summary>
/// Runs the FakeServer over a REAL Kestrel host on a real free port, configured for the
/// Pro two-tenant demo (<see cref="DemoLiveSource.TwoTenantPro"/>) with a host-supplied
/// trusted key so the activation flow works end-to-end. Unlike <see cref="FakeServerFactory"/>
/// (TestServer, no bound port — so the live pipeline build is skipped), this fixture binds a
/// real socket so the http_json loopback resolves and the live pipelines actually run.
/// </summary>
/// <remarks>
/// <para>
/// This is the backbone of the HTTP-level two-tenant proof: a real port is the ONLY way the
/// loopback sink → <c>/api/logs/sse-publish</c> → SSE buffer round-trip works, which is how
/// the test observes each company's events over HTTP. The boot is WAITING — the two companies
/// are gated until a token activates — so the fixture exposes the trusted key + minter the test
/// uses to drive the activation.
/// </para>
/// <para>
/// The fixture mutates the process-global Herald.OSS capability statics on activation, so a test
/// using it must run in the non-parallel <c>HeraldVersionGlobalState</c> collection and restore
/// the statics on dispose — same discipline as the admission tests.
/// </para>
/// </remarks>
public sealed class ProTwoTenantServerFixture : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly string _dataRoot;

    /// <summary>The base URL the host is listening on (e.g. <c>http://localhost:12345</c>).</summary>
    public string BaseUrl { get; }

    /// <summary>The kid the host trusts; the test mints a token signed by the matching key.</summary>
    public string TrustedKid { get; }

    public ProTwoTenantServerFixture(byte[] trustedPublicKey, string trustedKid)
    {
        ArgumentNullException.ThrowIfNull(trustedPublicKey);
        TrustedKid = trustedKid;

        _dataRoot = Path.Combine(Path.GetTempPath(), "herald-pro2t-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);

        var port = FindFreePort();
        BaseUrl = $"http://localhost:{port}";

        var builder = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseKestrel(k => k.Listen(IPAddress.Loopback, port));
                web.ConfigureServices(services =>
                {
                    services.AddHeraldFakeServer(opts =>
                    {
                        // Demo mode ON so the static admin principal reaches the admin endpoints
                        // without a JWT. The Pro two-tenant source opts into Company A + Company B.
                        opts.EnableDemoMode = true;
                        opts.Demo.PrintStartupBanner = false;
                        opts.Demo.EnableSyntheticLogFeed = false; // only the test's events flow
                        opts.Demo.LiveSource = DemoLiveSource.TwoTenantPro;
                        opts.Demo.LiveViewerDataDirectory = Path.Combine(_dataRoot, "live-viewer");
                        opts.Demo.PipelineConfigDataDirectory = Path.Combine(_dataRoot, "pipelines");
                        // The host trusts the test's ephemeral key — the exact seam a future
                        // demo host fills with the real demo public key.
                        opts.LicenseActivation.TrustedKeys[trustedKid] = trustedPublicKey;
                    });
                    services.AddRouting();
                });
                web.Configure(app =>
                {
                    app.UseExceptionHandler();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHeraldFakeServer());
                });
            });

        _host = builder.Build();
        _host.Start();
    }

    /// <summary>An <see cref="HttpClient"/> pointed at the real Kestrel base URL.</summary>
    public HttpClient NewClient() => new() { BaseAddress = new Uri(BaseUrl) };

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync().ConfigureAwait(false);
        _host.Dispose();
        try
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
