using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Herald.RestApi.FakeServer.Versioning;
using Xunit;

namespace Herald.RestApi.FakeServer.Tests.Versioning;

/// <summary>
/// Pins the advisor's composition rules and its fail-soft posture. The feed is faked,
/// so no test here touches the network.
/// </summary>
public sealed class VersionAdvisorTests
{
    private const string Core = "Herald.OSS";
    private const string Tool = "Herald.DemoApp";

    private static VersionAdvisor Build(
        INuGetVersionFeed feed,
        string coreVersion = "0.12.11",
        string toolVersion = "0.12.11",
        bool enabled = true) =>
        new(feed, new UpdateCheckOptions { Enabled = enabled }, coreVersion, toolVersion);

    [Fact]
    public async Task NewerToolVersion_ReportsUpdateWithCommand()
    {
        var advisor = Build(new StubFeed(new[] { "0.12.10", "0.12.11", "0.12.12" }));

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeTrue();
        report.Product.Should().Be(Tool);
        report.UpdateCommand.Should().Be("dotnet tool update -g Herald.DemoApp");
        report.Find(Tool)!.Latest.Should().Be("0.12.12");
        report.Find(Tool)!.Current.Should().Be("0.12.11");
        report.Find(Tool)!.Delta.Should().Be(VersionDelta.Patch);
        report.Find(Tool)!.FeedReachable.Should().BeTrue();
    }

    [Fact]
    public async Task CurrentVersion_ReportsNoUpdateButReachableFeed()
    {
        var advisor = Build(new StubFeed(new[] { "0.12.11" }));

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeFalse();
        report.Find(Core)!.Delta.Should().Be(VersionDelta.None);
        report.Find(Core)!.Latest.Should().Be("0.12.11");
        report.Find(Core)!.FeedReachable.Should().BeTrue();
    }

    [Fact]
    public async Task NewerCoreOnly_LeavesTopLevelFlagFalse()
    {
        // A published Herald.OSS the tool has not been repacked against: the core entry
        // shows the update, the top-level flag does not, because running the update
        // command would get the user nothing.
        var feed = new StubFeed(new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [Core] = new[] { "0.12.11", "0.13.0" },
            [Tool] = new[] { "0.12.11" },
        });
        var advisor = Build(feed);

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeFalse();
        report.Find(Core)!.UpdateAvailable.Should().BeTrue();
        report.Find(Core)!.Delta.Should().Be(VersionDelta.Minor);
        report.Find(Tool)!.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task UnreachableFeed_IsNotAnError()
    {
        var advisor = Build(new StubFeed(versions: null));

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeFalse();
        report.Find(Tool)!.FeedReachable.Should().BeFalse();
        report.Find(Tool)!.Latest.Should().Be("0.12.11");
        report.Find(Tool)!.Delta.Should().Be(VersionDelta.None);
    }

    [Fact]
    public async Task ThrowingFeed_IsSwallowed()
    {
        var advisor = Build(new ThrowingFeed());

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeFalse();
        report.Find(Core)!.FeedReachable.Should().BeFalse();
        report.Find(Tool)!.FeedReachable.Should().BeFalse();
    }

    [Fact]
    public async Task DisabledCheck_MakesNoFeedCall()
    {
        var feed = new StubFeed(new[] { "9.9.9" });

        var report = await Build(feed, enabled: false).GetReportAsync(CancellationToken.None);

        feed.Calls.Should().Be(0);
        report.UpdateAvailable.Should().BeFalse();
        report.Find(Tool)!.FeedReachable.Should().BeFalse();
        report.Find(Tool)!.Current.Should().Be("0.12.11");
    }

    [Fact]
    public async Task MalformedRunningVersion_DoesNotCallTheFeedForThatPackage()
    {
        var feed = new StubFeed(new[] { "9.9.9" });

        var report = await Build(feed, toolVersion: "not-a-version").GetReportAsync(CancellationToken.None);

        report.Find(Tool)!.FeedReachable.Should().BeFalse();
        report.Find(Tool)!.Current.Should().Be("not-a-version");
        report.Find(Tool)!.UpdateAvailable.Should().BeFalse();
        // The core package still gets its answer; one bad input does not sink the report.
        report.Find(Core)!.FeedReachable.Should().BeTrue();
    }

    [Fact]
    public async Task StableVersion_IgnoresPrereleaseCandidates()
    {
        var advisor = Build(new StubFeed(new[] { "0.12.11", "0.13.0-rc.1" }));

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeFalse();
        report.Find(Tool)!.Latest.Should().Be("0.12.11");
    }

    [Fact]
    public async Task PrereleaseVersion_SeesPrereleaseCandidates()
    {
        var advisor = Build(
            new StubFeed(new[] { "0.13.0-rc.1", "0.13.0-rc.2" }),
            coreVersion: "0.13.0-rc.1",
            toolVersion: "0.13.0-rc.1");

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.UpdateAvailable.Should().BeTrue();
        report.Find(Tool)!.Latest.Should().Be("0.13.0-rc.2");
        report.Find(Tool)!.Delta.Should().Be(VersionDelta.Patch);
    }

    [Fact]
    public async Task UnparseableFeedEntries_AreSkipped()
    {
        var advisor = Build(new StubFeed(new[] { "garbage", "", "0.12.12" }));

        var report = await advisor.GetReportAsync(CancellationToken.None);

        report.Find(Tool)!.Latest.Should().Be("0.12.12");
    }

    [Fact]
    public async Task RepeatedCalls_ReuseTheCachedAnswer()
    {
        var feed = new StubFeed(new[] { "0.12.12" });
        var advisor = Build(feed);

        var first = await advisor.GetReportAsync(CancellationToken.None);
        var second = await advisor.GetReportAsync(CancellationToken.None);

        second.Should().BeSameAs(first);
        // Two packages, one lookup each, for the whole process lifetime.
        feed.Calls.Should().Be(2);
    }

    private sealed class StubFeed : INuGetVersionFeed
    {
        private readonly IReadOnlyDictionary<string, IReadOnlyList<string>>? _byPackage;
        private readonly IReadOnlyList<string>? _versions;
        private int _calls;

        public StubFeed(IReadOnlyList<string>? versions)
        {
            _versions = versions;
        }

        public StubFeed(IReadOnlyDictionary<string, IReadOnlyList<string>> byPackage)
        {
            _byPackage = byPackage;
        }

        public int Calls => Volatile.Read(ref _calls);

        public Task<IReadOnlyList<string>?> GetPublishedVersionsAsync(
            string packageId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (_byPackage is not null)
            {
                return Task.FromResult(_byPackage.TryGetValue(packageId, out var found) ? found : null);
            }
            return Task.FromResult(_versions);
        }
    }

    private sealed class ThrowingFeed : INuGetVersionFeed
    {
        public Task<IReadOnlyList<string>?> GetPublishedVersionsAsync(
            string packageId,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("feed exploded");
    }
}
