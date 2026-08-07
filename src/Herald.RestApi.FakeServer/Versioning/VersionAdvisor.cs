using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Herald.RestApi.FakeServer.Versioning;

/// <summary>
/// Composes the running versions with the feed lookups into one
/// <see cref="VersionReport"/>, computed at most once per process.
/// </summary>
/// <remarks>
/// <para>
/// The advisor takes no ASP.NET Core dependency: it is a plain service over
/// <see cref="INuGetVersionFeed"/> plus two version strings. That is the seam the
/// Herald Dashboard reuses later by registering its own package ids and its own
/// feed; nothing here knows it is inside the DemoApp.
/// </para>
/// <para>
/// Fail-soft everywhere. Every path that cannot answer returns the running version
/// as the latest version with <c>feedReachable: false</c>, so a consumer never sees
/// a null, an exception, or a "maybe".
/// </para>
/// </remarks>
public sealed class VersionAdvisor : IVersionAdvisor
{
    private readonly INuGetVersionFeed _feed;
    private readonly UpdateCheckOptions _options;
    private readonly string _coreVersion;
    private readonly string _toolVersion;
    private readonly Lazy<Task<VersionReport>> _report;

    /// <summary>Creates the advisor over the supplied feed and running versions.</summary>
    /// <param name="feed">The published-version lookup.</param>
    /// <param name="options">Package ids, command text, timeout, and the enable flag.</param>
    /// <param name="coreVersion">The Herald.OSS version running in this process.</param>
    /// <param name="toolVersion">The installed tool version running in this process.</param>
    public VersionAdvisor(
        INuGetVersionFeed feed,
        UpdateCheckOptions options,
        string coreVersion,
        string toolVersion)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(options);

        _feed = feed;
        _options = options;
        _coreVersion = coreVersion ?? string.Empty;
        _toolVersion = toolVersion ?? string.Empty;

        // ExecutionAndPublication: the banner and the first HTTP request can race, and
        // exactly one of them should pay for the network call. Both then await the same
        // task, which is also what makes "cached for the process lifetime" true without
        // a lock or a timer anywhere in this class.
        _report = new Lazy<Task<VersionReport>>(BuildReportAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc/>
    public Task<VersionReport> GetReportAsync(CancellationToken cancellationToken) =>
        // WaitAsync rather than passing the token down: a cancelled request must abandon
        // only its own wait. Poisoning the shared task would make one aborted browser tab
        // break the answer for every later caller.
        _report.Value.WaitAsync(cancellationToken);

    private async Task<VersionReport> BuildReportAsync()
    {
        var core = await AdviseAsync(_options.CorePackageId, _coreVersion).ConfigureAwait(false);
        var tool = await AdviseAsync(_options.ToolPackageId, _toolVersion).ConfigureAwait(false);

        // The top-level flag mirrors the TOOL, because the update command is what fixes
        // it. A newer Herald.OSS the tool has not been repacked against still surfaces on
        // its own entry; telling the user to run the command for it would be a lie.
        return new VersionReport(
            Product: _options.ToolPackageId,
            UpdateAvailable: tool.UpdateAvailable,
            UpdateCommand: _options.UpdateCommand,
            Packages: new[] { core, tool });
    }

    /// <summary>
    /// Advice for one package. Every early return is the same shape: latest equals
    /// current, no update, feed not reached.
    /// </summary>
    private async Task<PackageVersionAdvice> AdviseAsync(string packageId, string currentText)
    {
        var unknown = new PackageVersionAdvice(
            packageId, currentText, currentText, UpdateAvailable: false, VersionDelta.None, FeedReachable: false);

        if (!_options.Enabled || !SemanticVersion.TryParse(currentText, out var current))
        {
            return unknown;
        }

        IReadOnlyList<string>? published;
        try
        {
            published = await _feed
                .GetPublishedVersionsAsync(packageId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The feed contract says null rather than throw, but a substituted
            // implementation is outside our control and a version badge is never worth
            // taking a demo down for.
            return unknown;
        }

        if (published is null)
        {
            return unknown;
        }

        var latest = SelectLatest(published, current);
        var delta = SemanticVersion.Classify(current, latest);
        return new PackageVersionAdvice(
            packageId, current.Text, latest.Text, delta != VersionDelta.None, delta, FeedReachable: true);
    }

    /// <summary>
    /// Picks the newest usable candidate, seeded with the running version so the result
    /// is never older than what is already installed.
    /// </summary>
    /// <remarks>
    /// A stable running version ignores prerelease candidates: nobody gets nudged onto a
    /// prerelease by a version badge. A running prerelease considers them, because that
    /// user has already opted in.
    /// </remarks>
    private static SemanticVersion SelectLatest(IReadOnlyList<string> published, SemanticVersion current)
    {
        var best = current;
        foreach (var text in published)
        {
            if (!SemanticVersion.TryParse(text, out var candidate))
            {
                continue;
            }
            if (candidate.IsPrerelease && !current.IsPrerelease)
            {
                continue;
            }
            if (candidate > best)
            {
                best = candidate;
            }
        }
        return best;
    }
}
