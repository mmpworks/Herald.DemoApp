using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMP.Herald.Events;
using MMP.Herald.Levels;
using MMP.Herald.Templating;
// Alias to disambiguate from Microsoft.Extensions.Logging.LogLevel — both
// types live in namespaces we already import. The Herald.OSS LogLevel is a
// record carrying (Key, DisplayName); the MS one is an enum used by ILogger.
using LogLevel = MMP.Herald.Levels.LogLevel;

namespace Herald.RestApi.FakeServer.Demo;

/// <summary>
/// The source the <see cref="LivePipelineHost"/> drains. Abstracted so the
/// isolation tests can drive a deterministic per-tenant feed without the Fake
/// timer. Emits <see cref="TenantLogEvent"/> items so the drain routes each event
/// to its tenant's pipeline.
/// </summary>
internal interface ILogEventSource
{
    /// <summary>The single output the consuming host reads. Items carry their tenant tag.</summary>
    System.Threading.Channels.ChannelReader<TenantLogEvent> Reader { get; }

    /// <summary>
    /// Enqueue an external-producer event for the given tenant. Updates the
    /// quiet-window gate so Fake-mode emission backs off. Returns true when accepted.
    /// </summary>
    bool EnqueueOutside(string tenant, LogEvent logEvent);
}

/// <summary>
/// Multiplexed source that feeds the live Herald.OSS pipelines. Replaces the
/// prior <c>SyntheticLogFeed</c> direct-to-SSE pusher. Two inputs converge on
/// one <see cref="ChannelReader{T}"/> the consuming hosted-service drains, routing
/// each <see cref="TenantLogEvent"/> to its tenant's pipeline.
/// </summary>
/// <remarks>
/// <para>
/// <b>Modes.</b>
/// </para>
/// <list type="bullet">
///   <item>
///     <description>
///       <b>Fake</b> — timer-driven 7-level weighted-mix generator ported from
///       <c>SyntheticLogFeed</c>. Custom (operator-created) levels share a
///       fixed weight budget so a freshly POSTed level surfaces within one
///       snapshot refresh. Skips any tick where an external producer wrote
///       to the Outside input within <see cref="LogEventSourceOptions.QuietWindow"/>.
///     </description>
///   </item>
///   <item>
///     <description>
///       <b>Outside</b> — bounded channel fed by callers (the
///       <c>/api/logs/incoming</c> endpoint). Calling <see cref="EnqueueOutside"/>
///       updates <see cref="LastIncomingAtTicks"/>, which is the gate Fake mode
///       reads each tick.
///     </description>
///   </item>
/// </list>
/// <para>
/// <b>Single output.</b> Both modes write to <c>_output</c>; consumers read
/// <see cref="Reader"/> exactly once. Backpressure is bounded with
/// <see cref="BoundedChannelFullMode.DropOldest"/> on the Outside channel so a
/// stuck pipeline drains the loud producer first rather than blocking it; the
/// Fake-mode emitter writes to an unbounded output because its own timer rate
/// limits emissions.
/// </para>
/// <para>
/// <b>Concurrency.</b> <see cref="LastIncomingAtTicks"/> is the only state
/// shared across the Outside writer thread and the Fake-mode timer thread.
/// It is a <see cref="long"/> accessed via <see cref="Interlocked.Exchange(ref long, long)"/>
/// and <see cref="Interlocked.Read(ref long)"/> so 32-bit hosts see atomic
/// writes; <see cref="DateTimeOffset"/> is a 16-byte struct and is not safe to
/// share without locking, which is why we carry the ticks count instead.
/// </para>
/// <para>
/// <b>Custom levels.</b> The Fake-mode emitter snapshots
/// <see cref="ILogLevelRegistry"/> every <see cref="LevelSnapshotTtl"/> so an
/// operator-created level the SPA just POSTed surfaces in the feed within
/// ~500ms + cadence. Built-in names (Critical/Error/Warning/Information/Debug/
/// Trace and the spec aliases Fatal/Verbose) get production-realistic weights;
/// custom levels share a 25-point budget evenly so the demo always carries
/// at least some traffic at every operator-added level.
/// </para>
/// </remarks>
internal sealed class LogEventSource : IHostedService, ILogEventSource, IDisposable
{
    private readonly LogEventSourceOptions _options;
    private readonly ILogger<LogEventSource> _logger;
    private readonly ILogLevelRegistry _levelRegistry;
    private readonly Channel<TenantLogEvent> _output;
    private readonly Channel<TenantLogEvent> _outside;
    private readonly TimeProvider _clock;
    private readonly Random _random = new();

    // The tenant Fake-mode events are stamped with, and the default for Outside
    // enqueues that don't name one. The DemoApp's single-tenant case carries the
    // seed tenant; a two-tenant proof sets the round-robin set so Fake traffic
    // covers both. Set once during construction from options; read on the hot path.
    private readonly string _seedTenant;
    private readonly IReadOnlyList<string> _fakeTenants;

    private long _lastIncomingAtTicks;
    private long _sequence;
    private CancellationTokenSource? _runCts;
    private Task? _fakeLoop;
    private Task? _outsideLoop;

    // Snapshot cache for the per-pipeline level list. The feed cadence
    // (100-1000ms) is too fast to walk the registry on every emission;
    // refreshing every 500ms gives an operator a "create level → see it in
    // the feed in <= 500ms + cadence" experience.
    private static readonly TimeSpan LevelSnapshotTtl = TimeSpan.FromMilliseconds(500);
    private DateTimeOffset _snapshotExpiresAt;
    private IReadOnlyList<WeightedLevel> _levelSnapshot = Array.Empty<WeightedLevel>();
    private int _snapshotTotalWeight;

    public LogEventSource(
        IOptions<LogEventSourceOptions> options,
        ILogLevelRegistry levelRegistry,
        ILogger<LogEventSource> logger,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(levelRegistry);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options.Value;
        _levelRegistry = levelRegistry;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;

        _seedTenant = string.IsNullOrWhiteSpace(_options.SeedTenant)
            ? MMP.Herald.Quick.HeraldTenant.Default
            : _options.SeedTenant;
        // Fake traffic covers this set, round-robin. Defaults to the single seed
        // tenant (DemoApp), so the single-tenant case is the N=1 of the proof.
        _fakeTenants = _options.FakeTenants is { Count: > 0 } configured
            ? configured
            : new[] { _seedTenant };

        // Output channel: single-reader (the drain hosted-service), multi-writer
        // (Fake-tick + Outside-drain). Unbounded so a slow consumer never blocks the
        // Fake timer; the drain runs at pipeline ingest speed, far faster than cadence.
        _output = Channel.CreateUnbounded<TenantLogEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        // Outside channel: bounded with DropOldest so a misbehaving producer cannot
        // grow the queue without bound. DropOldest (not DropNewest) because losing the
        // oldest pending external event is less surprising than rejecting the latest write.
        _outside = Channel.CreateBounded<TenantLogEvent>(new BoundedChannelOptions(_options.OutsideCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
    }

    /// <summary>
    /// The single output the consuming hosted-service reads. Both Fake-mode
    /// emissions and Outside-mode forwards land here in arrival order, each tagged
    /// with the tenant the drain routes it to.
    /// </summary>
    public ChannelReader<TenantLogEvent> Reader => _output.Reader;

    /// <summary>
    /// Most recent time (as <see cref="DateTimeOffset.UtcTicks"/>) at which an
    /// external producer wrote to the Outside input. Read by Fake-mode each
    /// tick to decide whether to skip. Public for tests + diagnostics.
    /// </summary>
    public long LastIncomingAtTicks => Interlocked.Read(ref _lastIncomingAtTicks);

    /// <summary>
    /// Enqueue an event from the external producer (the
    /// <c>/api/logs/incoming</c> endpoint). Updates
    /// <see cref="LastIncomingAtTicks"/> first so a Fake tick landing between
    /// the write and the gate read still sees Outside as active.
    /// </summary>
    /// <returns>
    /// True when the event was accepted; false only when the channel is
    /// completed (shutdown). DropOldest semantics mean a full channel still
    /// accepts the write and silently drops the oldest pending event.
    /// </returns>
    public bool EnqueueOutside(LogEvent logEvent) => EnqueueOutside(_seedTenant, logEvent);

    /// <summary>
    /// Enqueue an external-producer event for a specific tenant. The
    /// <c>/api/logs/incoming</c> endpoint is the default-tenant producer path, so it
    /// uses the single-arg overload; a tenant-scoped producer names the tenant here.
    /// </summary>
    public bool EnqueueOutside(string tenant, LogEvent logEvent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentNullException.ThrowIfNull(logEvent);
        // Touch the gate BEFORE writing. If we wrote first and the Fake tick ran in the
        // gap between the write and the tick-update, it would emit a fake event right
        // after a real one — small but visible to operators watching the console.
        Interlocked.Exchange(ref _lastIncomingAtTicks, _clock.GetUtcNow().UtcTicks);
        return _outside.Writer.TryWrite(new TenantLogEvent(tenant, logEvent));
    }

    // --- IHostedService ---------------------------------------------------

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _runCts.Token;

        _logger.LogInformation(
            "LogEventSource starting. Fake cadence {MinMs}-{MaxMs}ms; quiet window {QuietMs}ms; outside capacity {Cap}.",
            (int)_options.FakeMinInterval.TotalMilliseconds,
            (int)_options.FakeMaxInterval.TotalMilliseconds,
            (int)_options.QuietWindow.TotalMilliseconds,
            _options.OutsideCapacity);

        _fakeLoop = Task.Run(() => RunFakeLoopAsync(token), token);
        _outsideLoop = Task.Run(() => RunOutsideLoopAsync(token), token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Complete the outside writer first so RunOutsideLoopAsync drains and
        // exits cleanly; then cancel the run token so the Fake loop wakes and
        // exits.
        _outside.Writer.TryComplete();
        _runCts?.Cancel();

        var loops = new[] { _fakeLoop, _outsideLoop }
            .Where(static t => t is not null)
            .Select(static t => t!)
            .ToArray();
        if (loops.Length > 0)
        {
            try
            {
                await Task.WhenAll(loops).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* expected on shutdown */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LogEventSource shutdown observed a loop exception; treating as fatal-to-source only.");
            }
        }

        _output.Writer.TryComplete();
    }

    public void Dispose()
    {
        _runCts?.Dispose();
        _runCts = null;
    }

    // --- Loops ------------------------------------------------------------

    /// <summary>
    /// Forwards events from the Outside channel to the single output. Runs as
    /// its own task so the Fake-mode loop's
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/> never blocks
    /// Outside-mode forwarding.
    /// </summary>
    private async Task RunOutsideLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var logEvent in _outside.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await _output.Writer.WriteAsync(logEvent, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* expected on shutdown */ }
    }

    /// <summary>
    /// Drives the Fake-mode emitter. Each tick checks the quiet-window gate
    /// before emitting; a recent Outside write suppresses one tick so the
    /// console stays clean while an external producer is active.
    /// </summary>
    private async Task RunFakeLoopAsync(CancellationToken token)
    {
        var quietWindowTicks = _options.QuietWindow.Ticks;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Gate read: a recent Outside write quiets one Fake tick.
                // The comparison is deliberately "absolute delta in ticks"
                // rather than DateTimeOffset arithmetic so we never allocate
                // a struct just to ask "how long since?" on the hot path.
                var nowTicks = _clock.GetUtcNow().UtcTicks;
                var lastTicks = Interlocked.Read(ref _lastIncomingAtTicks);
                if (nowTicks - lastTicks >= quietWindowTicks)
                {
                    var sequence = Interlocked.Increment(ref _sequence);
                    var fake = BuildFakeEvent(sequence);
                    if (fake is not null)
                    {
                        // Round-robin the Fake event across the configured tenants so a
                        // two-tenant proof shows traffic on BOTH; the single-tenant DemoApp
                        // has one entry, so this is the seed tenant every tick.
                        var tenant = _fakeTenants[(int)((sequence - 1) % _fakeTenants.Count)];
                        await _output.Writer.WriteAsync(new TenantLogEvent(tenant, fake), token)
                            .ConfigureAwait(false);
                    }
                }

                await Task.Delay(NextInterval(), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* expected on shutdown */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fake-mode loop exited unexpectedly; outside mode continues.");
        }
    }

    private TimeSpan NextInterval()
    {
        var minMs = (int)_options.FakeMinInterval.TotalMilliseconds;
        var maxMs = (int)_options.FakeMaxInterval.TotalMilliseconds;
        if (maxMs <= minMs)
        {
            return _options.FakeMinInterval;
        }
        return TimeSpan.FromMilliseconds(_random.Next(minMs, maxMs));
    }

    // --- Fake-event generation -------------------------------------------

    private LogEvent? BuildFakeEvent(long sequence)
    {
        var level = PickLevel();
        if (level is null)
        {
            // Registry is empty during the boot race between hosted-service
            // start and the level-registry hydration. Skip this tick; the
            // next refresh covers us.
            return null;
        }

        var sample = SampleTemplates[_random.Next(SampleTemplates.Length)];
        var rawProperties = sample.PropertyBuilder(_random);
        var properties = ToLogProperties(rawProperties);
        // "GEN - " marks every event from the synthetic source so the operator
        // can tell generated demo traffic from real events an external producer
        // POSTs to /api/logs/incoming. One prefix point keeps it DRY — the
        // templates and renderers stay clean.
        var message = "GEN - " + sample.Render(rawProperties);

        // A null sample category is the honest "no category" case: real logs often
        // have none, so the demo emits a realistic mix. LogCategory.None is the
        // empty-string sentinel the JsonFormatter writes as "" and the SPA renders
        // without a category chip.
        var category = sample.Category is null ? LogCategory.None : new LogCategory(sample.Category);

        return new LogEvent(
            TimeUtc: _clock.GetUtcNow(),
            Level: level,
            Category: category,
            MessageTemplate: "GEN - " + sample.Template,
            Message: message,
            Properties: properties,
            Context: LogEvent.EmptyContext,
            EventId: new LogEventId((int)(sequence & int.MaxValue), "demo"),
            CausedBy: null,
            GenSource: null);
    }

    private static IReadOnlyList<LogProperty> ToLogProperties(IReadOnlyDictionary<string, object?> raw)
    {
        if (raw.Count == 0) return LogEvent.EmptyProperties;
        var list = new LogProperty[raw.Count];
        var index = 0;
        foreach (var kvp in raw)
        {
            list[index++] = new LogProperty(kvp.Key, kvp.Value);
        }
        return list;
    }

    // --- Level pick + snapshot -------------------------------------------

    /// <summary>
    /// Picks a level from the current snapshot using the cached weighted
    /// distribution. Returns null when the registry is empty (boot race).
    /// </summary>
    private LogLevel? PickLevel()
    {
        EnsureSnapshotFresh();
        if (_snapshotTotalWeight <= 0 || _levelSnapshot.Count == 0)
        {
            return null;
        }
        var roll = _random.Next(_snapshotTotalWeight);
        var accumulator = 0;
        foreach (var entry in _levelSnapshot)
        {
            accumulator += entry.Weight;
            if (roll < accumulator)
            {
                return entry.Level;
            }
        }
        // Defensive — only reachable on a torn read (very rare given the
        // snapshot is assigned atomically).
        return _levelSnapshot[^1].Level;
    }

    /// <summary>
    /// Refreshes the per-level snapshot from <see cref="ILogLevelRegistry"/>
    /// when the TTL expires. Built-in level keys get production-realistic
    /// weights; custom levels share a 25-point budget evenly so an
    /// operator-created level always shows up in the feed.
    /// </summary>
    private void EnsureSnapshotFresh()
    {
        var now = _clock.GetUtcNow();
        if (now < _snapshotExpiresAt && _levelSnapshot.Count > 0)
        {
            return;
        }

        var registered = _levelRegistry.GetRegisteredLevels();
        ApplySnapshot(registered);
        _snapshotExpiresAt = now + LevelSnapshotTtl;
    }

    /// <summary>
    /// Assigns weights to the level list and stores the result. Demo-friendly
    /// distribution that shows activity at EVERY level regardless of the
    /// operator's min-level setting:
    /// Critical/Fatal=8, Error=15, Warning=22, Information=25, Debug=20,
    /// Trace/Verbose=10. Custom levels share 25 points across them.
    /// </summary>
    private void ApplySnapshot(IReadOnlyList<RegisteredLogLevel> levels)
    {
        if (levels.Count == 0)
        {
            _levelSnapshot = Array.Empty<WeightedLevel>();
            _snapshotTotalWeight = 0;
            return;
        }

        var weighted = new List<WeightedLevel>(levels.Count);
        var customLevels = new List<LogLevel>();
        foreach (var registered in levels)
        {
            var level = registered.Level;
            var builtinWeight = BuiltinWeightOrZero(level.Key);
            if (builtinWeight > 0)
            {
                weighted.Add(new WeightedLevel(level, builtinWeight));
            }
            else
            {
                customLevels.Add(level);
            }
        }
        // Custom budget: 25 points spread across the custom names so the
        // first ~5 each get ~5pts and more dilute that proportionally.
        if (customLevels.Count > 0)
        {
            var perCustom = Math.Max(1, 25 / customLevels.Count);
            foreach (var custom in customLevels)
            {
                weighted.Add(new WeightedLevel(custom, perCustom));
            }
        }

        _levelSnapshot = weighted;
        _snapshotTotalWeight = weighted.Sum(static w => w.Weight);
    }

    /// <summary>
    /// Returns the built-in weight for a Herald-canonical level key, or 0
    /// when the key is an operator-created custom level. Case-insensitive
    /// and tolerant of the spec aliases (fatal ≡ critical, verbose ≡ trace).
    /// </summary>
    private static int BuiltinWeightOrZero(string key) => key.ToLowerInvariant() switch
    {
        "fatal" or "critical" => 8,
        "error" => 15,
        "warning" or "warn" => 22,
        "information" or "info" => 25,
        "debug" => 20,
        "verbose" or "trace" => 10,
        _ => 0,
    };

    private readonly record struct WeightedLevel(LogLevel Level, int Weight);

    // --- Templates (ported from SyntheticLogFeed) ------------------------

    private sealed record SampleTemplate(
        string? Category,
        string Template,
        Func<Random, IReadOnlyDictionary<string, object?>> PropertyBuilder,
        Func<IReadOnlyDictionary<string, object?>, string> Renderer)
    {
        public string Render(IReadOnlyDictionary<string, object?> properties) => Renderer(properties);
    }

    private static readonly SampleTemplate[] SampleTemplates =
    {
        new(
            Category: "order-service",
            Template: "Order {OrderId} completed for customer {CustomerId} in {ElapsedMs}ms",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["OrderId"] = "ord-" + r.Next(10_000, 99_999),
                ["CustomerId"] = "cust-" + r.Next(100, 999),
                ["ElapsedMs"] = r.Next(8, 240),
            },
            Renderer: p => $"Order {p["OrderId"]} completed for customer {p["CustomerId"]} in {p["ElapsedMs"]}ms"),

        new(
            Category: "auth",
            Template: "User {UserId} signed in from {IpAddress}",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["UserId"] = "user-" + r.Next(1000, 9999),
                ["IpAddress"] = $"10.0.{r.Next(1, 255)}.{r.Next(1, 255)}",
            },
            Renderer: p => $"User {p["UserId"]} signed in from {p["IpAddress"]}"),

        new(
            Category: "health-check",
            Template: "Health check {CheckName} reported {Status}",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["CheckName"] = PickHealthCheckName(r),
                ["Status"] = r.Next(10) < 9 ? "Healthy" : "Degraded",
            },
            Renderer: p => $"Health check {p["CheckName"]} reported {p["Status"]}"),

        new(
            Category: "health-check",
            Template: "Cache miss for key {CacheKey}",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["CacheKey"] = $"user:profile:{r.Next(1000, 9999)}",
            },
            Renderer: p => $"Cache miss for key {p["CacheKey"]}"),

        new(
            Category: "order-service",
            Template: "Background job {JobId} succeeded after {Attempts} attempts",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["JobId"] = "job-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                ["Attempts"] = r.Next(1, 4),
            },
            Renderer: p => $"Background job {p["JobId"]} succeeded after {p["Attempts"]} attempts"),

        new(
            Category: "billing",
            Template: "Invoice {InvoiceId} processed for customer {CustomerId} amount {AmountCents}c",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["InvoiceId"] = "inv-" + r.Next(100_000, 999_999),
                ["CustomerId"] = "cust-" + r.Next(100, 999),
                ["AmountCents"] = r.Next(99, 99_999),
            },
            Renderer: p => $"Invoice {p["InvoiceId"]} processed for customer {p["CustomerId"]} amount {p["AmountCents"]}c"),

        new(
            Category: "billing",
            Template: "Payment {PaymentId} authorized via {Method}",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["PaymentId"] = "pay-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                ["Method"] = (r.Next(3)) switch { 0 => "card", 1 => "ach", _ => "wire" },
            },
            Renderer: p => $"Payment {p["PaymentId"]} authorized via {p["Method"]}"),

        // --- Realistic variety: events with NO category (Category: null -> ---
        // LogCategory.None) and some with no structured {Token} at all. Real logs
        // frequently carry neither, so the demo no longer makes category look
        // mandatory. Herald.OSS gates on LEVEL only - category is downstream
        // pass-through metadata - so these are fully valid events.

        // Structured tokens, but no category.
        new(
            Category: null,
            Template: "Request {RequestId} completed with {StatusCode} in {ElapsedMs}ms",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["RequestId"] = "req-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                ["StatusCode"] = (r.Next(10) < 8) ? 200 : (r.Next(2) == 0 ? 404 : 500),
                ["ElapsedMs"] = r.Next(2, 180),
            },
            Renderer: p => $"Request {p["RequestId"]} completed with {p["StatusCode"]} in {p["ElapsedMs"]}ms"),

        new(
            Category: null,
            Template: "Connection {ConnId} closed after {Bytes} bytes",
            PropertyBuilder: r => new Dictionary<string, object?>
            {
                ["ConnId"] = "conn-" + r.Next(1000, 9999),
                ["Bytes"] = r.Next(64, 1_048_576),
            },
            Renderer: p => $"Connection {p["ConnId"]} closed after {p["Bytes"]} bytes"),

        // Plain message, no structured {Token} and no category - the simplest real
        // log shape. The SPA renders it as a single plain run (no inline tints).
        new(
            Category: null,
            Template: "Configuration reloaded from disk",
            PropertyBuilder: static _ => new Dictionary<string, object?>(),
            Renderer: static _ => "Configuration reloaded from disk"),

        new(
            Category: null,
            Template: "Garbage collection completed",
            PropertyBuilder: static _ => new Dictionary<string, object?>(),
            Renderer: static _ => "Garbage collection completed"),

        new(
            Category: null,
            Template: "Worker heartbeat ok",
            PropertyBuilder: static _ => new Dictionary<string, object?>(),
            Renderer: static _ => "Worker heartbeat ok"),
    };

    private static readonly string[] HealthCheckNames =
    {
        "database",
        "cache",
        "queue",
        "search",
        "object-store",
    };

    private static string PickHealthCheckName(Random r) =>
        HealthCheckNames[r.Next(HealthCheckNames.Length)];
}

/// <summary>
/// Tunables for <see cref="LogEventSource"/>. Bound from
/// <c>FakeServerOptions.Demo</c> by the host wiring; defaults match the
/// retired SyntheticLogFeed's cadence + a 5s quiet window per Steve's spec.
/// </summary>
internal sealed class LogEventSourceOptions
{
    /// <summary>
    /// Minimum delay between Fake-mode emissions. Inherited from
    /// <c>DemoOptions.SyntheticLogFeedMinInterval</c>.
    /// </summary>
    public TimeSpan FakeMinInterval { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Maximum delay between Fake-mode emissions.</summary>
    public TimeSpan FakeMaxInterval { get; set; } = TimeSpan.FromMilliseconds(1000);

    /// <summary>
    /// Time after the most recent Outside write during which Fake-mode emits
    /// nothing. Default 5s per Steve's spec; an external producer that pauses
    /// briefly does not have Fake events injected mid-stream.
    /// </summary>
    public TimeSpan QuietWindow { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Bounded capacity for the Outside channel. A misbehaving producer hits
    /// DropOldest at this depth rather than growing memory without bound.
    /// </summary>
    public int OutsideCapacity { get; set; } = 10_000;

    /// <summary>
    /// The tenant Fake events default to and Outside enqueues fall back to. The
    /// DemoApp sets this to the seed tenant; empty resolves to
    /// <c>HeraldTenant.Default</c>.
    /// </summary>
    public string? SeedTenant { get; set; }

    /// <summary>
    /// The tenant set Fake-mode round-robins traffic across. Empty/null means the
    /// single <see cref="SeedTenant"/> (the DemoApp's N=1 case). A two-tenant proof
    /// sets Company A + Company B so the demo feed shows traffic on both.
    /// </summary>
    public IReadOnlyList<string>? FakeTenants { get; set; }
}
