using System;
using System.Collections.Generic;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Maps each wire format's severity vocabulary onto Herald's canonical level
/// KEY (<c>trace</c> / <c>debug</c> / <c>info</c> / <c>warn</c> / <c>error</c> /
/// <c>fatal</c>). This is the exact inverse of logcreator's encoder tables
/// (<c>internal/format/levels.go</c>): the encoder turns a canonical level into
/// each format's word/number, and this turns it back. The conformance fixtures
/// pin both directions against the same canonical event, so an encoder change
/// that this file does not mirror fails a vector.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why keys, not display names.</b> The pipeline's level registry resolves by
/// KEY (<c>levelRegistry.GetByKeyOrNull("info")</c>); the seed registers each
/// level with <c>Key = NameToKey(name)</c> which yields exactly these six keys.
/// Decoding straight to the key means the decoder never has to know the
/// operator's display name ("Information" vs "Info") — the registry owns that.
/// </para>
/// <para>
/// <b>Resolution contract.</b> Each <c>Resolve*</c> returns a canonical key on a
/// recognised value and <c>null</c> on an unrecognised one. <c>null</c> is the
/// caller's signal to apply the per-format omit rule (resolve to the current
/// minimum level) or to reject as malformed — that decision lives in the
/// decoder, not here, because it is format-specific.
/// </para>
/// </remarks>
internal static class LevelVocabulary
{
    // Canonical Herald keys. Named so a decoder never spells a key as a literal.
    public const string Trace = "trace";
    public const string Debug = "debug";
    public const string Info = "info";
    public const string Warn = "warn";
    public const string Error = "error";
    public const string Fatal = "fatal";

    /// <summary>
    /// Serilog level name (CLEF <c>@l</c>, Serilog-JSON <c>Level</c>). Inverse of
    /// the Go <c>serilogLevel</c> table. Case-insensitive; accepts both the
    /// Serilog spelling ("Verbose") and the Herald alias ("Trace").
    /// </summary>
    public static string? ResolveSerilog(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "verbose" or "trace" => Trace,
        "debug" => Debug,
        "information" or "info" => Info,
        "warning" or "warn" => Warn,
        "error" => Error,
        "fatal" or "critical" => Fatal,
        _ => null,
    };

    /// <summary>
    /// Lowercase status word (Datadog <c>status</c>, ECS <c>log.level</c>,
    /// logfmt/Loki/Splunk <c>level</c>). Inverse of the Go <c>lowerStatus</c>
    /// table — note Fatal encodes as "critical".
    /// </summary>
    public static string? ResolveStatusWord(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "trace" => Trace,
        "debug" => Debug,
        "info" => Info,
        // Datadog/ECS commonly emit "warn"; Serilog-on-ECS sometimes "warning".
        "warn" or "warning" => Warn,
        "error" => Error,
        "critical" or "fatal" or "crit" => Fatal,
        _ => null,
    };

    /// <summary>
    /// RFC-5424 / GELF numeric severity (0 emerg .. 7 debug). Inverse of the Go
    /// <c>syslogSeverity</c> table, widened so the whole 0-7 range maps to a
    /// sensible Herald level rather than only the six values the encoder emits.
    /// </summary>
    public static string? ResolveSyslogSeverity(int severity) => severity switch
    {
        0 or 1 or 2 => Fatal,   // emerg / alert / crit
        3 => Error,             // err
        4 => Warn,              // warning
        5 or 6 => Info,         // notice / info
        7 => Debug,             // debug (Herald has no separate notice/trace below debug here)
        _ => null,
    };

    /// <summary>
    /// OpenTelemetry severityNumber. Inverse of the Go <c>otlpSeverityNumber</c>
    /// table, widened to the full OTLP range (1-24) per the OTLP spec's bands so
    /// any conformant emitter maps, not just the six canonical points.
    /// 0 is "unspecified" and returns null so the decoder applies the
    /// current-minimum-level rule (per the level-gating contract).
    /// </summary>
    public static string? ResolveOtlpSeverityNumber(int number) => number switch
    {
        0 => null,                  // UNSPECIFIED — caller resolves to current min
        >= 1 and <= 4 => Trace,     // TRACE..TRACE4
        >= 5 and <= 8 => Debug,     // DEBUG..DEBUG4
        >= 9 and <= 12 => Info,     // INFO..INFO4
        >= 13 and <= 16 => Warn,    // WARN..WARN4
        >= 17 and <= 20 => Error,   // ERROR..ERROR4
        >= 21 and <= 24 => Fatal,   // FATAL..FATAL4
        _ => null,                  // out of band — caller resolves to current min
    };
}
