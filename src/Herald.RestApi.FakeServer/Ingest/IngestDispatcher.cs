using System;
using System.Collections.Generic;
using System.Text.Json;
using Herald.RestApi.FakeServer.Endpoints;
using Herald.RestApi.FakeServer.Ingest.Decoders;
using Microsoft.Extensions.Logging;
using MMP.Herald.Events;
using MMP.Herald.Levels;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Routes one wire line to the decoder that owns its format and returns the
/// decoded events. The single composition point for the multi-format ingest:
/// the eight JSON formats are sniffed by signature, the two TEXT formats are
/// reached by an explicit hint, and anything a sniff classifies as Herald-native
/// flows through the existing <see cref="LogEventJsonParser"/> so the loopback +
/// default producer contract is untouched.
/// </summary>
/// <remarks>
/// <para>
/// <b>Hint vs sniff.</b> An explicit hint (from <c>?format=</c> or
/// <c>Content-Type</c>) wins outright — it is the only way to reach the TEXT
/// formats and it lets a producer pin a format even when its line could sniff
/// ambiguously. With no hint, a JSON line is sniffed; a non-JSON line with no
/// hint is malformed (TEXT formats are never guessed).
/// </para>
/// <para>
/// <b>Decoder table.</b> Built once at construction. The dispatch is a dictionary
/// lookup keyed on <see cref="IngestFormat"/>, not a <c>switch</c> ladder — adding
/// a decoder is registering one entry, the Composable seam the decoders were
/// designed for.
/// </para>
/// </remarks>
internal sealed class IngestDispatcher
{
    private readonly IReadOnlyDictionary<IngestFormat, ILogFormatDecoder> _decoders;
    private readonly DecodeContext _context;
    private readonly ILogLevelRegistry _levelRegistry;
    private readonly ILogger _logger;

    public IngestDispatcher(
        ILogLevelRegistry levelRegistry,
        ICurrentMinimumLevelProvider currentMin,
        ILogger logger)
    {
        _levelRegistry = levelRegistry ?? throw new ArgumentNullException(nameof(levelRegistry));
        ArgumentNullException.ThrowIfNull(currentMin);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _context = new DecodeContext(levelRegistry, currentMin);
        _decoders = BuildDecoderTable();
    }

    private static IReadOnlyDictionary<IngestFormat, ILogFormatDecoder> BuildDecoderTable()
    {
        var decoders = new ILogFormatDecoder[]
        {
            new ClefDecoder(),
            new SerilogJsonDecoder(),
            new DatadogDecoder(),
            new EcsDecoder(),
            new OtlpDecoder(),
            new GelfDecoder(),
            new LokiDecoder(),
            new SplunkDecoder(),
            new SyslogDecoder(),
            new LogfmtDecoder(),
        };
        var table = new Dictionary<IngestFormat, ILogFormatDecoder>(decoders.Length);
        foreach (var decoder in decoders)
        {
            table[decoder.Format] = decoder;
        }
        return table;
    }

    /// <summary>
    /// Decodes one line under an optional format hint. Returns the decoded events
    /// (possibly empty) or null when the line is malformed for the resolved
    /// format. A null return is the caller's signal to count the line malformed.
    /// </summary>
    public IReadOnlyList<LogEvent>? Decode(string line, string? formatHint)
    {
        try
        {
            var hinted = IngestFormatHint.Resolve(formatHint);
            return hinted is { } format
                ? DecodeWithFormat(line, format)
                : DecodeBySniff(line);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Skipping malformed ingest line.");
            return null;
        }
    }

    // No hint: sniff JSON, route to the matched decoder, or fall back to the
    // Herald-native parser. A non-JSON line with no hint cannot be a JSON format
    // and cannot be a guessed TEXT format, so it is malformed.
    private IReadOnlyList<LogEvent>? DecodeBySniff(string line)
    {
        using var doc = JsonDocument.Parse(line); // throws JsonException on non-JSON → caught as malformed
        var format = FormatSniffer.Sniff(doc.RootElement);
        if (format is null)
        {
            _logger.LogDebug("Skipping ingest line: not a JSON object and no format hint.");
            return null;
        }
        return DecodeResolved(line, format.Value);
    }

    // Hinted: a TEXT format hint skips the JSON probe; a JSON format hint still
    // routes through the same resolved path.
    private IReadOnlyList<LogEvent>? DecodeWithFormat(string line, IngestFormat format) =>
        DecodeResolved(line, format);

    private IReadOnlyList<LogEvent>? DecodeResolved(string line, IngestFormat format)
    {
        if (format == IngestFormat.HeraldNative)
        {
            return DecodeNative(line);
        }
        if (!_decoders.TryGetValue(format, out var decoder))
        {
            _logger.LogDebug("No decoder registered for format {Format}.", format);
            return null;
        }
        return decoder.TryDecode(line, _context, out var events) ? events : null;
    }

    // Herald-native bridges to the existing parser so the loopback + default
    // producer path keeps its exact prior behaviour (single event or null).
    private IReadOnlyList<LogEvent>? DecodeNative(string line)
    {
        var logEvent = LogEventJsonParser.TryParse(line, _levelRegistry, _logger);
        return logEvent is null ? null : new[] { logEvent };
    }
}
