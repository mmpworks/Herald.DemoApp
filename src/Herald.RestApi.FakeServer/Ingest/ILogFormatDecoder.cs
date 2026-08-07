using System.Collections.Generic;
using MMP.Herald.Events;

namespace Herald.RestApi.FakeServer.Ingest;

/// <summary>
/// Decodes one wire line of a single format into zero or more
/// <see cref="LogEvent"/>s. A pure function over the line + a
/// <see cref="DecodeContext"/>: same input, same output, no I/O, no shared
/// state. The Composable seam — adding a format is adding one decoder, with no
/// change to the dispatcher or any other decoder.
/// </summary>
/// <remarks>
/// <para>
/// <b>One line, many events.</b> Most formats are one event per line. OTLP is one
/// envelope holding many <c>logRecords</c>; Loki is one push holding many
/// <c>streams[].values[]</c>. Returning a list (not a single event) keeps those
/// fan-outs honest — the dispatcher forwards each decoded event independently.
/// </para>
/// <para>
/// <b>Failure contract.</b> <see cref="TryDecode"/> returns <c>false</c> when the
/// line is malformed FOR THIS FORMAT (bad JSON, missing required field, garbage
/// severity). A <c>false</c> return is the dispatcher's signal to count the line
/// as malformed and skip it — a single bad line never aborts a batch. A
/// successful decode that yields an empty list (a valid-but-empty OTLP envelope)
/// returns <c>true</c> with no events.
/// </para>
/// </remarks>
internal interface ILogFormatDecoder
{
    /// <summary>The format this decoder owns.</summary>
    IngestFormat Format { get; }

    /// <summary>
    /// Decodes <paramref name="line"/> into <paramref name="events"/>. Returns
    /// <c>true</c> on a well-formed line (even if it yielded zero events),
    /// <c>false</c> on a malformed line.
    /// </summary>
    bool TryDecode(string line, DecodeContext context, out IReadOnlyList<LogEvent> events);
}
