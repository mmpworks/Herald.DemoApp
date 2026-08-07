using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Herald.RestApi.FakeServer.Demo;
using Herald.RestApi.FakeServer.Endpoints;
using Herald.RestApi.FakeServer.Seeds;
using Herald.RestApi.FakeServer.Sse;
using Herald.RestApi.FakeServer.Storage;
using Herald.RestApi.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Herald.RestApi.FakeServer.Tests.Fixtures;

/// <summary>
/// Fixture that runs a real Kestrel host on a random free port and serves
/// both the FakeServer API endpoints AND the built SPA static files. This
/// gives Playwright a real HTTP address to navigate to.
///
/// <para>
/// Unlike <see cref="FakeServerFactory"/> (which uses <c>TestServer</c> for
/// in-process HTTP without a real port), this fixture binds a real TCP port
/// so a headless browser can navigate to <c>http://localhost:{port}</c>.
/// </para>
/// </summary>
/// <remarks>
/// <b>SPA auto-detection:</b> The fixture probes well-known relative paths for
/// the built Dashboard <c>wwwroot/</c> directory. When the SPA is not found
/// (CI without a prior <c>npm run build</c>), <see cref="HasSpa"/> returns
/// false and Playwright tests should skip via <c>[Fact(Skip = ...)]</c> or
/// a runtime guard.
/// </remarks>
public sealed class PlaywrightServerFixture : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly string _dataRoot;

    /// <summary>The base URL the host is listening on (e.g. <c>http://localhost:12345</c>).</summary>
    public string BaseUrl { get; }

    /// <summary>True when the SPA static files were found and are being served.</summary>
    public bool HasSpa { get; }

    public PlaywrightServerFixture()
    {
        _dataRoot = Path.Combine(
            Path.GetTempPath(),
            "herald-e2e-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);

        var port = FindFreePort();
        BaseUrl = $"http://localhost:{port}";

        var spaRoot = ResolveSpaRoot();
        HasSpa = spaRoot is not null;

        var builder = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseKestrel(k => k.Listen(IPAddress.Loopback, port));
                web.ConfigureServices(services =>
                {
                    services.AddHeraldFakeServer(opts =>
                    {
                        opts.EnableDemoMode = true;
                        opts.Demo.EnableSyntheticLogFeed = false;
                        opts.Demo.PrintStartupBanner = false;
                        opts.Demo.LiveViewerDataDirectory =
                            Path.Combine(_dataRoot, "live-viewer");
                        opts.Demo.PipelineConfigDataDirectory =
                            Path.Combine(_dataRoot, "pipelines");
                    });
                    services.AddRouting();
                });
                web.Configure(app =>
                {
                    app.UseExceptionHandler();

                    // Serve SPA static files when found.
                    if (spaRoot is not null)
                    {
                        var fileProvider = new PhysicalFileProvider(
                            Path.GetFullPath(spaRoot));
                        app.UseDefaultFiles(new DefaultFilesOptions
                        {
                            FileProvider = fileProvider,
                            DefaultFileNames = { "index.html", "Dashboard.html" },
                        });
                        app.UseStaticFiles(new StaticFileOptions
                        {
                            FileProvider = fileProvider,
                        });
                    }

                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapHeraldFakeServer());
                });
            });

        _host = builder.Build();
        _host.Start();
    }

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

    /// <summary>Finds a free TCP port by binding to port 0 and reading the assigned port.</summary>
    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// Probes well-known relative paths for the built Dashboard SPA. Returns
    /// the absolute path when found, or null.
    /// </summary>
    private static string? ResolveSpaRoot()
    {
        // The built Vue SPA lives at Modules/Dashboard/wwwroot/ inside the
        // Herald umbrella repo. From the test project's working directory
        // (usually the repo root or the test's bin/), try the canonical
        // absolute path first, then relative probes.
        string[] candidates =
        [
            @"E:\dev\Herald\Modules\Dashboard\wwwroot",
            Path.Combine(Environment.CurrentDirectory, @"..\..\..\..\..\herald\Modules\Dashboard\wwwroot"),
            Path.Combine(Environment.CurrentDirectory, @"..\..\..\..\..\..\herald\Modules\Dashboard\wwwroot"),
        ];

        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(full, "index.html")))
            {
                return full;
            }
        }

        return null;
    }
}
