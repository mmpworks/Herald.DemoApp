// capture-store.jsx — client-side bridge for "capture a run, compare two runs".
//
// The Live Viewer and the Logfile Comparer are two separate SPAs (two HTML
// pages, two React roots). The flight-recorder demo needs to cross that
// boundary: the operator captures the current feed buffer to a NAMED run in
// the Live Viewer, then loads two captured runs into the Comparer's dual pane.
// localStorage is the bridge — same mechanism the ComparerStore adapter
// already uses, just a dedicated namespace so captured runs survive the page
// hop. No server change: capture is a snapshot of what the SPA already holds.
//
// Why this matters for the demo: capture a "perfect run" (no error trips, the
// flight recorder holds quiet events) and a "bad run" (an Error trips, the FR
// dumps the buffered pre-crash tail). Diff them in the Comparer and the
// `b-only` (`+`) rows ARE the recorder's recovered tail — that's the payoff.

(function () {
  var STORAGE_PREFIX = "herald:capture:";
  var INDEX_KEY = STORAGE_PREFIX + "index";   // array of run metadata
  var RUN_KEY_PREFIX = STORAGE_PREFIX + "run:"; // per-run line payload
  // Keep the stored set small — runs can be thousands of rows each, and
  // localStorage is a few MB total. Two is the working set the compare view
  // needs; we keep a little history so the operator can re-pick a prior run.
  var MAX_RUNS = 6;

  // Monotonic suffix so two captures in the same millisecond can't collide on
  // `run-<ts>` (which would alias their payload keys). Human-paced clicks are
  // already seconds apart, but the counter makes the id unique regardless.
  var _runSeq = 0;

  // ── Compare-shape normalization ──────────────────────────────────────
  // The diff engine + compare view read log rows shaped like log-data.jsx's
  // output: { id, t, level, category, parts, msg, signature, line }. A live
  // feed event (api-client's normalizeEnvelopeToFeedEvent output) carries
  // { id, t, level, category, parts, msg, enricherFields, eventId, timestamp }
  // — no `line`, no `signature`. We add both here so a captured run drops
  // straight into the compare view with no special-casing downstream.
  //
  //   • line — the 1-based position within THIS run. The diff engine uses it
  //     as a per-file unique key when pairing rows, and LogRow prints it as
  //     the line number. It must be unique per run, so we assign by index.
  //   • signature — a STRUCTURAL key: the message skeleton with values
  //     stripped, plus the category. Two events from the same log statement
  //     (same template, different values) get the SAME signature, which is
  //     exactly what lets the diff engine pair them across the perfect/bad
  //     runs and classify value drift as "changed" rather than two -only rows.

  // Build the structural signature from the parts array. String runs stay
  // verbatim (they're the template's fixed text); enricher/category tokens
  // collapse to a `{name}` placeholder so the VALUE doesn't enter the key.
  // Falls back to the raw msg when parts are absent.
  function signatureFromParts(parts, category, msg) {
    var cat = category || "";
    if (!Array.isArray(parts) || parts.length === 0) {
      return cat + "#" + (msg || "");
    }
    var skeleton = "";
    for (var i = 0; i < parts.length; i++) {
      var p = parts[i];
      if (typeof p === "string") {
        skeleton += p;
      } else if (p && p.kind === "enricher") {
        skeleton += "{" + (p.name || "enricher") + "}";
      } else if (p && p.kind === "category") {
        // The category token's TEXT is the template's leading phrase
        // ("Request", "Query") — keep it; it's structural, not a value.
        skeleton += (typeof p.text === "string" ? p.text : "");
      } else if (p && typeof p.text === "string") {
        skeleton += p.text;
      }
    }
    return cat + "#" + skeleton;
  }

  // One feed event → one compare-shape row. `lineNo` is 1-based.
  function normalizeFeedEventForCompare(evt, lineNo) {
    if (!evt || typeof evt !== "object") return null;
    return {
      id: typeof evt.id === "number" ? evt.id : lineNo,
      t: typeof evt.t === "number" ? evt.t : Date.now(),
      level: evt.level,
      category: evt.category || null,
      // Copy parts so a later mutation of the live buffer can't reach back
      // into a frozen capture. Token objects are shallow-cloned.
      parts: Array.isArray(evt.parts)
        ? evt.parts.map(function (p) { return typeof p === "string" ? p : Object.assign({}, p); })
        : null,
      msg: typeof evt.msg === "string" ? evt.msg : "",
      signature: signatureFromParts(evt.parts, evt.category, evt.msg),
      line: lineNo,
    };
  }

  // Normalize a whole buffer into a compare-ready lines array. Line numbers
  // are contiguous over the KEPT rows (1, 2, 3, …) — a dropped (null) event
  // doesn't burn a line number, so the diff engine's per-file line key never
  // has gaps and the displayed line numbers stay sequential.
  function normalizeBuffer(feedEvents) {
    var out = [];
    if (!Array.isArray(feedEvents)) return out;
    for (var i = 0; i < feedEvents.length; i++) {
      var row = normalizeFeedEventForCompare(feedEvents[i], out.length + 1);
      if (row) out.push(row);
    }
    return out;
  }

  // ── Storage helpers ──────────────────────────────────────────────────
  function readIndex() {
    try {
      var raw = localStorage.getItem(INDEX_KEY);
      var arr = raw ? JSON.parse(raw) : [];
      return Array.isArray(arr) ? arr : [];
    } catch (e) {
      return [];
    }
  }

  function writeIndex(index) {
    try {
      localStorage.setItem(INDEX_KEY, JSON.stringify(index));
    } catch (e) { /* quota — non-fatal; capture just won't persist */ }
  }

  function runKey(id) {
    return RUN_KEY_PREFIX + id;
  }

  // Drop the oldest runs beyond MAX_RUNS, clearing their payloads too so we
  // don't leak orphaned run:* keys. Returns the trimmed index.
  function enforceCap(index) {
    if (index.length <= MAX_RUNS) return index;
    var keep = index.slice(0, MAX_RUNS);
    var drop = index.slice(MAX_RUNS);
    for (var i = 0; i < drop.length; i++) {
      try { localStorage.removeItem(runKey(drop[i].id)); } catch (e) {}
    }
    return keep;
  }

  // ── Public API ───────────────────────────────────────────────────────

  // Capture the current feed buffer to a named run. Newest-first in the
  // index. Returns the run metadata, or null if there was nothing to capture.
  function captureRun(name, feedEvents) {
    var lines = normalizeBuffer(feedEvents);
    if (lines.length === 0) return null;
    _runSeq += 1;
    var id = "run-" + Date.now() + "-" + _runSeq;
    var meta = {
      id: id,
      name: (name && String(name).trim()) || "Captured run",
      capturedAt: new Date().toISOString(),
      lineCount: lines.length,
    };
    try {
      localStorage.setItem(runKey(id), JSON.stringify(lines));
    } catch (e) {
      // Payload didn't fit — don't index a run we can't load back.
      return null;
    }
    var index = enforceCap([meta].concat(readIndex()));
    writeIndex(index);
    // Let any mounted Comparer tab refresh its captured-runs list live.
    try {
      window.dispatchEvent(new CustomEvent("herald:capture-changed", {
        detail: { id: id, action: "add" },
      }));
    } catch (e) {}
    return meta;
  }

  // Run metadata list, newest-first. (No line payloads — cheap to call.)
  function listRuns() {
    return readIndex();
  }

  // Full lines array for one run, or null if it's gone.
  function getRun(id) {
    try {
      var raw = localStorage.getItem(runKey(id));
      var lines = raw ? JSON.parse(raw) : null;
      return Array.isArray(lines) ? lines : null;
    } catch (e) {
      return null;
    }
  }

  // Remove one run (metadata + payload).
  function removeRun(id) {
    var index = readIndex().filter(function (m) { return m.id !== id; });
    writeIndex(index);
    try { localStorage.removeItem(runKey(id)); } catch (e) {}
    try {
      window.dispatchEvent(new CustomEvent("herald:capture-changed", {
        detail: { id: id, action: "remove" },
      }));
    } catch (e) {}
  }

  window.HeraldCaptureStore = {
    captureRun: captureRun,
    listRuns: listRuns,
    getRun: getRun,
    removeRun: removeRun,
    // Exposed for tests + reuse: the normalizers are pure functions.
    normalizeFeedEventForCompare: normalizeFeedEventForCompare,
    normalizeBuffer: normalizeBuffer,
    signatureFromParts: signatureFromParts,
  };
})();
