// app.jsx — main shell. Toolbar + feed on the left, PanelStack on the right
// with Levels / Categories / Enrichers panels.

const BANDING_OPTIONS = [
  { kind: "none",  value: 0,         label: "Off" },
  { kind: "lines", value: 10,        label: "Every 10 lines" },
  { kind: "lines", value: 25,        label: "Every 25 lines" },
  { kind: "lines", value: 100,       label: "Every 100 lines" },
  { kind: "time",  value: 1000,      label: "1 second" },
  { kind: "time",  value: 15000,     label: "15 seconds" },
  { kind: "time",  value: 30000,     label: "30 seconds" },
  { kind: "time",  value: 60000,     label: "1 minute" },
  { kind: "time",  value: 5*60000,   label: "5 minutes" },
  { kind: "time",  value: 10*60000,  label: "10 minutes" },
  { kind: "time",  value: 30*60000,  label: "30 minutes" },
  { kind: "time",  value: 60*60000,  label: "1 hour" },
  { kind: "time",  value: 2*60*60000,label: "2 hours" },
  { kind: "time",  value: 6*60*60000,label: "6 hours" },
  { kind: "time",  value: 24*60*60000,label: "1 day" },
];

const TWEAK_DEFAULTS = /*EDITMODE-BEGIN*/{
  "density": "regular",
  "sidebarSide": "right",
  "tone": "cool",
  "accentHue": 220,
  "streamRate": 6,
  "rowFont": "IBM Plex Mono",
  "rowFontSize": 12,
  "theme": "dark"
}/*EDITMODE-END*/;

const FONT_OPTIONS = [
  "IBM Plex Mono",
  "JetBrains Mono",
  "Fira Code",
  "Geist Mono",
  "ui-monospace",
];

// Default styles for the 3 categories. Each gets a distinct hue family so
// they're scannable in the category column.
const DEFAULT_CATEGORIES = [
  { id: "cat-request",  name: "request",  color: "#5BB6F4", bg: "" },
  { id: "cat-database", name: "database", color: "#7CD992", bg: "" },
  { id: "cat-system",   name: "system",   color: "#B58CE8", bg: "" },
].map((c) => ({ ...c, active: false, bold: false, italic: false, underline: false, strike: false }));

// 22 enricher names — match the list emitted by the log generator. Colours
// rotate through a varied but harmonious palette so they're distinguishable.
const ENRICHER_PALETTE = [
  "#5BB6F4", "#7CD992", "#E8C547", "#F08A4B", "#E84C5C",
  "#B58CE8", "#7B8CF4", "#5FD1A1", "#D871A8", "#9AA0A8",
  "#A4D158",
];
// Enrichers default `active: true` — opt-out model per Steve 2026-05-23.
// Adding an enricher means the operator wants to see it tinted right away;
// they can clear individual enrichers from the tagged panel if they don't
// want a particular token coloured. Asymmetric with DEFAULT_CATEGORIES,
// which stays opt-in (`active: false`) per the pass-through structured-JSON
// rule. See `project_pinia_scope_rules.md`.
const DEFAULT_ENRICHERS = LogGen.ENRICHERS.map((name, i) => ({
  id: `enr-${name}`,
  name,
  color: ENRICHER_PALETTE[i % ENRICHER_PALETTE.length],
  bg: "",
  active: true,
  bold: false, italic: false, underline: i === 5 /* span_id starts underlined as a demo */ , strike: false,
}));

// ── Server-state build helpers ─────────────────────────────────────────
// Pipeline truth (levels / categories / enrichers / minLevel / flightRecorder)
// comes from the server JSON on every boot. Pinia caches NONE of this.
// See `project_pinia_scope_rules.md` for the rule. The helpers below take
// the server response and emit the SPA's level/tagged item shape FROM
// SCRATCH — there is no `prev` parameter, no merge with cached state.
//
// Decoration policy when the server omits a field:
//   - color    → DEFAULT_NEUTRAL_GREY
//   - bold/italic/underline/strike → false
//   - visible  → true (operator UX flag, not pipeline truth)
//   - focus1/focus2 → false (operator UX flag, transient per session)
//   - active (tagged) → ASYMMETRIC per Steve 2026-05-23:
//       categories default false (opt-in: operator enables tinting per topic)
//       enrichers  default true  (opt-out: tokens tint immediately so the
//                                  operator can see what enrichers exist
//                                  without flipping each one on)
//     Mirrors the DEFAULT_CATEGORIES (false) / DEFAULT_ENRICHERS (true)
//     seeds. See `project_pinia_scope_rules.md`.
//
// PATCH-echo from StyleDialog still updates the local React state in-place
// (see levels-panel.jsx / tagged-panel.jsx). That path is a partial chrome
// edit applied to already-hydrated state — it does NOT go through these
// build helpers.

const DEFAULT_NEUTRAL_GREY = "#A0A0A0";

function styleFieldsFromServerStyle(style) {
  // Pulls the per-name style block from the server response. Missing style
  // (i.e. no chrome entry for this name) collapses to the default neutral
  // grey so the SPA still renders cleanly.
  if (!style || typeof style !== "object") {
    return {
      color: DEFAULT_NEUTRAL_GREY,
      bg: "",
      bold: false,
      italic: false,
      underline: false,
      strike: false,
    };
  }
  return {
    color: typeof style.color === "string" && style.color ? style.color : DEFAULT_NEUTRAL_GREY,
    bg: typeof style.bg === "string" ? style.bg : "",
    bold: !!style.bold,
    italic: !!style.italic,
    underline: !!style.underline,
    strike: !!style.strike,
  };
}

// buildLevelsFromServer — takes the server's level DTOs (id, name,
// priority, style?) and produces the SPA level shape. Priority is taken
// straight from the server (which derives it from bootstrap position).
// Operator-UX-only flags (visible, focus1, focus2) start at defaults on
// every hydration — they live in React state for the session, never in
// Pinia, never on the wire.
function buildLevelsFromServer(serverLevels) {
  if (!Array.isArray(serverLevels)) return [];
  return serverLevels.map((s, i) => ({
    id: s.id,
    name: s.name,
    priority: typeof s.priority === "number" ? s.priority : i + 1,
    ...styleFieldsFromServerStyle(s.style),
    visible: true,
    focus1: false,
    focus2: false,
  }));
}

// buildTaggedFromServer — categories + enrichers share the same item
// shape. When chrome is present the server's `active` flag wins. When
// chrome is missing, the kind decides:
//   - "category" → false (opt-in tinting; operator picks topics to colour)
//   - "enricher" → true  (opt-out tinting; tokens tint by default so the
//                         operator sees every enricher the pipeline emits)
// Per Steve 2026-05-23 (project_pinia_scope_rules.md). Mirrors the
// DEFAULT_CATEGORIES / DEFAULT_ENRICHERS seed defaults in this file.
function buildTaggedFromServer(serverItems, kind) {
  if (!Array.isArray(serverItems)) return [];
  const defaultActive = kind === "enricher";
  return serverItems.map((s) => ({
    id: s.id,
    name: s.name,
    ...styleFieldsFromServerStyle(s.style),
    active: typeof s.active === "boolean" ? s.active : defaultActive,
  }));
}

const Icon = {
  play: <svg viewBox="0 0 12 12" fill="currentColor"><path d="M3 2v8l7-4z"/></svg>,
  pause: <svg viewBox="0 0 12 12" fill="currentColor"><rect x="3" y="2" width="2.5" height="8"/><rect x="6.5" y="2" width="2.5" height="8"/></svg>,
  // Bands — Material Symbols "view_stream" glyph. Three stacked
  // horizontal bars read as "rows grouped into bands" at a glance.
  band: (
    <svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
      <path d="M4 6h16a1 1 0 0 1 0 2H4a1 1 0 0 1 0-2zM4 11h16a1 1 0 0 1 0 2H4a1 1 0 0 1 0-2zM4 16h16a1 1 0 0 1 0 2H4a1 1 0 0 1 0-2z" />
    </svg>
  ),
  clear: <svg viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round"><path d="m3 3 6 6M9 3l-6 6"/></svg>,
  // Flight recorder — Material Symbols radio_button_unchecked /
  // _checked. Outer ring matches between states so the icon's bounding
  // box never shifts; the filled inner disc appears only while
  // recording, giving the universal "record" affordance.
  fr: (on) => (
    <svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
      <path d="M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16z" />
      {on && <circle cx="12" cy="12" r="5" />}
    </svg>
  ),
  sun: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round">
      <circle cx="7" cy="7" r="2.5" />
      <path d="M7 1.5v1.5M7 11v1.5M12.5 7H11M3 7H1.5M10.5 3.5l-1 1M4.5 9.5l-1 1M10.5 10.5l-1-1M4.5 4.5l-1-1" />
    </svg>
  ),
  moon: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round">
      <path d="M11.5 8.2A4.5 4.5 0 0 1 5.8 2.5a5 5 0 1 0 5.7 5.7Z" />
    </svg>
  ),
  // Info — Material's "info" glyph. Used for the stats summary popover
  // on the toolbar; everything that was an inline stat now lives behind
  // this icon's hover tooltip.
  info: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round">
      <circle cx="7" cy="7" r="5.5" />
      <path d="M7 6v3.5" />
      <circle cx="7" cy="4.3" r="0.4" fill="currentColor" />
    </svg>
  ),
  gear: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round">
      <path d="M7 1.5 7.7 3l1.6.3 1.1-.7 1 1-.7 1.1.3 1.6 1.5.7-1.5.7-.3 1.6.7 1.1-1 1-1.1-.7-1.6.3L7 12.5 6.3 11l-1.6-.3-1.1.7-1-1 .7-1.1L3 7.7 1.5 7 3 6.3l.3-1.6-.7-1.1 1-1 1.1.7L6.3 3Z" />
      <circle cx="7" cy="7" r="1.7" />
    </svg>
  ),
  copy: (
    <svg viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="1.4"
         strokeLinejoin="round">
      <rect x="3" y="3" width="7" height="7.5" rx="1" />
      <path d="M3 3V2a1 1 0 0 1 1-1h5a1 1 0 0 1 1 1v5" />
    </svg>
  ),
  // Beaker — marks the inject control as a test affordance, not a normal
  // operator action. Reads as "lab / synthetic" at a glance.
  beaker: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.3"
         strokeLinecap="round" strokeLinejoin="round">
      <path d="M5.5 1.5h3M6 1.5v4L3 10.5a1 1 0 0 0 .9 1.5h6.2a1 1 0 0 0 .9-1.5L8 5.5v-4" />
      <path d="M4.4 8.5h5.2" />
    </svg>
  ),
};

// Levels the inject control offers, highest-severity first so Error/Fatal —
// the ones that trip the flight recorder — sit at the top of the picker.
// These are the seeded Serilog level names; the control sends the lowercased
// wire form (see LiveViewerApi.injectTestEvent).
const INJECT_LEVELS = ["Error", "Fatal", "Warning", "Information", "Debug", "Verbose"];

// InjectTestControl — a small test affordance that POSTs one synthetic event
// into the running pipeline (POST /api/logs/incoming). The level is selectable
// and defaults to Error so a single click trips the flight recorder, giving
// the FR demo a deterministic "trip the crash" instead of waiting for a random
// Error to arrive. Owns its own level + busy state so the rest of the toolbar
// doesn't re-render on each pick. Marked with a beaker glyph + "test·" prefix
// so it reads clearly as a diagnostics control, not a normal operator action.
function InjectTestControl({ tenantId, pipelineId }) {
  const [level, setLevel] = React.useState("Error");
  const [busy, setBusy] = React.useState(false);
  const inject = React.useCallback(async () => {
    if (busy) return;
    setBusy(true);
    try {
      await window.LiveViewerApi.injectTestEvent({
        severity: level,
        tenantId,
        pipelineId,
      });
    } catch (err) {
      // Non-fatal: the event either landed and returns on the SSE feed, or it
      // didn't. We don't toast — the operator sees the result in the feed.
      console.warn("injectTestEvent failed", err);
    } finally {
      setBusy(false);
    }
  }, [busy, level, tenantId, pipelineId]);
  return (
    <div className="pill inject-test" title="Inject one synthetic event into the running pipeline (test affordance) — POST /api/logs/incoming">
      <span className="inject-ico" aria-hidden="true">{Icon.beaker}</span>
      <select className="inject-level"
              value={level}
              onChange={(e) => setLevel(e.target.value)}
              aria-label="Inject test event level">
        {INJECT_LEVELS.map((l) => <option key={l} value={l}>{l}</option>)}
      </select>
      <button type="button" className="inject-go"
              onClick={inject}
              disabled={busy}
              title={`Send one synthetic ${level} event through the pipeline`}>
        {busy ? "…" : "Inject"}
      </button>
    </div>
  );
}

// CaptureRunControl — snapshots the current feed buffer to a NAMED run in the
// shared capture store (localStorage). The Logfile Comparer reads those runs
// and loads two of them into the dual-pane compare. This is the capture half
// of the flight-recorder demo: capture a "perfect run" and a "bad run", then
// diff them — the b-only (+) rows are the recorder's recovered tail.
//
// Owns its own naming + busy + confirmation state. `onCapture(name)` returns
// the saved run metadata (or null when the buffer was empty), which we surface
// as a brief inline confirmation so the operator knows the snapshot landed.
function CaptureRunControl({ onCapture, lineCount }) {
  const [open, setOpen] = React.useState(false);
  const [name, setName] = React.useState("");
  const [confirm, setConfirm] = React.useState(null);
  const empty = !lineCount;
  const doCapture = React.useCallback(() => {
    const meta = onCapture(name);
    if (meta) {
      setConfirm(`Saved "${meta.name}" · ${meta.lineCount.toLocaleString()} rows`);
      setName("");
      setOpen(false);
      setTimeout(() => setConfirm(null), 2200);
    } else {
      setConfirm("Nothing to capture yet");
      setTimeout(() => setConfirm(null), 2200);
    }
  }, [onCapture, name]);
  return (
    <div className="capture-run">
      <button type="button"
              className={"pill" + (open ? " active" : "")}
              onClick={() => setOpen((v) => !v)}
              disabled={empty}
              title={empty
                ? "Nothing in the feed to capture yet"
                : "Capture the current feed buffer to a named run, then compare two runs in Log Views"}>
        {Icon.copy}
        <span>Capture run</span>
      </button>
      {open && (
        <div className="capture-pop" role="dialog" aria-label="Capture run">
          <label className="capture-lbl" htmlFor="capture-name">Name this run</label>
          <input id="capture-name"
                 className="capture-name"
                 value={name}
                 onChange={(e) => setName(e.target.value)}
                 onKeyDown={(e) => { if (e.key === "Enter") doCapture(); }}
                 placeholder="perfect run"
                 autoFocus />
          <div className="capture-acts">
            <button type="button" className="pill" onClick={() => setOpen(false)}>Cancel</button>
            <button type="button" className="pill active" onClick={doCapture}>
              Capture {lineCount ? lineCount.toLocaleString() : ""} rows
            </button>
          </div>
          <div className="capture-hint">
            Captures the visible feed buffer. Open <b>Log Views</b> to compare two runs.
          </div>
        </div>
      )}
      {confirm && <span className="capture-confirm">{confirm}</span>}
    </div>
  );
}

function Toolbar({
  paused, onTogglePause, banding, setBanding,
  lineCount, perSecond, minLevel, flightRecorder, levelsTotal, levelsVisible,
  frPresent, frEnabled, onToggleFR,
  simulating, simBusy, onToggleSimulation,
  simSpeedCount, simSpeedMode, onSimSpeedChange,
  onClear,
  onCaptureRun,
  theme, setTheme,
  onOpenSettings, onOpenBanding,
  selectionCount, onCopySelection,
  tenantId, pipelineId,
}) {
  return (
    <div className="toolbar">
      <div className="brand">
        {/* No "Live Viewer" label — the tab strip already names this
            view. Keep the pulse dot as a subtle health/activity anchor
            and the tenant.pipeline scope chip so the operator always
            knows which Pinia scope is active. */}
        <span className="dot" />
        <span className="ctx-badge" title={`Pinia scope: ${tenantId}.${pipelineId}`}
              onClick={onOpenSettings}>
          <span className="ctx-tenant">{tenantId}</span>
          <span className="ctx-dot">·</span>
          <span className="ctx-pipeline">{pipelineId}</span>
        </span>
      </div>
      <div className="sep" />

      <button className={"pill" + (simulating ? " sim" : "") + (simBusy ? " busy" : "")}
              onClick={onToggleSimulation}
              disabled={simBusy}
              title={simulating
                ? "Stop simulation — PUT /api/pipeline/{name}/diagnosticMode"
                : "Start simulation — PUT /api/pipeline/{name}/diagnosticMode"}>
        {simulating ? Icon.pause : Icon.play}
        <span>{simBusy ? "…" : simulating ? "Stop simulation" : "Simulate"}</span>
      </button>

      {simulating && (
        <div className="pill stepper sim-speed"
             title={`Simulation rate — ${simSpeedMode === "min" ? "messages per minute" : "messages per frame"}`}>
          <button onClick={() => onSimSpeedChange({ count: Math.max(1, simSpeedCount - 1) })}
                  aria-label="Slower">−</button>
          <input type="number" min="1" className="val"
                 value={simSpeedCount}
                 onChange={(e) => {
                   const n = parseInt(e.target.value, 10);
                   if (Number.isFinite(n) && n > 0) onSimSpeedChange({ count: n });
                 }}
                 onBlur={(e) => {
                   const n = parseInt(e.target.value, 10);
                   if (!Number.isFinite(n) || n < 1) onSimSpeedChange({ count: 1 });
                 }}
                 aria-label="Simulation rate count" />
          <button onClick={() => onSimSpeedChange({ count: simSpeedCount + 1 })}
                  aria-label="Faster">+</button>
          <select value={simSpeedMode}
                  onChange={(e) => onSimSpeedChange({ mode: e.target.value })}
                  title="Rate unit"
                  style={{ borderLeft: "1px solid var(--hairline)", marginLeft: 2, paddingLeft: 6 }}>
            <option value="sec">/sec</option>
            <option value="min">/min</option>
            <option value="hour">/hour</option>
            <option value="30hz">/frame @30Hz</option>
            <option value="60hz">/frame @60Hz</option>
            <option value="120hz">/frame @120Hz</option>
          </select>
        </div>
      )}

      <div className="sep" />

      <button className={"pill" + (paused ? "" : " active")}
              onClick={onTogglePause}
              title={paused ? "Resume streaming" : "Pause to inspect"}>
        {paused ? Icon.play : Icon.pause}
        <span>{paused ? "Resume" : "Streaming"}</span>
      </button>

      {paused && selectionCount > 0 && (
        <button className="pill icon-only copy-pill"
                onClick={onCopySelection}
                title={`Copy ${selectionCount} selected line${selectionCount > 1 ? "s" : ""} (⌘C)`}
                aria-label="Copy selection">
          {Icon.copy}
          <span className="copy-count">{selectionCount}</span>
        </button>
      )}

      <div className="sep" />

      {/* Banding — single button that shows the current setting and opens
          the dialog for edits. Same shape as the old select, smaller
          surface. */}
      <button className="pill" onClick={onOpenBanding}
              title="Configure how rows are grouped — by count or by wall-clock interval">
        {Icon.band}
        <span>Bands · {banding.label}</span>
      </button>

      {/* FR pill shows only when an FR chain logger is present in the
          pipeline. Absent by default → no pill. Armed state rides on
          frEnabled. */}
      {frPresent && (
        <button className={"pill" + (frEnabled ? " active" : "")}
                onClick={onToggleFR}
                title={frEnabled
                  ? "Flight recorder armed — click to disarm. Threshold picker shown in the Levels panel; level pick is preserved on disarm."
                  : "Flight recorder disarmed — click to arm. Threshold picker appears in the Levels panel once armed."}>
          {Icon.fr(frEnabled)}
          <span>Flight recorder</span>
        </button>
      )}

      <button className="pill" onClick={onClear} title="Clear visible log">
        {Icon.clear}
        <span>Clear</span>
      </button>

      <div className="sep" />

      {/* Inject test event — unobtrusive diagnostics affordance. Sends one
          synthetic event through the real pipeline so the FR demo has a
          one-click "trip the crash". Defaults to Error. */}
      <InjectTestControl tenantId={tenantId} pipelineId={pipelineId} />

      {/* Capture run — snapshots the feed buffer to a named run for the
          Log Views compare. The capture half of the flight-recorder demo. */}
      <CaptureRunControl onCapture={onCaptureRun} lineCount={lineCount} />

      <div className="grow" />

      {/* Stats summary — single info icon, hover for a tidy popover with
          all four stats. Replaces the four inline `stat` chips so the
          toolbar reads quieter at rest. */}
      <div className="stats-summary"
           aria-label="Feed stats">
        <button type="button" className="pill icon-only stats-trigger" aria-label="Show feed stats">
          {Icon.info}
        </button>
        <div className="stats-popover" role="tooltip">
          <div className="stats-row"><span>Lines</span><b>{lineCount.toLocaleString()}</b></div>
          <div className="stats-row"><span>Throughput</span><b>{perSecond}/s</b></div>
          <div className="stats-row"><span>Show ≤</span><b>{minLevel}</b></div>
          {frEnabled && (
            <div className="stats-row"><span>Record ≤</span><b>{flightRecorder}</b></div>
          )}
          <div className="stats-row"><span>Levels visible</span><b>{levelsVisible}/{levelsTotal}</b></div>
        </div>
      </div>

      {/* Theme toggle — icon-only, no text label. Same height as other
          icon-only pills so the row stays balanced. */}
      <button className="pill icon-only"
              onClick={() => setTheme(theme === "dark" ? "light" : "dark")}
              aria-label={theme === "dark" ? "Switch to light mode" : "Switch to dark mode"}
              title={theme === "dark" ? "Switch to light mode" : "Switch to dark mode"}>
        {theme === "dark" ? Icon.sun : Icon.moon}
      </button>

      <button className="pill icon-only"
              onClick={onOpenSettings}
              aria-label="Settings"
              title="Settings — fonts, columns, sync, list editor">
        {Icon.gear}
      </button>
    </div>
  );
}

function App() {
  const [t, setTweak] = useTweaks(TWEAK_DEFAULTS);

  // ── Levels ──────────────────────────────────────────────────────────
  // Pipeline truth — levels, categories, enrichers, minLevel, flightRecorder —
  // is NEVER cached in Pinia. The server JSON is the only source of truth on
  // every boot (see project_pinia_scope_rules.md). The hydration effect below
  // REPLACES this state with whatever the server returns; defaults here are
  // only what the SPA renders during the (very brief) window before the
  // hydration GET resolves.
  const [levels, setLevels] = React.useState([]);
  // 2026-05-23 (Tom): mode persisted per-scope. Operator's view/edit choice
  // sticks across reloads — opening the Live Viewer back in the same mode
  // they left it in matches the "all UI state per tenant.pipeline" rule.
  const [mode, setMode] = useStoreScalar("mode", () => "view");
  // minLevel / flightRecorder are PIPELINE TRUTH (bootstrap pointers, not
  // operator preferences) so they live in plain React state and are
  // REPLACED by the server on hydration. The high initial value just means
  // "no floor yet" until hydration lands.
  const [minLevel, setMinLevelLocal] = React.useState(7);
  const [flightRecorder, setFlightRecorderLocal] = React.useState(7);
  const [frEnabled, setFrEnabled] = React.useState(false);
  // FR is now a removable chain logger: absent by default, PRESENT only when
  // added, ARMED only when enabled. `frPresent` gates whether the pill shows
  // at all; `frEnabled` controls the armed state. Server is authoritative on
  // both (hydration replaces them). Default false → pill hidden until an FR
  // logger is actually in the pipeline.
  const [frPresent, setFrPresent] = React.useState(false);
  const [search, setSearch] = React.useState("");
  React.useEffect(() => {
    if (flightRecorder < minLevel) setFlightRecorderLocal(minLevel);
  }, [minLevel, flightRecorder]);

  // 2026-05-23 (Tom): wrap min-level + FR setters to also PATCH the server.
  // Local state moves immediately (optimistic). Failure is swallowed —
  // hydration reconciles. We pass the wrapped setters to LevelsPanel under
  // the same `setMinLevel` / `setFlightRecorder` names so the downstream
  // contract doesn't change.
  const setMinLevel = React.useCallback((priorityOrNull) => {
    setMinLevelLocal(priorityOrNull);
    const tenantId = window.LiveViewerStore.tenantId;
    const pipelineId = window.LiveViewerStore.pipelineId;
    // The JSX panel uses "null" to mean "clear floor"; the server
    // SetMinLevelRequest accepts null on the priority field.
    const wirePriority = typeof priorityOrNull === "number" ? priorityOrNull : null;
    window.LiveViewerApi.setMinLevel(tenantId, pipelineId, wirePriority)
      .then(() => {
        // After a set-min the server may re-clamp the FR floor DOWN to
        // ==min (the FR floor can sit AT or below min, never above). The
        // PATCH response is the pipeline resource, not the live-viewer
        // state, so re-hydrate to pull the server-resolved
        // flightRecorderPriority + minLevelPriority and let the FR marker
        // visibly follow the clamp. Defensive: tolerate a missing/odd
        // payload and only adopt numeric fields.
        return window.LiveViewerApi.hydrateLiveViewer(tenantId, pipelineId);
      })
      .then((state) => {
        if (!state) return;
        if (typeof state.minLevelPriority === "number") setMinLevelLocal(state.minLevelPriority);
        if (typeof state.flightRecorderPriority === "number") setFlightRecorderLocal(state.flightRecorderPriority);
      })
      .catch((err) => { console.warn("LiveViewerApi set-min re-hydrate failed (app)", err); });
  }, []);
  const setFlightRecorder = React.useCallback((priority) => {
    setFlightRecorderLocal(priority);
    const tenantId = window.LiveViewerStore.tenantId;
    const pipelineId = window.LiveViewerStore.pipelineId;
    // FR PATCH carries both priority AND enabled. The toolbar button owns
    // the on/off flag; here we just re-send the current value so server
    // sees a single coherent priority/enabled pair on every change.
    window.LiveViewerApi.setFlightRecorder(tenantId, pipelineId, priority, frEnabled)
      .catch((err) => { console.warn("LiveViewerApi PATCH failed (app)", err); });
  }, [frEnabled]);

  // ── Categories / Enrichers ──────────────────────────────────────────
  // Pipeline truth — REPLACED by the server on hydration. Pinia caches
  // none of this. DEFAULT_CATEGORIES / DEFAULT_ENRICHERS still exist in
  // this file as a documentation reference for the seeded shape, but they
  // are no longer used as the initial state — the server's seed is the
  // single source of truth.
  const [categories, setCategories] = React.useState([]);
  const [enrichers, setEnrichers] = React.useState([]);

  // Tenant.pipeline display + edit. Re-fired by store-bridge on any change.
  const [ctx, setCtx] = React.useState(() => ({
    tenantId: window.LiveViewerStore.tenantId,
    pipelineId: window.LiveViewerStore.pipelineId,
  }));
  React.useEffect(() => {
    const onCtx = (e) => setCtx({
      tenantId: window.LiveViewerStore.tenantId,
      pipelineId: window.LiveViewerStore.pipelineId,
    });
    window.addEventListener("lv:context-changed", onCtx);
    return () => window.removeEventListener("lv:context-changed", onCtx);
  }, []);

  // ── Logs ────────────────────────────────────────────────────────────
  // Real server-driven feed:
  //   1. On mount we GET /api/logs/recent?count=200 for a warm-start prefill
  //      so the operator opens the page on something other than an empty
  //      table.
  //   2. We then open an SSE connection (/api/logs/stream) and append every
  //      envelope as it arrives. Pause stops the append; events keep
  //      arriving on the wire but are queued by the browser. Clear empties
  //      the buffer but does not touch the connection.
  // The old setInterval-driven synthesizer is gone — see log-generator.jsx
  // for the retirement note. `paused` still gates the append so the UI
  // pause/resume contract is preserved.
  const [logs, setLogs] = React.useState([]);
  const [paused, setPaused] = React.useState(false);
  const pausedRef = React.useRef(paused);
  React.useEffect(() => { pausedRef.current = paused; }, [paused]);
  // Simulation speed — matches herald.js's diagnosticMode contract.
  // All multipliers are normalised to "messages per minute" because
  // that's the unit herald.js's API speaks:
  //   /sec   → count × 60 per minute
  //   /min   → count × 1
  //   /hour  → count / 60 per minute  (kept as 1/60 — server rounds)
  //   /Nhz   → count × frame-count-per-minute   (one msg per N-Hz frame)
  // Effective events/sec is then (perMin / 60) inside the generator.
  const SIM_MULTIPLIER = {
    sec: 60, min: 1, hour: 1 / 60,
    "30hz": 1800, "60hz": 3600, "120hz": 7200,
  };
  // Default ~10/sec so the prototype obviously streams when the
  // operator opens it with no real backend connected.
  const [simSpeedCount, setSimSpeedCount] = useStoreScalar("simSpeedCount", () => 600);
  const [simSpeedMode,  setSimSpeedMode]  = useStoreScalar("simSpeedMode",  () => "min");
  const effectiveMsgsPerSec = (simSpeedCount * (SIM_MULTIPLIER[simSpeedMode] || 1)) / 60;
  const onSimSpeedChange = React.useCallback((patch) => {
    if (patch.count != null) setSimSpeedCount(Math.max(1, patch.count));
    if (patch.mode != null)  setSimSpeedMode(patch.mode);
  }, [setSimSpeedCount, setSimSpeedMode]);

  // Simulation mode — persisted through the store so flipping tabs /
  // reloading keeps your choice. The toggle fires a mock REST call to
  // `PUT /api/pipeline/{name}/diagnosticMode` (the real endpoint the
  // Vue dashboard's herald.js uses via `setPipelineDiagnosticMode`) so
  // the wiring matches the host's contract. Optimistic — state flips
  // immediately; toast confirms the round-trip.
  // Defaults OFF. The server's synthetic source runs on its own and the
  // SSE stream is always subscribed, so the live feed shows real pipeline
  // data on first load without the operator opting into "simulation". The
  // toggle is there to drive the diagnosticMode contract when they want it.
  const [simulating, setSimulating] = useStoreScalar("simulating", () => false);
  const [simBusy, setSimBusy] = React.useState(false);
  const [simToast, setSimToast] = React.useState(null);
  const onToggleSimulation = React.useCallback(async () => {
    const next = !simulating;
    const pipelineName = LiveViewerStore.pipelineId;
    setSimBusy(true);
    setSimToast({ msg: `PUT /api/pipeline/${pipelineName}/diagnosticMode → enabled: ${next}…`, tone: "info" });
    try {
      // Real REST call: PUT /api/pipeline/{name}/diagnosticMode
      // Body matches the FakeServer's DiagnosticModeRequest record
      // (Enabled / Speed? / Jitter? / CustomLevelWeight?). The FakeServer's
      // current stub accepts + 200s + logs; the speed/jitter knobs are
      // sent so once the synthetic feed wires modulation, no client change
      // is needed.
      await LiveViewerApi.setDiagnosticMode(pipelineName, {
        enabled: next,
        speed: effectiveMsgsPerSec,
        jitter: null,
        customLevelWeight: null,
      });
      setSimulating(next);
      setSimToast({ msg: `simulation ${next ? "started" : "stopped"} for ${pipelineName}`, tone: "ok" });
    } catch (err) {
      // Surface the failure so the operator knows the toggle did NOT land
      // server-side. The optimistic flip is undone (state stays where it was).
      setSimToast({
        msg: `simulation toggle failed: ${err && err.message ? err.message : err}`,
        tone: "err",
      });
    } finally {
      setSimBusy(false);
      setTimeout(() => setSimToast(null), 2400);
    }
  }, [simulating, setSimulating, effectiveMsgsPerSec]);
  // 2026-05-23 (Tom): banding persisted per-scope. Stored as a
  // {kind, value} signature instead of the option object reference so
  // BANDING_OPTIONS can grow / relabel without invalidating stored picks.
  // We reconstitute the live option (with its current label) on read.
  const [bandingSig, setBandingSig] = useStoreScalar(
    "banding",
    () => ({ kind: BANDING_OPTIONS[2].kind, value: BANDING_OPTIONS[2].value })
  );
  const banding = React.useMemo(() => {
    const found = BANDING_OPTIONS.find(
      (o) => o.kind === bandingSig.kind && o.value === bandingSig.value
    );
    return found || BANDING_OPTIONS[2];
  }, [bandingSig]);
  const setBanding = React.useCallback((opt) => {
    setBandingSig({ kind: opt.kind, value: opt.value });
  }, [setBandingSig]);
  const [perSecond, setPerSecond] = React.useState(0);

  // ── Real feed wiring: warm-start fetch + live SSE ─────────────────
  // Cognitive complexity note: this effect owns the entire log lifecycle —
  // warm-start GET, SSE open, push-on-message, close on unmount. We keep
  // it in one block so the order is obvious: fetch first (best-effort,
  // failure is silent because the SSE will fill in within seconds), then
  // open the live stream. A `cancelled` flag guards the async fetch
  // against a fast unmount/remount race.
  const tickRef = React.useRef(0);
  React.useEffect(() => {
    let cancelled = false;
    let source = null;

    async function bootstrap() {
      try {
        const envelopes = await LiveViewerApi.getRecentLogs(200);
        if (cancelled || !Array.isArray(envelopes)) return;
        const seeded = [];
        for (const env of envelopes) {
          const evt = normalizeEnvelopeToFeedEvent(env);
          if (evt) seeded.push(evt);
        }
        // Replace the (empty) initial buffer in one go. Pause is irrelevant
        // for the warm-start: the operator can see the prefill the moment
        // they open the page even if they opened paused.
        if (seeded.length > 0) setLogs(seeded);
      } catch (e) {
        // Warm-start failure is non-fatal — the SSE stream will populate
        // the feed within a second under demo cadence. We don't surface a
        // toast because the operator hasn't asked for anything yet.
      }
    }

    function openStream() {
      // ?kind=log filters config-change frames out server-side. The
      // normalizeEnvelopeToFeedEvent kind guard is the primary defense (it
      // drops any non-log frame that still arrives, e.g. an older server),
      // so config-change never becomes a blank "Information" row either way.
      // We deliberately do NOT re-route config-change to a panel re-hydrate
      // here: that's its real purpose (another tab changed config), but the
      // panels already re-hydrate on context change and lifting hydrate()
      // out of its effect is more surface than this fix warrants. Noted as a
      // later enhancement — see report.
      source = LiveViewerApi.openLogStream("log");
      source.onmessage = (e) => {
        // Pause stops appends but does NOT close the stream — the browser
        // queues events at the wire layer and the next un-pause picks
        // them up from wherever the connection is.
        if (pausedRef.current) return;
        let parsed;
        try { parsed = JSON.parse(e.data); } catch (err) { return; }
        const evt = normalizeEnvelopeToFeedEvent(parsed);
        if (!evt) return;
        setLogs((prev) => {
          const next = prev.slice();
          next.push(evt);
          if (next.length > 8000) next.splice(0, next.length - 8000);
          return next;
        });
        tickRef.current += 1;
      };
      source.onerror = () => {
        // EventSource auto-reconnects. Per Herald's useFeedStream C26 pin,
        // we do NOT call source.close() here — that would permanently kill
        // the stream and the operator would see no events until reload.
      };
    }

    bootstrap();
    openStream();

    return () => {
      cancelled = true;
      if (source) {
        try { source.close(); } catch (err) { /* defensive */ }
      }
    };
  }, []);

  React.useEffect(() => {
    const id = setInterval(() => {
      setPerSecond(tickRef.current);
      tickRef.current = 0;
    }, 1000);
    return () => clearInterval(id);
  }, []);

  // ── Stale Pinia eviction ──────────────────────────────────────────
  // Past operator browsers cached levels / categories / enrichers under
  // the `lv:{tenant}.{pipeline}.{kind}` keys via the old useStoreState
  // wiring. Pipeline truth is now server-only (see
  // project_pinia_scope_rules.md) so those keys are dead data. Sweep
  // them on every (tenant, pipeline) so a future debugger doesn't see
  // stale entries in DevTools and assume they're still consulted.
  // Removing this block reintroduces the confusion — leave it in.
  React.useEffect(() => {
    ["levels", "categories", "enrichers"].forEach((k) => {
      try { localStorage.removeItem(`lv:${ctx.tenantId}.${ctx.pipelineId}.${k}`); }
      catch (e) { /* private-mode / quota — silently ignore */ }
    });
  }, [ctx.tenantId, ctx.pipelineId]);

  // ── Live Viewer hydration ─────────────────────────────────────────
  // On mount (and on any tenant/pipeline change), GET the server's
  // LiveViewerState snapshot and REPLACE local state with what the server
  // returned. No merge with prior state — server is the single source of
  // truth for pipeline identity, order, and decoration. Operator-UX-only
  // flags (visible, focus1, focus2, search) reset to defaults at boot
  // and live in React state for the session.
  //
  // Note: this hydrates against the current combined `/live-viewer`
  // endpoint. When the server splits into bootstrap (NAMES + order +
  // minimumLevel pointer, QuickLogBuilder-producible) and chrome (per-
  // NAME style + active overlay), the build helpers swap to take both
  // halves; the rest of this effect stays the same.
  React.useEffect(() => {
    let cancelled = false;
    async function hydrate() {
      try {
        const state = await LiveViewerApi.hydrateLiveViewer(ctx.tenantId, ctx.pipelineId);
        if (cancelled || !state) return;
        // REPLACE — never merge. Server is authoritative.
        setLevels(buildLevelsFromServer(state.levels));
        setCategories(buildTaggedFromServer(state.categories, "category"));
        setEnrichers(buildTaggedFromServer(state.enrichers, "enricher"));
        // Use the LOCAL setters here — we don't want hydration to round-trip
        // back to the server (it just told us this value). The wrapped
        // setters above are only for operator-driven changes.
        if (typeof state.minLevelPriority === "number") setMinLevelLocal(state.minLevelPriority);
        if (typeof state.flightRecorderPriority === "number") setFlightRecorderLocal(state.flightRecorderPriority);
        // Flight-recorder visibility rule (Steve 2026-05-23): the FR pill
        // shows iff an FR chain logger is PRESENT, and reads armed iff that
        // logger is ENABLED. The server now reports these as two distinct
        // bools, so "absent" and "present-but-disabled" are no longer
        // collapsed into one signal (the earlier flagged follow-up — now
        // unblocked). `frPresent` gates the pill render; `frEnabled` the
        // armed state. Defaults are false → pill hidden by default.
        if (typeof state.flightRecorderPresent === "boolean") setFrPresent(state.flightRecorderPresent);
        if (typeof state.flightRecorderEnabled === "boolean") setFrEnabled(state.flightRecorderEnabled);
      } catch (e) {
        // Hydration failure is non-fatal — the SPA renders an empty
        // pipeline until the next context change or page reload retries.
        // Past behaviour seeded a Pinia-cached default here; that path is
        // gone because cached pipeline truth is exactly what the rule
        // forbids.
      }
    }
    hydrate();
    return () => { cancelled = true; };
  }, [ctx.tenantId, ctx.pipelineId]);

  // ── Panel stack state ──────────────────────────────────────────────
  // Stored as id-array + flex map so reordering and resizing are
  // independent. Default flex values give Levels and Enrichers the most
  // room since they have the most items. BOTH are Pinia-backed via
  // useStoreScalar — drag-reorder and gutter-resize round-trip to the
  // host so the operator's layout survives page reload and tenant
  // switch. (Backed key is scoped per tenant.pipeline by store-bridge.)
  const [panelOrder, setPanelOrder] = useStoreScalar(
    "lanesOrder", () => ["levels", "categories", "enrichers"]);
  const [panelFlex, setPanelFlex] = useStoreScalar(
    "lanesFlex", () => ({ levels: 2.4, categories: 1, enrichers: 3 }));
  // Per-lane collapse — a Set of panel ids that are collapsed to their
  // header. Pinia-backed (Set serialises through useStoreScalar's __set
  // wrapper). Collapsed lanes don't drag and their gutters disable, so
  // the operator can park a lane out of the way without losing it from
  // the stack.
  const [collapsedLanes, setCollapsedLanes] = useStoreScalar(
    "lanesCollapsed", () => new Set());
  const onToggleLaneCollapsed = React.useCallback((id) => {
    setCollapsedLanes((s) => {
      const next = new Set(s);
      if (next.has(id)) next.delete(id); else next.add(id);
      return next;
    });
  }, [setCollapsedLanes]);

  // ── Side-column collapse ──────────────────────────────────────────
  // Collapses to a thin rail on whichever edge the side is on (the
  // sidebarSide tweak controls left vs right). The chevron always points
  // in the direction the panel will move when toggled.
  // 2026-05-23 (Tom): side-panel collapse persisted per-scope. Operator
  // parking the side rail collapsed is a layout preference, not session
  // state — it survives hard refresh and rescopes with tenant.pipeline.
  const [sideCollapsed, setSideCollapsed] = useStoreScalar("sideCollapsed", () => false);

  // ── Settings dialog ───────────────────────────────────────────────
  const [settingsOpen, setSettingsOpen] = React.useState(false);
  // ── Banding dialog ────────────────────────────────────────────────
  // Replaces the old toolbar dropdown — operator clicks the bands pill
  // and picks count + unit from a vertical radio. State lives in App so
  // the dialog is mountable from any toolbar instance.
  const [bandingOpen, setBandingOpen] = React.useState(false);

  // ── Selection state mirrored from LogFeed ─────────────────────────
  // LogFeed owns the actual range; it pushes count + copy callback up so
  // the toolbar can render its clipboard icon at the right moment. We
  // stash the copy fn in a ref so we don't re-render on every range tweak.
  const [selectionCount, setSelectionCount] = React.useState(0);
  const copyFnRef = React.useRef(() => {});
  const handleSelectionChange = React.useCallback((count, copyFn) => {
    setSelectionCount(count);
    copyFnRef.current = copyFn || (() => {});
  }, []);

  // ── Layout / theming ───────────────────────────────────────────────
  const sideOnRight = t.sidebarSide === "right";

  // Density drives a coherent set of dimensions across the whole UI so the
  // chrome breathes together. Tuned so "compact" packs more lines on screen
  // without losing legibility, and "loose" gives generous breathing room.
  const densityPresets = {
    compact: { rowH: 18, hdrH: 24, colPad: 6,  lvlH: 28, taggedH: 22, psHdH: 24, toolH: 36, chipH: 16 },
    regular: { rowH: 22, hdrH: 30, colPad: 10, lvlH: 34, taggedH: 28, psHdH: 30, toolH: 44, chipH: 18 },
    loose:   { rowH: 28, hdrH: 36, colPad: 14, lvlH: 40, taggedH: 34, psHdH: 36, toolH: 52, chipH: 20 },
  };
  const d = densityPresets[t.density] || densityPresets.regular;

  // Tone presets are indexed first by theme (dark/light), then by tone
  // family. Each provides the seven bg / hairline / band tokens plus the
  // four foreground tokens — derived together so contrast stays consistent.
  const tonePresets = {
    dark: {
      cool:    { bg0: "oklch(0.17 0.008 250)", bg1: "oklch(0.205 0.008 250)", bg2: "oklch(0.235 0.008 250)", bg3: "oklch(0.27 0.008 250)", band: "oklch(0.215 0.008 250)", hl: "oklch(0.32 0.008 250)", hls: "oklch(0.27 0.008 250)",
                 fg0: "oklch(0.94 0.005 250)", fg1: "oklch(0.82 0.005 250)", fg2: "oklch(0.62 0.008 250)", fg3: "oklch(0.48 0.008 250)" },
      warm:    { bg0: "oklch(0.18 0.012 60)",  bg1: "oklch(0.21 0.012 60)",  bg2: "oklch(0.24 0.012 60)",  bg3: "oklch(0.28 0.012 60)",  band: "oklch(0.22 0.012 60)",  hl: "oklch(0.33 0.012 60)",  hls: "oklch(0.27 0.012 60)",
                 fg0: "oklch(0.95 0.008 60)",  fg1: "oklch(0.83 0.01 60)",   fg2: "oklch(0.63 0.012 60)",  fg3: "oklch(0.48 0.012 60)" },
      neutral: { bg0: "oklch(0.17 0 0)",       bg1: "oklch(0.205 0 0)",      bg2: "oklch(0.235 0 0)",      bg3: "oklch(0.27 0 0)",       band: "oklch(0.215 0 0)",      hl: "oklch(0.32 0 0)",       hls: "oklch(0.27 0 0)",
                 fg0: "oklch(0.94 0 0)",       fg1: "oklch(0.82 0 0)",       fg2: "oklch(0.62 0 0)",       fg3: "oklch(0.48 0 0)" },
    },
    light: {
      cool:    { bg0: "oklch(0.985 0.005 250)", bg1: "oklch(0.96 0.006 250)",  bg2: "oklch(0.93 0.006 250)",  bg3: "oklch(0.89 0.008 250)",  band: "oklch(0.955 0.006 250)", hl: "oklch(0.82 0.008 250)", hls: "oklch(0.9 0.006 250)",
                 fg0: "oklch(0.18 0.012 250)",  fg1: "oklch(0.30 0.01 250)",   fg2: "oklch(0.48 0.01 250)",   fg3: "oklch(0.62 0.008 250)" },
      warm:    { bg0: "oklch(0.985 0.008 60)",  bg1: "oklch(0.965 0.01 60)",   bg2: "oklch(0.93 0.012 60)",   bg3: "oklch(0.89 0.014 60)",   band: "oklch(0.96 0.01 60)",    hl: "oklch(0.82 0.014 60)",  hls: "oklch(0.9 0.012 60)",
                 fg0: "oklch(0.20 0.015 60)",   fg1: "oklch(0.32 0.012 60)",   fg2: "oklch(0.50 0.012 60)",   fg3: "oklch(0.65 0.01 60)" },
      neutral: { bg0: "oklch(0.985 0 0)",       bg1: "oklch(0.96 0 0)",        bg2: "oklch(0.93 0 0)",        bg3: "oklch(0.89 0 0)",        band: "oklch(0.955 0 0)",       hl: "oklch(0.82 0 0)",       hls: "oklch(0.9 0 0)",
                 fg0: "oklch(0.18 0 0)",        fg1: "oklch(0.30 0 0)",        fg2: "oklch(0.48 0 0)",        fg3: "oklch(0.62 0 0)" },
    },
  };
  const isLight = t.theme === "light";
  const tone = tonePresets[isLight ? "light" : "dark"][t.tone] || tonePresets.dark.cool;

  const appStyle = {
    "--row-h": d.rowH + "px",
    "--hdr-h": d.hdrH + "px",
    "--col-pad": d.colPad + "px",
    "--lvl-h": d.lvlH + "px",
    "--tagged-h": d.taggedH + "px",
    "--ps-hd-h": d.psHdH + "px",
    "--tool-h": d.toolH + "px",
    "--chip-h": d.chipH + "px",
    "--row-fs": (t.rowFontSize || 12) + "px",
    "--bg-0": tone.bg0, "--bg-1": tone.bg1, "--bg-2": tone.bg2, "--bg-3": tone.bg3,
    "--band": tone.band, "--hairline": tone.hl, "--hairline-soft": tone.hls,
    "--fg-0": tone.fg0, "--fg-1": tone.fg1, "--fg-2": tone.fg2, "--fg-3": tone.fg3,
    // Accent shifts darker for light theme so it actually reads on white.
    "--acc":   isLight ? `oklch(0.55 0.16 ${t.accentHue})` : `oklch(0.78 0.12 ${t.accentHue})`,
    "--acc-2": isLight ? `oklch(0.42 0.18 ${t.accentHue})` : `oklch(0.62 0.14 ${t.accentHue})`,
    "--sel":   isLight ? `oklch(0.55 0.16 ${t.accentHue} / 0.22)` : `oklch(0.55 0.15 ${t.accentHue} / 0.32)`,
    "--sel-edge": `oklch(0.55 0.16 ${t.accentHue} / 0.7)`,
    "--mono": `"${t.rowFont}", ui-monospace, SFMono-Regular, Menlo, Consolas, monospace`,
    "--side-w": sideCollapsed ? "28px" : "280px",
    gridTemplateColumns: sideOnRight ? "1fr var(--side-w)" : "var(--side-w) 1fr",
    transition: "grid-template-columns 0.18s cubic-bezier(.3,.7,.4,1)",
    colorScheme: isLight ? "light" : "dark",
  };

  const levelsVisibleCount = levels.filter((l) => l.visible && l.priority <= minLevel).length;

  // Enricher field-name candidates for the add-picker — the field-names
  // actually flowing in the current buffer (inline template fields + tail
  // enricher fields), each with a fresh sample value. Memoized over the
  // buffer so the picker reflects what's been seen without re-deriving on
  // unrelated re-renders. Drives the Enrichers add affordance in Settings
  // so highlighting a field is a click, not a spelling test.
  const enricherFieldCandidates = React.useMemo(
    () => window.collectEnricherFieldCandidates(logs),
    [logs]
  );

  // Capture the current feed buffer to a named run in the shared capture
  // store. The Logfile Comparer reads those runs and loads two into the
  // dual pane. Returns the saved run metadata (or null when empty) so the
  // toolbar control can confirm. We read `logs` directly — App owns it, so
  // the snapshot is always the latest buffer at click time.
  const onCaptureRun = React.useCallback((name) => {
    return window.HeraldCaptureStore.captureRun(name, logs);
  }, [logs]);

  const feedPane = (
    <div className="feed-pane">
      <Toolbar
        paused={paused}
        onTogglePause={() => setPaused((p) => !p)}
        simulating={simulating}
        simBusy={simBusy}
        onToggleSimulation={onToggleSimulation}
        simSpeedCount={simSpeedCount}
        simSpeedMode={simSpeedMode}
        onSimSpeedChange={onSimSpeedChange}
        banding={banding} setBanding={setBanding}
        lineCount={logs.length}
        perSecond={perSecond}
        minLevel={minLevel}
        flightRecorder={flightRecorder}
        levelsTotal={levels.length}
        levelsVisible={levelsVisibleCount}
        frPresent={frPresent}
        frEnabled={frEnabled}
        onToggleFR={() => setFrEnabled((v) => {
          const next = !v;
          // The FR PATCH upserts the flightRecorder logger entry on the
          // server side — turning ON arms recording AND ensures the entry
          // exists with the current threshold; turning OFF disarms but
          // preserves the threshold pick (Jared's design: the operator
          // doesn't lose their level choice when they toggle off and
          // back on). The visibility gate for the FR threshold button in
          // the Levels panel rides on `frEnabled` directly, so the
          // optimistic local flip below also makes the button appear or
          // disappear immediately; the next hydration confirms.
          const tenantId = window.LiveViewerStore.tenantId;
          const pipelineId = window.LiveViewerStore.pipelineId;
          window.LiveViewerApi.setFlightRecorder(tenantId, pipelineId, flightRecorder, next)
            .catch((err) => { console.warn("LiveViewerApi PATCH failed (app)", err); });
          return next;
        })}
        onClear={() => setLogs([])}
        onCaptureRun={onCaptureRun}
        theme={t.theme} setTheme={(v) => setTweak("theme", v)}
        onOpenSettings={() => setSettingsOpen(true)}
        onOpenBanding={() => setBandingOpen(true)}
        selectionCount={selectionCount}
        onCopySelection={() => copyFnRef.current?.()}
        tenantId={ctx.tenantId}
        pipelineId={ctx.pipelineId}
      />
      <LogFeed
        logs={logs}
        levels={levels}
        categories={categories}
        enrichers={enrichers}
        paused={paused}
        onTogglePause={() => setPaused((p) => !p)}
        banding={banding}
        minLevel={minLevel}
        flightRecorder={flightRecorder}
        frEnabled={frEnabled}
        onSelectionChange={handleSelectionChange}
      />
    </div>
  );

  // ── Panel definitions ──────────────────────────────────────────────
  // Each panel provides its title and body content. The PanelStack handles
  // headers, resize gutters, and drag-reorder.
  const panelDefs = {
    levels: {
      title: "Levels",
      content: (
        <LevelsPanel
          levels={levels} setLevels={setLevels}
          mode={mode} setMode={setMode}
          minLevel={minLevel} setMinLevel={setMinLevel}
          flightRecorder={flightRecorder} setFlightRecorder={setFlightRecorder}
          frEnabled={frEnabled}
          search={search} setSearch={setSearch}
        />
      ),
    },
    categories: {
      title: "Categories",
      content: <TaggedPanel items={categories} setItems={setCategories} kind="category" />,
    },
    enrichers: {
      title: "Enrichers",
      content: <TaggedPanel items={enrichers} setItems={setEnrichers} kind="enricher" />,
    },
  };

  // Chevron points the way the panel will move when toggled.
  const chevronPointsRight = sideOnRight ? !sideCollapsed : sideCollapsed;

  // Side-toggle handles both:
  //   click (no drag past threshold) → collapse/expand
  //   horizontal drag past threshold → re-dock to the side the cursor is on
  // We pick the dock side based on the cursor's final X relative to the
  // viewport's centerline. While dragging, a body-level class lights up
  // a target zone on the side that would be chosen if the user released now.
  const onSideToggleMouseDown = (e) => {
    e.preventDefault();
    const startX = e.clientX;
    let dragging = false;
    const DRAG_THRESHOLD = 5;

    const setDockHint = (clientX) => {
      const root = document.documentElement;
      const half = window.innerWidth / 2;
      root.classList.toggle("dock-target-left", clientX < half);
      root.classList.toggle("dock-target-right", clientX >= half);
    };

    const move = (ev) => {
      const dx = Math.abs(ev.clientX - startX);
      if (!dragging && dx > DRAG_THRESHOLD) {
        dragging = true;
        document.documentElement.classList.add("dragging-side");
      }
      if (dragging) setDockHint(ev.clientX);
    };
    const up = (ev) => {
      window.removeEventListener("mousemove", move);
      window.removeEventListener("mouseup", up);
      const root = document.documentElement;
      root.classList.remove("dragging-side", "dock-target-left", "dock-target-right");
      if (dragging) {
        const half = window.innerWidth / 2;
        const newSide = ev.clientX < half ? "left" : "right";
        if (newSide !== t.sidebarSide) setTweak("sidebarSide", newSide);
      } else {
        setSideCollapsed((c) => !c);
      }
    };
    window.addEventListener("mousemove", move);
    window.addEventListener("mouseup", up);
  };

  const sidePane = (
    <aside className={"side-pane"
                       + (sideOnRight ? " side-right" : " side-left")
                       + (sideCollapsed ? " collapsed" : "")}>
      <button className="side-toggle"
              onMouseDown={onSideToggleMouseDown}
              aria-label={sideCollapsed ? "Expand side panels" : "Collapse side panels"}
              title={sideCollapsed
                ? "Click to expand · drag to move sides"
                : "Click to collapse · drag to move sides"}>
        <svg width="10" height="14" viewBox="0 0 10 14" fill="none"
             stroke="currentColor" strokeWidth="1.6"
             strokeLinecap="round" strokeLinejoin="round">
          {chevronPointsRight
            ? <path d="m3 3 4 4-4 4" />
            : <path d="m7 3-4 4 4 4" />}
        </svg>
      </button>
      {!sideCollapsed && (
        <PanelStack
          order={panelOrder} setOrder={setPanelOrder}
          flex={panelFlex} setFlex={setPanelFlex}
          panels={panelDefs}
          collapsedSet={collapsedLanes}
          onToggleCollapsed={onToggleLaneCollapsed}
        />
      )}
    </aside>
  );

  return (
    <div className="app" style={appStyle}>
      {sideOnRight ? <>{feedPane}{sidePane}</> : <>{sidePane}{feedPane}</>}

      <TweaksPanel title="Tweaks">
        <TweakSection label="Layout" />
        <TweakRadio label="Density" value={t.density}
                    options={["compact","regular","loose"]}
                    onChange={(v) => setTweak("density", v)} />
        <TweakRadio label="Side panel" value={t.sidebarSide}
                    options={["left","right"]}
                    onChange={(v) => setTweak("sidebarSide", v)} />

        <TweakSection label="Theme" />
        <TweakRadio label="Tone" value={t.tone}
                    options={["cool","warm","neutral"]}
                    onChange={(v) => setTweak("tone", v)} />
        <TweakSlider label="Accent hue" value={t.accentHue} min={0} max={360} step={5} unit="°"
                     onChange={(v) => setTweak("accentHue", v)} />

        <TweakSection label="Stream" />
        <TweakSlider label="Rate" value={t.streamRate} min={1} max={40} step={1} unit="/s"
                     onChange={(v) => setTweak("streamRate", v)} />
      </TweaksPanel>

      {settingsOpen && (
        <window.SettingsDialog
          onClose={() => setSettingsOpen(false)}
          levels={levels} setLevels={setLevels}
          categories={categories} setCategories={setCategories}
          enrichers={enrichers} setEnrichers={setEnrichers}
          enricherFieldCandidates={enricherFieldCandidates}
          rowFont={t.rowFont} setRowFont={(v) => setTweak("rowFont", v)}
          rowFontSize={t.rowFontSize} setRowFontSize={(v) => setTweak("rowFontSize", v)}
          fontOptions={FONT_OPTIONS}
          density={t.density} setDensity={(v) => setTweak("density", v)}
        />
      )}
      {bandingOpen && (
        <window.BandingDialog
          banding={banding}
          onApply={setBanding}
          onClose={() => setBandingOpen(false)}
        />
      )}
    </div>
  );
}

ReactDOM.createRoot(document.getElementById("root")).render(<App />);
