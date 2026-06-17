// log-generator.jsx — RETIRED prototype synthesizer.
//
// 2026-05-23 (Tom): the original file fabricated log records, picked random
// levels and categories, and emitted them on a setInterval. All of that is
// now real: the FakeServer publishes envelopes into an in-memory stream
// buffer and the JSX pulls them via SSE through `LiveViewerApi` (see
// api-client.jsx). The synthetic generator path is gone.
//
// What's still here:
//
//   LogGen.ENRICHERS  — the canonical enricher name list that `app.jsx`'s
//                       DEFAULT_ENRICHERS array seeds from. The JSX uses
//                       these names as the *initial* panel contents until
//                       the server's hydrate response replaces them. Keeping
//                       the list here means a fresh page-load with no
//                       hydration completes shows something sensible
//                       instead of an empty panel.
//
//   LogGen.rand       — a tiny pick-an-integer helper kept because a few
//                       other JSX files import it for incidental jitter
//                       (band sample spacing, etc.). Real PRNG; no longer
//                       deterministic, since determinism only mattered for
//                       seeded synthetic logs.
//
// Everything else — CATEGORIES, ENR_VALUE, TEMPLATES, buildParts,
// pickLevel, pickCategory, makeLog, seedLogs — was prototype-only and is
// now sourced from the real server. If you need to re-add a synthetic
// fallback for offline demos, build it as a separate `synthetic-feed.jsx`
// and toggle via a query param; do not bring it back into this file.

const ENRICHERS = [
  // Identity / tenancy
  "user_id", "tenant_id", "session_id", "client_id",
  // Tracing
  "request_id", "trace_id", "span_id", "correlation_id",
  // Network / location
  "ip_address", "region", "hostname",
  // Service metadata
  "service", "version", "shard", "replica",
  // Request / response
  "http_method", "http_status", "path", "bytes",
  // Performance / outcomes
  "duration_ms", "retry_count", "error_code",
];

function rand(a, b) {
  return Math.floor(Math.random() * (b - a + 1)) + a;
}

window.LogGen = {
  ENRICHERS,
  rand,
};
