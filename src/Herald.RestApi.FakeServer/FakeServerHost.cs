using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Herald.RestApi.FakeServer.Versioning;

namespace Herald.RestApi.FakeServer;

/// <summary>
/// One-line entry point used by the <c>DemoApp</c> sample and by Dashboard / marketing scripts.
/// Builds a <see cref="WebApplication"/>, wires the fake server, parses
/// <c>--demo</c> / <c>--url</c> command-line flags, and runs the host.
/// </summary>
/// <remarks>
/// Operators that want full control over the host construction call
/// <see cref="FakeServerHostExtensions.AddHeraldFakeServer"/> +
/// <see cref="FakeServerHostExtensions.MapHeraldFakeServer"/> from their own
/// <see cref="Microsoft.AspNetCore.Builder.WebApplicationBuilder"/> directly.
/// </remarks>
public static class FakeServerHost
{
    /// <summary>
    /// Runs the fake server with default settings and command-line argument parsing.
    /// </summary>
    /// <param name="args">Process arguments. Recognised flags: <c>--demo</c>, <c>--url &lt;url&gt;</c>.</param>
    public static Task RunAsync(string[] args) => RunAsync(args, configure: null);

    /// <summary>
    /// Runs the fake server with optional caller-supplied configuration overrides applied
    /// after the command-line argument parsing.
    /// </summary>
    /// <param name="args">Process arguments. Recognised flags: <c>--demo</c>, <c>--url &lt;url&gt;</c>.</param>
    /// <param name="configure">Optional override applied after the flag parse.</param>
    public static async Task RunAsync(string[] args, Action<FakeServerOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(args);

        var builder = WebApplication.CreateBuilder(args);
        var options = ParseArgs(args);
        configure?.Invoke(options);

        // OSS host: single-tenant, no licensing. There is no minter and no engine in
        // this package, so there is no self-mint path. The server runs the seed tenant
        // tokenless — the Community first impression. A paid host that wants the
        // two-tenant gated demo composes the engine activation service + its own
        // credential through AddHeraldFakeServer's options, never through this entry point.

        // First-five-minutes polish: when the caller did not supply a URL or
        // an explicit port, walk the default port range and pick the first
        // free one. Resolves so the URL we hand to Kestrel below is
        // already-bindable; the host gets a clean start and the banner shows
        // the actual port the user should open. A friendly-fail string +
        // early return covers both branches (explicit port taken / all
        // default ports taken) so the user sees one clean line, not an
        // unhandled-exception stack trace.
        var resolved = TryResolveBindUrl(options.Url);
        if (resolved is null)
        {
            return;
        }
        options.Url = resolved;

        // Suppress the legacy DEMO MODE banner from DemoSeedStartupApplier.
        // The new ApplicationStarted callback below prints one clean banner
        // instead — exactly one URL line that's obviously the thing to open.
        options.Demo.PrintStartupBanner = false;

        builder.Services.AddHeraldFakeServer(opts =>
        {
            opts.EnableDemoMode = options.EnableDemoMode;
            opts.Url = options.Url;
            opts.Demo = options.Demo;
            opts.EnableEnterpriseSurface = options.EnableEnterpriseSurface;
            opts.UpdateCheck = options.UpdateCheck;
            // Forward the license-activation config. On the OSS host the trusted-key map
            // is empty by default, so the wired WaitingLicenseActivation stub verifies
            // nothing and the server stays waiting — the honest Community default. The
            // collection properties are get-only, so copy entries rather than reassigning.
            // A caller that supplied trusted keys via the configure callback keeps them.
            foreach (var kvp in options.LicenseActivation.TrustedKeys)
            {
                opts.LicenseActivation.TrustedKeys[kvp.Key] = kvp.Value;
            }
            opts.LicenseActivation.CallerName = options.LicenseActivation.CallerName;
        });

        // Logging hygiene for the demo console: drop the Microsoft.* /
        // System.* / Herald.RestApi.FakeServer.* INFO chatter ("Now
        // listening on...", "Application started", per-request traces,
        // hydrator + pipeline-host boot lines) so the console shows just
        // our banner + the Herald pipeline's ConsoleSink output. Warnings +
        // Errors from every category still surface — real failures stay
        // visible whether they come from the framework or the FakeServer.
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("System", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
        builder.Logging.AddFilter("Herald.RestApi.FakeServer", LogLevel.Warning);

        // 2026-05-23: dev-mode CORS for the Live Viewer JSX prototype.
        // The JSX is served from file:// or http://localhost:8765 (python http.server);
        // the FakeServer answers on :5210. Without this any cross-origin fetch / EventSource
        // call from the JSX fails the preflight. This is a dev tool — no production traffic
        // hits this binary — so the policy is wide open by design.
        builder.Services.AddCors(options =>
        {
            options.AddPolicy(DevCorsPolicyName, policy => policy
                .SetIsOriginAllowed(_ => true)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials());
        });

        // Dev-friendly shutdown — the default 30s graceful-drain waits for
        // SSE connections (the SPA holds /api/logs/stream and per-sink
        // loopback streams open indefinitely). 500 ms is long enough for
        // in-flight non-streaming requests to finish and short enough that
        // Ctrl+C feels instant.
        builder.Services.Configure<HostOptions>(o =>
        {
            o.ShutdownTimeout = TimeSpan.FromMilliseconds(500);
        });

        if (!string.IsNullOrWhiteSpace(options.Url))
        {
            builder.WebHost.UseUrls(options.Url);
        }

        var app = builder.Build();

        app.UseExceptionHandler();
        // CORS sits before auth so preflight OPTIONS replies bypass the static-principal
        // pipeline entirely. The dev policy is fully permissive (see service registration).
        app.UseCors(DevCorsPolicyName);

        // SPA static file serving BEFORE routing so / resolves to Dashboard.html
        // instead of falling through to the API endpoint router (which returns 404).
        var spaRoot = options.SpaContentRoot
            ?? ResolveSpaAutoDetect(Environment.CurrentDirectory);
        if (!string.IsNullOrWhiteSpace(spaRoot) && Directory.Exists(spaRoot))
        {
            var fileProvider = new PhysicalFileProvider(Path.GetFullPath(spaRoot));
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                FileProvider = fileProvider,
                DefaultFileNames = { "Dashboard.html" },
            });
            // Dev/demo SPA: never serve a stale asset. The Live Viewer is edited
            // in place and reloaded constantly; a cached .jsx/.css would hide the
            // edit behind a manual hard-refresh (and look like the change never
            // landed). Sending no-store on every static file makes a normal
            // browser reload re-fetch the latest, so edits always show.
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = fileProvider,
                OnPrepareResponse = static ctx =>
                {
                    var headers = ctx.Context.Response.Headers;
                    headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                    headers["Pragma"] = "no-cache";
                    headers["Expires"] = "0";
                },
            });
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHeraldFakeServer();

        app.MapSwagger();
        app.UseSwagger();

        // Banner prints after the host has bound + every IHostedService
        // (LivePipelineHost included) has finished its StartAsync. Using the
        // bound URL from options here is safe because ResolveBindUrl above
        // either accepted the operator's choice or picked a free port from
        // the default range — the URL the user sees IS the URL Kestrel bound.
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Register(() => PrintStartupBanner(options.Url, app.Services));

        await app.RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the URL Kestrel will bind to. Three paths:
    /// </summary>
    /// <list type="bullet">
    ///   <item><description>
    ///     Caller supplied <see cref="FakeServerOptions.Url"/> (via <c>--url</c> or
    ///     <c>--port</c>) — respect it; throw a friendly <see cref="InvalidOperationException"/>
    ///     when the port is taken. The user asked for that exact port; we honor intent
    ///     rather than silently rebinding to a different one.
    ///   </description></item>
    ///   <item><description>
    ///     Caller supplied nothing — walk <see cref="DefaultPortRangeStart"/>..
    ///     <see cref="DefaultPortRangeEndInclusive"/> and pick the first free port.
    ///     Returns <c>http://localhost:{port}</c> for Kestrel to bind. The banner
    ///     printed after startup carries the chosen port so the user always sees
    ///     the right URL.
    ///   </description></item>
    ///   <item><description>
    ///     All default ports taken — throw <see cref="InvalidOperationException"/>
    ///     with a clear message naming the range + the <c>--port</c> escape.
    ///   </description></item>
    /// </list>
    private static string? TryResolveBindUrl(string? requestedUrl)
    {
        if (!string.IsNullOrWhiteSpace(requestedUrl))
        {
            var port = ExtractPortOrDefault(requestedUrl, DefaultPortRangeStart);
            if (!IsPortFree(port))
            {
                Console.Error.WriteLine($"Port {port} is in use. Try --port {port + 1}.");
                return null;
            }
            return requestedUrl;
        }

        for (var port = DefaultPortRangeStart; port <= DefaultPortRangeEndInclusive; port++)
        {
            if (IsPortFree(port))
            {
                return $"http://localhost:{port}";
            }
        }

        Console.Error.WriteLine(
            $"All default ports {DefaultPortRangeStart}-{DefaultPortRangeEndInclusive} are in use. "
            + "Try --port N to pick a specific port.");
        return null;
    }

    /// <summary>
    /// Probes a TCP port for availability by attempting a listener bind on the
    /// loopback interface. Cheap (microseconds) + reliable; the listener is
    /// released immediately so Kestrel can claim the same port without
    /// observable contention.
    /// </summary>
    private static bool IsPortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Pulls the port out of a URL like <c>http://localhost:5215</c>. Falls
    /// back to <paramref name="fallback"/> for URLs that omit the port (e.g.
    /// <c>http://localhost/</c> — implicit 80, but the demo never picks that).
    /// </summary>
    private static int ExtractPortOrDefault(string url, int fallback)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return fallback;
        }
        return parsed.Port > 0 ? parsed.Port : fallback;
    }

    /// <summary>
    /// Console banner printed after the host has bound. Direct
    /// <see cref="Console.WriteLine(string)"/> rather than a logger call so
    /// the lines are guaranteed visible regardless of the logging filter
    /// applied to <c>Microsoft.Hosting.Lifetime</c>.
    /// </summary>
    /// <param name="boundUrl">The URL Kestrel bound to.</param>
    /// <param name="services">Host services, used to resolve the version advisor.</param>
    private static void PrintStartupBanner(string? boundUrl, IServiceProvider services)
    {
        var url = string.IsNullOrWhiteSpace(boundUrl) ? "http://localhost:5210" : boundUrl;
        Console.WriteLine();
        Console.WriteLine("Herald DemoApp is running.");
        // Which engine the user is actually watching. Read from the loaded assemblies, so
        // a dev build against the sibling Herald.OSS reports the sibling, not a stale pin.
        Console.WriteLine(
            $"  Herald.OSS {RunningVersions.HeraldCore}  |  Herald.DemoApp {RunningVersions.Tool}");
        Console.WriteLine($"Open {url} in your browser.");
        Console.WriteLine("Press Ctrl+C to stop.");
        Console.WriteLine();

        AnnounceUpdateWhenAvailable(services);
    }

    /// <summary>
    /// Fires the update check in the background and prints ONE follow-up block if (and
    /// only if) a newer tool version is published.
    /// </summary>
    /// <remarks>
    /// Deliberately not awaited: the banner must never wait on a network call, and an
    /// offline demo box must see no difference at all. Silence covers every failure and
    /// the already-current case alike, so nothing here can turn into console noise.
    /// </remarks>
    private static void AnnounceUpdateWhenAvailable(IServiceProvider services)
    {
        var advisor = services.GetService<IVersionAdvisor>();
        if (advisor is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var report = await advisor.GetReportAsync(CancellationToken.None).ConfigureAwait(false);
                var tool = report.Find(report.Product);
                if (!report.UpdateAvailable || tool is null)
                {
                    return;
                }

                Console.WriteLine(
                    $"A newer {report.Product} is available: {tool.Latest} "
                    + $"({DeltaWord(tool.Delta)} update; you are running {tool.Current}).");
                Console.WriteLine($"  {report.UpdateCommand}");
                Console.WriteLine();
            }
            catch (Exception)
            {
                // A version badge is never worth taking the demo down for. The advisor is
                // already fail-soft; this is the belt on a background task whose exception
                // would otherwise go unobserved.
            }
        });
    }

    /// <summary>Lowercase word for the delta, for the console sentence.</summary>
    private static string DeltaWord(VersionDelta delta) => delta switch
    {
        VersionDelta.Major => "major",
        VersionDelta.Minor => "minor",
        VersionDelta.Patch => "patch",
        _ => "no",
    };

    /// <summary>
    /// First port the auto-fallback tries when no <c>--url</c> / <c>--port</c>
    /// was supplied. Steve's chosen default for the first-five-minutes demo.
    /// </summary>
    private const int DefaultPortRangeStart = 5210;

    /// <summary>
    /// Last port the auto-fallback tries before falling-back-to-fail.
    /// Twenty-one slots covers typical local-dev port congestion without
    /// drifting into unrelated ranges (5231+ overlaps with other tooling).
    /// </summary>
    private const int DefaultPortRangeEndInclusive = 5230;

    /// <summary>
    /// Name of the dev-mode permissive CORS policy applied to every request.
    /// </summary>
    /// <remarks>
    /// The policy is wide-open on purpose; this binary is a developer tool and never serves
    /// production traffic. Real Herald deployments host the API through
    /// <c>Herald.RestApi.Host</c> directly and configure their own CORS policy there.
    /// </remarks>
    private const string DevCorsPolicyName = "HeraldFakeServerDevCors";

    /// <summary>
    /// Parses the recognised flags out of <paramref name="args"/>. Visible for tests.
    /// </summary>
    internal static FakeServerOptions ParseArgs(string[] args)
    {
        var options = new FakeServerOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--demo", StringComparison.OrdinalIgnoreCase))
            {
                options.EnableDemoMode = true;
                continue;
            }
            // NOTE: the OSS host has no `--pro` flag. The two-tenant gated demo requires
            // the licensing engine (verifier + minter), which this Community package does
            // not ship. A paid host composes that path from its own entry point.
            if (arg.Equals("--url", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                options.Url = args[++i];
                continue;
            }
            if (arg.StartsWith("--url=", StringComparison.OrdinalIgnoreCase))
            {
                options.Url = arg.Substring("--url=".Length);
                continue;
            }
            // --port N (or --port=N) — convenience over --url for the demo
            // path. Synthesizes a localhost URL; the user-facing intent
            // ("bind to this specific port") is the same. When --port and
            // --url both appear, last-wins per the flag-parse loop order.
            if (arg.Equals("--port", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && int.TryParse(args[i + 1], out var portArg))
            {
                options.Url = $"http://localhost:{portArg}";
                i++;
                continue;
            }
            if (arg.StartsWith("--port=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg.Substring("--port=".Length), out var portArgEq))
            {
                options.Url = $"http://localhost:{portArgEq}";
                continue;
            }
            // Air-gapped / offline-by-choice runs opt out of the NuGet index read
            // entirely. The version envelope still reports the running versions.
            if (arg.Equals("--no-update-check", StringComparison.OrdinalIgnoreCase))
            {
                options.UpdateCheck.Enabled = false;
                continue;
            }
            if (arg.Equals("--spa", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                options.SpaContentRoot = args[++i];
                continue;
            }
            if (arg.StartsWith("--spa=", StringComparison.OrdinalIgnoreCase))
            {
                options.SpaContentRoot = arg.Substring("--spa=".Length);
                continue;
            }
        }
        return options;
    }

    /// <summary>
    /// Auto-detect the SPA directory when the caller did not pass <c>--spa</c>.
    /// </summary>
    /// <remarks>
    /// Probes in priority order:
    /// <list type="number">
    ///   <item><description>
    ///     <c>AppContext.BaseDirectory/spa</c> — the embedded SPA payload that
    ///     ships inside the packaged <c>Herald.DemoApp</c> tool. The tool packer
    ///     lands the curated Live Viewer asset set next to the entry assembly in
    ///     a <c>spa/</c> folder, so a globally-installed tool serves the SPA from
    ///     here with zero config. This is the production path for the
    ///     <c>dotnet tool install</c> story.
    ///   </description></item>
    ///   <item><description>
    ///     Sibling-repo dev paths — Steve's layout where FakeServer and the
    ///     Herald umbrella are siblings under <c>E:\dev\</c>. These keep the
    ///     <c>--spa</c>-less dev loop working against the live JSX tree so an
    ///     edit shows on reload without a repack.
    ///   </description></item>
    /// </list>
    /// Returns null when no candidate contains <c>Dashboard.html</c>; the host
    /// then runs API-only (no SPA served at <c>/</c>).
    /// </remarks>
    private static string? ResolveSpaAutoDetect(string workingDir)
    {
        string[] candidates =
        [
            // Packaged tool payload — wins so the installed tool never falls
            // through to a dev path that won't exist on a user's machine.
            Path.Combine(AppContext.BaseDirectory, "spa"),
            // Dev sibling-repo layouts.
            Path.Combine(workingDir, @"..\herald\Modules\Dashboard\ClaudeDesign\Live Viewer"),
            Path.Combine(workingDir, @"..\..\herald\Modules\Dashboard\ClaudeDesign\Live Viewer"),
            Path.Combine(workingDir, @"Modules\Dashboard\ClaudeDesign\Live Viewer"),
        ];

        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(full, "Dashboard.html")))
            {
                return full;
            }
        }

        return null;
    }
}
