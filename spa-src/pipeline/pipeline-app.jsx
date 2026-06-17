// pipeline-app.jsx — top-level shell. Header strip + 3-column grid +
// optional sample-events drawer pinned to the bottom of the center pane.

// Operator-facing hint shown when adding a second sink is blocked because
// the pipeline has no Fan-Out step. Module-scope so add handlers and the
// catalog gating can share one string (DRY) without a render-scope TDZ.
const FANOUT_ADD_HINT = "Add the Fan-Out (Sinks) step to send logs to more than one sink.";

function relativeTime(ms) {
  if (ms < 1000) return ms + "ms ago";
  if (ms < 60_000) return Math.round(ms / 1000) + "s ago";
  if (ms < 3_600_000) return Math.round(ms / 60_000) + "m ago";
  return Math.round(ms / 3_600_000) + "h ago";
}

function Header({ tweaks, setTweak }) {
  return (
    <header className="hdr">
      {/* Brand + nav menu removed — the outer tab shell (Dashboard.html)
          already provides the logo and tab navigation. This inner header
          carries only pipeline status + actions. */}
      <div className="hdr-meta">
        <div>
          <span className="lbl">Running</span>
          <b>{PIPELINE.name}</b>
        </div>
        <div>
          <span className="lbl">Strategy</span>
          <b className="strat">{PIPELINE.strategy}</b>
        </div>
        {/* Build removed — redundant with the outer shell's build chip. */}
        <div>
          <span className="lbl">Reloaded</span>
          <b>{relativeTime(PIPELINE.reloadedAtMs)}</b>
        </div>
        <div>
          <span className="lbl">Config</span>
          <span className="ok-dot">matches binary</span>
        </div>
        <div>
          <span className="lbl">Edition</span>
          <b style={{ color: "var(--yellow)" }}>{PIPELINE.edition}</b>
        </div>
      </div>
      <div className="hdr-actions">
        {PIPELINE.readOnly && <span className="ro-badge">Read only</span>}
        <button className="hdr-pill" title={tweaks.direction === "bottom-up" ? "Flip to top-down (kernel → sinks)" : "Flip to bottom-up (sinks → kernel)"}
                onClick={() => setTweak("direction", tweaks.direction === "bottom-up" ? "top-down" : "bottom-up")}>
          <svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6"
               strokeLinecap="round" strokeLinejoin="round"
               style={{ transform: tweaks.direction === "bottom-up" ? "none" : "rotate(180deg)" }}>
            <path d="M8 13V3M4 7l4-4 4 4" />
          </svg>
          {tweaks.direction === "bottom-up" ? "Bottom-up" : "Top-down"}
        </button>
        <button className="hdr-pill" title="Toggle theme"
                onClick={() => setTweak("theme", tweaks.theme === "dark" ? "light" : "dark")}>
          <Icon name="sun" />
        </button>
        <button className="hdr-pill" title="Export signed config">
          <Icon name="copy" /> Export
        </button>
      </div>
    </header>
  );
}

// Live-feel sample events for the bottom drawer.
const SAMPLE_LINES = [
  { ts: "14:02:11.103", lvl: "info",  msg: 'POST /v1/orders user_id=18213 audit=true', verdict: "keep" },
  { ts: "14:02:11.118", lvl: "debug", msg: 'cache.lookup key=user:18213 hit=true',     verdict: "drop" },
  { ts: "14:02:11.131", lvl: "info",  msg: 'order.created id=ord_91kd amount=24.99',   verdict: "keep" },
  { ts: "14:02:11.144", lvl: "debug", msg: 'db.query SELECT 1 from health',            verdict: "drop" },
  { ts: "14:02:11.156", lvl: "warn",  msg: 'rate_limit.near user_id=18213 q=92/100',   verdict: "keep" },
  { ts: "14:02:11.172", lvl: "info",  msg: 'order.shipped id=ord_91kd carrier=ups',    verdict: "keep" },
  { ts: "14:02:11.189", lvl: "debug", msg: 'metric.flush count=812 ms=2',              verdict: "drop" },
  { ts: "14:02:11.201", lvl: "err",   msg: 'payment.declined id=ord_91l3 code=51',     verdict: "keep" },
  { ts: "14:02:11.215", lvl: "info",  msg: 'GET /healthz status=200',                  verdict: "drop" },
  { ts: "14:02:11.227", lvl: "debug", msg: 'cache.lookup key=user:18290 hit=false',    verdict: "drop" },
  { ts: "14:02:11.243", lvl: "info",  msg: 'session.refresh user_id=18290 audit=true', verdict: "keep" },
];

// ── NuGet installer dialog ──────────────────────────────────────────
// Stub of the host's "install missing sink package" flow. The real
// implementation would POST the package + version to a host endpoint
// that runs `dotnet add package` and queues a hot-reload.
function NugetDialog({ target, onClose, onInstall }) {
  // Defensive: the target is either a catalog item (id/kindKey + packageId +
  // installHint) or an in-lane unregistered sink (name + sinkKind +
  // packageId). Resolve fields that may be absent on one shape.
  var pkgId = target.packageId || ("Herald.Sinks." + (target.id || target.kindKey || ""));
  var label = target.name || target.displayName || target.id || pkgId;
  var installCmd = target.installHint || ("dotnet add package " + pkgId);
  return (
    <div className="modal-back" onClick={onClose}>
      <div className="modal nuget-modal" onClick={(e) => e.stopPropagation()}>
        <header className="nuget-hd">
          <div>
            <div className="nuget-kicker">Load / download sink</div>
            <h3 className="nuget-title">{pkgId}</h3>
            <div className="nuget-sub"><b>{label}</b> · {target.tier || "Community"}</div>
          </div>
          <button type="button" className="nuget-x" onClick={onClose} aria-label="Close">
            <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round">
              <path d="M3 3l10 10M13 3 3 13" />
            </svg>
          </button>
        </header>
        <div className="nuget-body">
          <p>
            This sink is advertised but not loaded in the running host. Load it
            to make it available. <b>Loading only installs the package</b> — it
            does not add the sink to your pipeline. Add and configure it as a
            separate step after it's loaded.
          </p>
          <div className="nuget-cmd">
            <span className="prompt">$</span>
            {installCmd}
          </div>
          <ul className="nuget-meta">
            <li><b>Package</b><span>{pkgId}</span></li>
            <li><b>License</b><span>Apache-2.0</span></li>
            <li><b>Tier</b><span>{target.tier || "Community"}</span></li>
          </ul>
          <p className="nuget-warn">
            <Icon name="warn" /> Loading registers the sink kind in the host so
            it can be added. It does not start emitting — a newly-added sink
            begins in TEST and emits only once you set it live.
          </p>
        </div>
        <footer className="nuget-foot">
          <button type="button" className="action-btn" onClick={onClose}>Cancel</button>
          <button type="button" className="action-btn primary dirty" onClick={onInstall}>
            Load / Download
          </button>
        </footer>
      </div>
    </div>
  );
}

// Confirm dialog shown before removing Fan-Out when more than one sink is
// configured. Removing Fan-Out drops every sink but the first, so we name
// the survivor and how many others go, and make the operator confirm.
function FanOutRemoveDialog({ step, sinks, onCancel, onConfirm }) {
  var list = Array.isArray(sinks) ? sinks : [];
  var firstName = list.length > 0 && list[0] ? (list[0].name || list[0].id || "the first sink") : "the first sink";
  var droppedCount = Math.max(0, list.length - 1);
  return (
    <div className="modal-back" onClick={onCancel}>
      <div className="modal nuget-modal" onClick={(e) => e.stopPropagation()}>
        <header className="nuget-hd">
          <div>
            <div className="nuget-kicker">Remove Fan-Out (Sinks)</div>
            <h3 className="nuget-title">Drops all sinks but the first</h3>
            <div className="nuget-sub">{droppedCount} other {droppedCount === 1 ? "sink" : "sinks"} will be removed</div>
          </div>
          <button type="button" className="nuget-x" onClick={onCancel} aria-label="Close">
            <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round">
              <path d="M3 3l10 10M13 3 3 13" />
            </svg>
          </button>
        </header>
        <div className="nuget-body">
          <p className="nuget-warn">
            <Icon name="warn" /> Removing Fan-Out drops all sinks but the first
            (<b>{firstName}</b>). The others will be removed.
          </p>
        </div>
        <footer className="nuget-foot">
          <button type="button" className="action-btn" onClick={onCancel}>Cancel</button>
          <button type="button" className="action-btn primary dirty"
                  onClick={() => onConfirm && onConfirm(step)}>
            Remove Fan-Out
          </button>
        </footer>
      </div>
    </div>
  );
}

// ── Toast stack ─────────────────────────────────────────────────────
function ToastStack({ toasts }) {
  return (
    <div className="toast-stack">
      {toasts.map((t) => (
        <div key={t.id} className={"toast toast-" + t.tone}>
          {t.tone === "ok" && (
            <svg width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <path d="M3 8l3.5 3.5L13 5" />
            </svg>
          )}
          <span>{t.msg}</span>
        </div>
      ))}
    </div>
  );
}

// ── Sink output formatters ─────────────────────────────────────────
// When a sink is in test mode, the sample-events dialog needs to show
// the OUTPUT — what the sink would push on the wire — not the input
// verdict. Each formatter takes a synthetic event and returns
// { kind: "line"|"block", text, level? } so the body can render
// consistently across very different shapes (text, JSONL, Splunk HEC
// payloads, framed binary, etc).
const SINK_FORMAT_OPTIONS = [
  { id: "rendered",   label: "Rendered text",  hint: "one line per event, formatted" },
  { id: "jsonl",      label: "JSON Lines",     hint: "one JSON object per line" },
  { id: "json-pretty",label: "JSON (pretty)",  hint: "indented JSON, one event per block" },
  { id: "csv",        label: "CSV",            hint: "comma-separated, header row" },
  { id: "splunk-hec", label: "Splunk HEC",     hint: "POST /services/collector — batched JSON events" },
  { id: "loki-push",  label: "Loki push",      hint: "POST /loki/api/v1/push — streams + values" },
  { id: "pagerduty",  label: "PagerDuty v2",   hint: "POST /v2/enqueue — single-event JSON" },
  { id: "binary",     label: "Binary stream",  hint: "framed bytes — preview as hex" },
];
// Best-guess format for a sink based on its kind/name; the operator
// can switch on the fly via the selector for sinks that support
// multiple serialisers.
function defaultFormatForSink(sink) {
  if (!sink) return "rendered";
  const k = ((sink.sinkKind || "") + " " + (sink.name || "") + " " + (sink.id || "")).toLowerCase();
  if (k.includes("splunk"))     return "splunk-hec";
  if (k.includes("loki"))       return "loki-push";
  if (k.includes("pagerduty"))  return "pagerduty";
  if (k.includes("parquet"))    return "binary";
  if (k.includes("rendered") || k.includes("console") || k.includes("unity")) return "rendered";
  if (k.includes("writer") || k.includes("audit") || k.includes("archive") || k.includes("jsonl")) return "jsonl";
  if (k.includes("csv"))        return "csv";
  return "rendered";
}
// Synthetic event stream — same templates the live viewer ships with,
// trimmed to the fields a sink cares about (timestamp, level, message,
// structured fields).
const _SINK_TEMPLATES = [
  { msg: "order created",                  level: "Information", fields: () => ({ orderId: Math.floor(Math.random()*99999), userId: "user_" + Math.floor(Math.random()*900+100), total: +(Math.random()*240+5).toFixed(2) }) },
  { msg: "payment captured",               level: "Information", fields: () => ({ orderId: Math.floor(Math.random()*99999), provider: "stripe", amount: +(Math.random()*240+5).toFixed(2), currency: "USD" }) },
  { msg: "inventory reserved",             level: "Debug",       fields: () => ({ sku: "SKU-" + Math.floor(Math.random()*900+100), qty: Math.floor(Math.random()*5+1), warehouse: "wh-east-1" }) },
  { msg: "shipment dispatched",            level: "Information", fields: () => ({ shipmentId: "shp_" + Math.random().toString(36).slice(2,8), carrier: "FedEx", ETA: "2d" }) },
  { msg: "auth token refreshed",           level: "Debug",       fields: () => ({ userId: "user_" + Math.floor(Math.random()*900+100), ttlSec: 3600 }) },
  { msg: "rate-limit threshold approached",level: "Warning",     fields: () => ({ endpoint: "/api/orders", limit: 1000, used: Math.floor(Math.random()*120+880) }) },
  { msg: "checkout failed",                level: "Error",       fields: () => ({ reason: "card_declined", orderId: Math.floor(Math.random()*99999), retryAttempt: Math.floor(Math.random()*3+1) }) },
  { msg: "webhook delivered",              level: "Information", fields: () => ({ url: "https://hooks.example.com/orders", statusCode: 200, durationMs: Math.floor(Math.random()*180+15) }) },
];
let _sinkSeq = 1;
function _mockSinkEvent() {
  const tpl = _SINK_TEMPLATES[Math.floor(Math.random() * _SINK_TEMPLATES.length)];
  const t = new Date();
  return {
    seq: _sinkSeq++,
    t: t.toISOString(),
    tEpochSec: Math.floor(t.getTime() / 1000),
    tEpochMs: t.getTime(),
    level: tpl.level,
    levelShort: { Information: "INF", Debug: "DBG", Warning: "WRN", Error: "ERR" }[tpl.level] || "INF",
    msg: tpl.msg,
    fields: tpl.fields(),
  };
}
function _renderRendered(ev) {
  // Level is conveyed by the per-row chip on the left, so we omit the
  // `[LVL]` prefix from the rendered text. That way Copy yields just
  // the wire-shaped message without the redundant level token, which
  // is the operator's expectation: "give me the output, not the chrome".
  const fields = Object.entries(ev.fields).map(([k,v]) => `${k}=${typeof v === "string" ? v : JSON.stringify(v)}`).join(" ");
  const tShort = ev.t.replace("T"," ").replace("Z","");
  return { kind: "line", level: ev.levelShort, text: `${tShort} ${ev.msg} ${fields}` };
}
function _renderJsonl(ev) {
  const obj = { "@t": ev.t, "@l": ev.level, "@mt": ev.msg, ...ev.fields };
  return { kind: "line", level: ev.levelShort, text: JSON.stringify(obj) };
}
function _renderJsonPretty(ev) {
  const obj = { "@t": ev.t, "@l": ev.level, "@mt": ev.msg, ...ev.fields };
  return { kind: "block", level: ev.levelShort, text: JSON.stringify(obj, null, 2) };
}
function _renderCsv(ev, idx, isFirst) {
  const fk = Object.keys(ev.fields);
  const row = [ev.t, ev.levelShort, JSON.stringify(ev.msg), ...fk.map((k) => {
    const v = ev.fields[k];
    return typeof v === "string" ? (v.includes(",") ? JSON.stringify(v) : v) : JSON.stringify(v);
  })].join(",");
  if (isFirst) return { kind: "block", text: ["timestamp","level","message",...fk].join(",") + "\n" + row };
  return { kind: "line", text: row };
}
function _renderSplunkHec(ev) {
  const body = { time: ev.tEpochSec, host: "herald-app", source: "order-service", sourcetype: "_json",
                 event: { message: ev.msg, level: ev.level, ...ev.fields } };
  return { kind: "block", level: ev.levelShort,
           text: `POST /services/collector  HTTP/1.1\nAuthorization: Splunk ••••\nContent-Type: application/json\n\n${JSON.stringify(body)}` };
}
function _renderLokiPush(ev) {
  const labels = { app: "order-service", level: ev.level.toLowerCase(), env: "prod" };
  const line = JSON.stringify({ msg: ev.msg, ...ev.fields });
  const body = { streams: [{ stream: labels, values: [[String(ev.tEpochMs * 1000000), line]] }] };
  return { kind: "block", level: ev.levelShort,
           text: `POST /loki/api/v1/push  HTTP/1.1\nContent-Type: application/json\n\n${JSON.stringify(body)}` };
}
function _renderPagerduty(ev) {
  const sev = ev.levelShort === "ERR" ? "error" : ev.levelShort === "WRN" ? "warning" : "info";
  if (ev.levelShort !== "ERR" && ev.levelShort !== "WRN") {
    return { kind: "block", level: "SUP", text: `# SUPPRESSED (severity < warning) — ${ev.msg}` };
  }
  const body = { routing_key: "R0••••••", event_action: "trigger", dedup_key: ev.msg + ":" + (ev.fields.orderId || ev.fields.sku || "any"),
                 payload: { summary: ev.msg, severity: sev, source: "order-service", custom_details: ev.fields } };
  return { kind: "block", level: ev.levelShort,
           text: `POST /v2/enqueue  HTTP/1.1\nContent-Type: application/json\n\n${JSON.stringify(body, null, 2)}` };
}
function _renderBinary(ev) {
  const bytes = new Array(28).fill(0).map(() => Math.floor(Math.random() * 256).toString(16).padStart(2, "0"));
  return { kind: "block", text: `frame#${ev.seq.toString().padStart(6, "0")}  (${ev.msg})\n00 00 00 1c  ${bytes.slice(0, 14).join(" ")}\n             ${bytes.slice(14).join(" ")}` };
}
function formatSinkEvent(format, ev, idx, isFirst) {
  switch (format) {
    case "rendered":    return _renderRendered(ev);
    case "jsonl":       return _renderJsonl(ev);
    case "json-pretty": return _renderJsonPretty(ev);
    case "csv":         return _renderCsv(ev, idx, isFirst);
    case "splunk-hec":  return _renderSplunkHec(ev);
    case "loki-push":   return _renderLokiPush(ev);
    case "pagerduty":   return _renderPagerduty(ev);
    case "binary":      return _renderBinary(ev);
    default:            return _renderRendered(ev);
  }
}

function SampleDrawer({ source, sink, onClose }) {
  const dialogRef = React.useRef(null);
  // Floating-window placement is persisted through usePipelineStore so
  // the operator's preferred sampler position+size sticks across
  // reloads AND round-trips through Pinia in the real host. Stored
  // under `sampleDialog.window` on the layout store; default to a
  // sensible centred-ish lower placement on first open.
  const [pos, setPos] = usePipelineStore("sampleDialog.window", () => {
    const w = Math.min(720, window.innerWidth - 60);
    const h = Math.min(360, window.innerHeight - 120);
    return {
      left: Math.max(20, Math.round((window.innerWidth - w) / 2)),
      top:  Math.max(20, Math.round(window.innerHeight - h - 80)),
      width: w, height: h,
    };
  });

  // Drag-to-move from the header. Same protocol as SinkOutputDialog:
  // pointer capture so the drag doesn't fight selection on covered
  // elements, viewport clamp so the title bar can't be dragged out of
  // reach.
  const onHeaderPointerDown = (e) => {
    if (e.button !== 0) return;
    if (e.target.closest("button")) return;
    e.preventDefault();
    const startX = e.clientX, startY = e.clientY;
    const start = { left: pos.left, top: pos.top };
    const target = e.currentTarget;
    target.setPointerCapture && target.setPointerCapture(e.pointerId);
    const onMove = (ev) => {
      const dx = ev.clientX - startX, dy = ev.clientY - startY;
      const maxL = Math.max(0, window.innerWidth - 120);
      const maxT = Math.max(0, window.innerHeight - 40);
      setPos((p) => ({
        ...p,
        left: Math.max(-Math.max(0, p.width - 120), Math.min(maxL, start.left + dx)),
        top:  Math.max(0, Math.min(maxT, start.top + dy)),
      }));
    };
    const onUp = (ev) => {
      target.releasePointerCapture && target.releasePointerCapture(ev.pointerId);
      target.removeEventListener("pointermove", onMove);
      target.removeEventListener("pointerup", onUp);
      target.removeEventListener("pointercancel", onUp);
    };
    target.addEventListener("pointermove", onMove);
    target.addEventListener("pointerup", onUp);
    target.addEventListener("pointercancel", onUp);
  };

  // Track CSS resize: both grab; persist back into state.
  React.useEffect(() => {
    if (!dialogRef.current || typeof ResizeObserver === "undefined") return;
    const el = dialogRef.current;
    const ro = new ResizeObserver(() => {
      const r = el.getBoundingClientRect();
      setPos((p) => (Math.abs(p.width - r.width) < 1 && Math.abs(p.height - r.height) < 1
        ? p : { ...p, width: Math.round(r.width), height: Math.round(r.height) }));
    });
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  // Clamp on browser resize.
  React.useEffect(() => {
    const onWinResize = () => {
      setPos((p) => {
        const maxL = Math.max(0, window.innerWidth - 120);
        const maxT = Math.max(0, window.innerHeight - 80);
        return { ...p, left: Math.min(p.left, maxL), top: Math.min(p.top, maxT) };
      });
    };
    window.addEventListener("resize", onWinResize);
    return () => window.removeEventListener("resize", onWinResize);
  }, []);

  // Esc closes.
  React.useEffect(() => {
    const onKey = (e) => { if (e.key === "Escape") onClose && onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  // ── Sink-output mode ────────────────────────────────────────────
  // When the dialog is opened from a sink's "View output" button, we
  // get a sink object alongside the display label. The body switches
  // to a live stream of mock events formatted per the sink's wire
  // shape, with a format selector + pause/copy/clear controls. For
  // step / filter / companion sources the body falls back to the
  // verdict (kept/dropped) view.
  const isSinkMode = !!sink;
  const [format, setFormat] = React.useState(() => defaultFormatForSink(sink));
  // Reset format if dialog is reused for a different sink.
  React.useEffect(() => { setFormat(defaultFormatForSink(sink)); }, [sink && sink.id]);
  const [paused, setPaused] = React.useState(false);
  const [events, setEvents] = React.useState([]);
  const bodyRef = React.useRef(null);

  // "Real messages over time" — a running total of how many events the
  // sink has actually emitted since the dialog opened, independent of
  // the view throttle below. This is the operator's reality check:
  // the wire is moving at sink.perSecond, even while the dialog is
  // only painting a fraction.
  const [totalSeen, setTotalSeen] = React.useState(0);
  const trueRate = (sink && sink.perSecond) || 5;
  React.useEffect(() => {
    if (!isSinkMode || paused) return;
    // Tick fast enough that the counter feels live (~10×/s) but slow
    // enough not to be a CPU hog. Each tick adds the fraction of one
    // second's worth of events; floor-rounded for display elsewhere.
    const TICK_MS = 100;
    const id = setInterval(() => {
      setTotalSeen((n) => n + trueRate * (TICK_MS / 1000));
    }, TICK_MS);
    return () => clearInterval(id);
  }, [isSinkMode, paused, trueRate]);

  // View limit — throttles how often the dialog shows a new event so
  // a chatty sink doesn't blow past at full speed. Same shape as the
  // Live View toolbar's simulation stepper: count + unit. Strictly a
  // VIEW helper — doesn't change what the sink actually emits.
  // Persisted through usePipelineStore so the operator's preferred
  // throttle sticks across reloads, scoped per tenant.pipeline like
  // the dialog placement.
  const [viewLimit, setViewLimit] = usePipelineStore(
    "sampleDialog.viewLimit",
    () => ({ count: 2, unit: "sec", enabled: true })
  );
  // Migrate older stored values (pre-`enabled`) so existing prefs stay
  // throttled by default instead of accidentally falling into unlimited.
  const throttleEnabled = viewLimit.enabled !== false;
  // unit → ms per displayed event. "sec" / "min" speak to wall-clock
  // pacing; the @Nhz options mirror the simulator's per-frame model so
  // a game-loop dev can see what a single-frame budget looks like.
  const VIEW_INTERVAL_MS = {
    sec:   (c) => Math.max(20, Math.round(1000 / Math.max(1, c))),
    min:   (c) => Math.max(20, Math.round(60_000 / Math.max(1, c))),
    "30hz":  (c) => Math.max(20, Math.round((1000 / 30) / Math.max(1, c))),
    "60hz":  (c) => Math.max(20, Math.round((1000 / 60) / Math.max(1, c))),
    "120hz": (c) => Math.max(20, Math.round((1000 / 120) / Math.max(1, c))),
  };
  const viewIntervalMs = throttleEnabled
    ? (VIEW_INTERVAL_MS[viewLimit.unit] || VIEW_INTERVAL_MS.sec)(viewLimit.count)
    // Throttle off → paint at the sink's actual emission rate. Floored
    // at 20 ms so a runaway sink (or a 0 perSecond) can't pin the CPU.
    : Math.max(20, Math.round(1000 / Math.max(1, trueRate)));
  const viewLimitLabel = (() => {
    const c = viewLimit.count;
    const noun = c === 1 ? "" : "s";
    if (viewLimit.unit === "sec")  return `${c} /sec`;
    if (viewLimit.unit === "min")  return `${c} /min`;
    return `${c} /${viewLimit.unit.replace("hz", " Hz")} frame${noun}`;
  })();

  React.useEffect(() => {
    if (!isSinkMode || paused) return;
    const id = setInterval(() => {
      setEvents((arr) => {
        const next = arr.concat([_mockSinkEvent()]);
        return next.length > 200 ? next.slice(next.length - 200) : next;
      });
    }, viewIntervalMs);
    return () => clearInterval(id);
  }, [isSinkMode, paused, viewIntervalMs]);
  React.useEffect(() => {
    if (!isSinkMode || paused) return;
    const el = bodyRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, [isSinkMode, events, paused]);
  const formatted = React.useMemo(() => {
    if (!isSinkMode) return [];
    return events.map((ev, i) => ({ id: ev.seq, level: ev.levelShort, ...formatSinkEvent(format, ev, i, i === 0) }));
  }, [isSinkMode, events, format]);
  const fmtMeta = SINK_FORMAT_OPTIONS.find((o) => o.id === format) || SINK_FORMAT_OPTIONS[0];
  const onCopy = () => {
    const blob = formatted.map((f) => f.text).join(format === "jsonl" || format === "csv" || format === "rendered" ? "\n" : "\n\n");
    if (navigator.clipboard) navigator.clipboard.writeText(blob);
  };
  const onClear = () => setEvents([]);

  return (
    <div className="modal-back sample-drawer-back">
      <div ref={dialogRef}
           className="sample-drawer sample-window"
           style={{ left: pos.left, top: pos.top, width: pos.width, height: pos.height }}
           role="dialog" aria-label={`Sample events for ${source}`}>
        <div className="sample-drawer-hd" onPointerDown={onHeaderPointerDown}>
          {/* Title — just "Events" now (no "Sample" prefix); the source
              chip carries the rest of the context. Title + source
              shrink/ellipsize first when the dialog narrows so the
              functional controls (format / view / actions) stay
              reachable. */}
          <span className="ttl"><span className="live-dot" /> Events</span>
          <span className="src">source: <b>{source}</b></span>
          {isSinkMode && (
            <span className="sample-fmt">
              <span className="sample-fmt-label">format</span>
              <select value={format} onChange={(e) => setFormat(e.target.value)}
                      onPointerDown={(e) => e.stopPropagation()}>
                {SINK_FORMAT_OPTIONS.map((o) => (
                  <option key={o.id} value={o.id}>{o.label}</option>
                ))}
              </select>
            </span>
          )}
          {isSinkMode && (
            <span className={"sample-fmt sample-view-limit" + (throttleEnabled ? "" : " off")}
                  title="View limit — throttles how often a new event paints; the sink keeps running at full speed in the background">
              <span className="sample-fmt-label">view</span>
              <div className="view-limit-stepper" onPointerDown={(e) => e.stopPropagation()}>
                <button type="button"
                        onClick={() => setViewLimit({ ...viewLimit, count: Math.max(1, viewLimit.count - 1), enabled: true })}
                        disabled={throttleEnabled && viewLimit.count <= 1}
                        aria-label="Show fewer events">−</button>
                <input type="number" min="1" max="999"
                       value={viewLimit.count}
                       onChange={(e) => {
                         const n = parseInt(e.target.value, 10);
                         if (Number.isFinite(n) && n > 0) setViewLimit({ ...viewLimit, count: Math.min(999, n), enabled: true });
                       }}
                       aria-label="View limit count" />
                <button type="button"
                        onClick={() => setViewLimit({ ...viewLimit, count: Math.min(999, viewLimit.count + 1), enabled: true })}
                        aria-label="Show more events">+</button>
                <select value={viewLimit.unit}
                        onChange={(e) => setViewLimit({ ...viewLimit, unit: e.target.value, enabled: true })}
                        aria-label="View limit unit">
                  <option value="sec">/sec</option>
                  <option value="min">/min</option>
                  <option value="30hz">/frame @30Hz</option>
                  <option value="60hz">/frame @60Hz</option>
                  <option value="120hz">/frame @120Hz</option>
                </select>
              </div>
              {/* Throttle toggle — clears the view limit so the dialog
                  paints at the sink's actual rate. Visible affordance
                  (not a hover-hidden close icon) so the operator can
                  see it's an option without poking at the stepper. */}
              {throttleEnabled ? (
                <button type="button" className="view-limit-clear"
                        onClick={() => setViewLimit({ ...viewLimit, enabled: false })}
                        title="Clear view throttle — paint at the sink's full rate">
                  clear
                </button>
              ) : (
                <button type="button" className="view-limit-resume"
                        onClick={() => setViewLimit({ ...viewLimit, enabled: true })}
                        title="Re-apply the throttle above">
                  throttle
                </button>
              )}
            </span>
          )}
          <span className="countdown">{paused
            ? "paused"
            : (isSinkMode
                ? `live · ${trueRate.toLocaleString()}/s`
                : "live · 4m 12s")}</span>
          <div className="sample-actions" onPointerDown={(e) => e.stopPropagation()}>
            <button type="button" className={"sample-action-btn" + (paused ? " on" : "")}
                    onClick={() => setPaused((p) => !p)}>
              {paused ? "Resume" : "Pause"}
            </button>
            {isSinkMode && (
              <>
                <button type="button" className="sample-action-btn" onClick={onCopy} disabled={!formatted.length}>
                  Copy
                </button>
                <button type="button" className="sample-action-btn" onClick={onClear} disabled={!formatted.length}>
                  Clear
                </button>
              </>
            )}
          </div>
          <button onClick={onClose} aria-label="Close sample drawer"><Icon name="cross" /></button>
        </div>
        {isSinkMode ? (
          <div ref={bodyRef} className={"sample-drawer-body sink-output-body fmt-" + format}>
            {formatted.length === 0 && (
              <div className="sink-output-empty">
                <span>waiting for events…</span>
                <span className="sink-output-empty-sub">test-mode tee from <b>{sink.name}</b> — events flow when callers emit through this sink.</span>
              </div>
            )}
            {formatted.map((f) => (
              <div key={f.id} className={"sink-output-row " + (f.kind === "block" ? "block " : "line ") + (f.level ? "lvl-" + f.level : "")}>
                {f.level && <span className="sink-output-lvl">{f.level}</span>}
                <pre className="sink-output-text">{f.text}</pre>
              </div>
            ))}
          </div>
        ) : (
          <div className="sample-drawer-body">
            <div className="sample-line" style={{ color: "var(--fg3)", fontWeight: 600, fontSize: 10,
                                                  letterSpacing: "0.04em", textTransform: "uppercase",
                                                  borderBottom: "1px solid var(--border)", paddingBottom: 4 }}>
              <span>time</span><span>level</span><span>message</span><span style={{ textAlign: "right" }}>verdict</span>
            </div>
            {SAMPLE_LINES.map((l, i) => (
              <div key={i} className={"sample-line " + (l.verdict === "keep" ? "kept" : "dropped")}>
                <span className="ts">{l.ts}</span>
                <span className={"lvl " + l.lvl}>{l.lvl.toUpperCase()}</span>
                <span className="msg">{l.msg}</span>
                <span className="verdict">{l.verdict === "keep" ? "✓ keep" : "✗ drop"}</span>
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}

const TWEAK_DEFAULTS = /*EDITMODE-BEGIN*/{
  "theme": "dark",
  "density": "regular",
  "showCompiledOut": true,
  "direction": "bottom-up"
}/*EDITMODE-END*/;

function App() {
  const [tweaks, setTweak] = useTweaks(TWEAK_DEFAULTS);

  // ── Server catalog refresh ──────────────────────────────────────────
  // pipeline-api.jsx fires `bootCatalogs()` on script load, which overlays
  // server-fetched sink / logger / filter arrays onto the window globals
  // the CatalogRail reads. This counter bumps on the `pipeline:catalogs-loaded`
  // event so the CatalogRail picks up the new arrays on next render.
  const [catalogGeneration, setCatalogGeneration] = React.useState(0);
  React.useEffect(() => {
    const onLoaded = () => {
      setCatalogGeneration((g) => g + 1);
      // Pipeline content: re-read from server-populated globals.
      // STEPS = loggers from bootstrap.loggers[] (chain section)
      // SINKS = sinks from bootstrap.sinks[] (sinks section)
      // Separate concerns, no cross-listing.
      if (window.STEPS) {
        setChainSteps(window.STEPS);
      }
      if (window.SINKS) {
        setSinks(window.SINKS);
      }
    };
    window.addEventListener("pipeline:catalogs-loaded", onLoaded);
    return () => window.removeEventListener("pipeline:catalogs-loaded", onLoaded);
  }, []);

  // Start with the Filtering step selected — that's the densest control
  // surface and the most likely first thing the operator wants to inspect.
  // Start with NO selection and ALL lanes collapsed when the store has
  // no record for this tenant.pipeline yet — the page opens as a quiet
  // glance, the operator pops a lane open when they want to inspect.
  // Subsequent visits restore the operator's last layout from Pinia.
  const [selection, setSelection] = usePipelineStore("selection", null);
  const [expandedSteps, setExpandedSteps] = usePipelineStore("expandedSteps", () => ({}));
  const [sampling, setSampling] = React.useState(null);

  // chainSteps owns the running pipeline's logger order. Dragging from the
  // catalog inserts a new instance; dragging within the chain reorders.
  const [chainSteps, setChainSteps] = React.useState(STEPS);
  const [drag, setDrag] = React.useState(null);



  // Sinks lane drop — synthesise a new sink from the catalog row. New
  // entries land at the end of the lane in "test" run state until the
  // user reviews them.
  const [sinks, setSinks] = React.useState(SINKS);
  const onDropSink = React.useCallback(() => {
    setDrag((cur) => {
      if (!cur || cur.source !== "catalog-sink") return cur;
      // Single-sink cap without Fan-Out — same rule the server enforces.
      // Block the drop and tell the operator how to lift the cap. Read the
      // current counts off the live arrays (not stale closure) defensively.
      var hasFanOut = Array.isArray(chainSteps) && chainSteps.some(function(s) { return s && s.id === "fanOut"; });
      if (!hasFanOut && Array.isArray(sinks) && sinks.length >= 1) {
        pushToast(FANOUT_ADD_HINT, "warn");
        return null;
      }
      const it = cur.item;
      const synthId = it.id.toLowerCase() + "-" + Date.now();
      const synth = {
        id: synthId,
        name: it.name.toLowerCase().replace(/\s+/g, "-"),
        kind: "sink",
        sinkKind: it.name,
        icon: it.icon || "http",
        tier: it.tier || "Community",
        // Newly-added sinks land in disabled+testMode so they don't ship
        // events to a freshly-typed endpoint before the operator reviews
        // the config. Publishing them flips them live.
        runState: "disabled",
        testMode: true,
        domain: it.domain || (typeof resolveSinkDomain === "function"
                              ? resolveSinkDomain({ id: it.id, sinkKind: it.name, name: it.name })
                              : "general"),
        customised: false,
        summary: it.sub || "",
        perSecond: 0,
        // Inherit install state from the catalog row so dropping an
        // uninstalled sink immediately reads as "needs package install".
        registered: it.installed === false ? false : true,
        ...(it.installed === false ? {
          packageId: "Herald.Sinks." + it.id,
          packageVersion: "1.0.0",
        } : {}),
        fields: [
          { id: "label", kind: "text", label: "Label", value: it.name.toLowerCase().replace(/\s+/g, "-") },
        ],
      };
      setSinks((arr) => [...arr, synth]);
      // The new sink is dirty against the running config until it ships.
      markDirty("sink:" + synthId);
      markDirty("chain");
      // LOCAL operation only. Server call happens on Publish.
      // The synth gives the operator instant feedback; the actual
      // server POST fires when they publish the pipeline.
      return null;
    });
    // pushToast is a stable useCallback declared later in this component;
    // it is referenced from the body (resolved at call time) and intentionally
    // left out of the dep array to avoid a render-time temporal-dead-zone on
    // its const binding. chainSteps/sinks ARE in deps so the gate reads fresh
    // counts.
  }, [markDirty, chainSteps, sinks]);
  const onChainDragStart = React.useCallback((step) => {
    setChainSteps((curr) => {
      const idx = curr.findIndex((s) => s.id === step.id);
      setDrag({ source: "chain", id: step.id, fromIndex: idx });
      return curr;
    });
  }, []);
  const onChainDragEnd = React.useCallback(() => setDrag(null), []);

  // Remove a logger from the chain. Strategy structural pieces (FanOut)
  // are kept by the matrix; the StepCard hides the remove button on them.
  // LOCAL operation only — server call happens on Publish.
  // Pending Fan-Out removal awaiting operator confirmation. Holds the step
  // object so the confirm dialog can name it and the commit path can run the
  // real removal. null when no warning is pending.
  const [fanOutRemoveWarn, setFanOutRemoveWarn] = React.useState(null);

  // The real removal — pulled out so both the direct path and the
  // confirm-dialog path run identical logic.
  const commitRemoveStep = React.useCallback((step) => {
    setChainSteps((arr) => arr.filter((s) => s.id !== step.id));
    setSelection((sel) => (sel && sel.kind === "step" && sel.id === step.id ? null : sel));
    bumpDirty();
    // Linked state is DERIVED from chainSteps via linkedLoggerKinds —
    // removing from chainSteps automatically recomputes the linked set
    // and the catalog updates. No manual LOGGERS[i].linked mutation.
    // Expand the loggers section so the operator sees the item return.
    setFocus("loggers");
  }, [bumpDirty]);

  const onRemoveStep = React.useCallback((step) => {
    // Removing Fan-Out collapses the pipeline to a single sink (the server
    // keeps the first and drops the rest). Warn before that drop when more
    // than one sink exists, so the loss is a confirmed choice, not a
    // surprise. Defensive: tolerate a missing/odd step or sinks array.
    var isFanOut = step && step.id === "fanOut";
    var sinkCount = Array.isArray(sinks) ? sinks.length : 0;
    if (isFanOut && sinkCount > 1) {
      setFanOutRemoveWarn(step);
      return;
    }
    commitRemoveStep(step);
  }, [commitRemoveStep, sinks]);

  // ── Derived linked state (CUPID composable + DRY) ────────────────
  // Linked state is computed from chainSteps, not stored on catalog
  // items. Adding to or removing from the chain changes chainSteps,
  // which recomputes these Sets, which recomputes the catalog's
  // visible lists via computeAvailable(). No manual LOGGERS[i].linked
  // mutation needed. One mechanism, both sections.
  //
  // Loggers: a catalog item is included if its kindKey (id) appears in
  // the chain. Chain steps use the raw kindKey as their id (no timestamp),
  // so the match is a direct id comparison.
  const linkedLoggerKinds = React.useMemo(function() {
    var s = new Set();
    for (var i = 0; i < chainSteps.length; i++) {
      s.add(chainSteps[i].id);
    }
    return s;
  }, [chainSteps]);

  // Fan-Out gating (mirrors the server's single-sink-without-fanOut rule so
  // the operator sees it BEFORE hitting it). Fan-Out is the chain step that
  // lets a pipeline send to more than one sink. Without it the pipeline is
  // capped at a single sink; with it, 0..n. Defensive: tolerate a missing or
  // odd chainSteps/sinks array — default to "present" so we never wrongly
  // block when state is mid-load.
  const fanOutPresent = React.useMemo(
    function() {
      return Array.isArray(chainSteps) && chainSteps.some(function(s) { return s && s.id === "fanOut"; });
    },
    [chainSteps]
  );
  // True once adding another sink would exceed the no-Fan-Out cap of one.
  const sinkAddBlocked = !fanOutPresent && Array.isArray(sinks) && sinks.length >= 1;

  // Catalog focus — backed by state so lane-background clicks and drag
  // operations can override what the selection alone would set. We keep
  // selection-derived focus in sync via an effect; explicit calls (lane
  // click, drag-start) win until the next selection change.
  const [focus, setFocus] = React.useState("filters");
  React.useEffect(() => {
    if (!selection) return;
    if (selection.kind === "sink") { setFocus("sinks"); return; }
    if (selection.kind === "filter") { setFocus("filters"); return; }
    if (selection.kind === "step") {
      // FilteringLogger instances always show as "loggers" by default
      // (they are added from the catalog), but once selected they own
      // a filter list — pop the filter-templates section so the next
      // natural action (add a filter) is one click away.
      const step = chainSteps.find((s) => s.id === selection.id);
      if (step && (step.id === "filtering" || Array.isArray(step.filters))) { setFocus("filters"); return; }
      setFocus("loggers"); return;
    }
  }, [selection, chainSteps]);

  // Drag-start hooks override focus to the most useful section. Dragging
  // the FilteringLogger specifically pops the filter-templates section so
  // the operator can pick the filters they want to drop in next.
  const onDragLogger = React.useCallback((item) => {
    if (item == null) { setDrag(null); return; }
    setDrag({ source: "catalog", id: item.id, item });
    if (item.id === "filtering") setFocus("filters");
  }, []);
  const onAddLogger = React.useCallback((item) => {
    // Click-to-add: create a step from the catalog item and append to chain.
    var synth = {
      id: item.id,
      name: item.name || item.id,
      kind: "step",
      icon: item.icon || "plug",
      tier: item.tier || "Community",
      customised: true,
      purpose: item.description || "",
      summary: [],
      fields: [],
      filters: [],
    };
    setChainSteps(function(arr) { return arr.concat([synth]); });
    bumpDirty();
    ensureExpanded("lane:chain");
    // Linked state is DERIVED — adding to chainSteps recomputes
    // linkedLoggerKinds, which hides the item in the catalog.
  }, [bumpDirty, ensureExpanded]);
  const onDragSink = React.useCallback((item) => {
    if (item == null) { setDrag(null); return; }
    setDrag({ source: "catalog-sink", id: item.id, item });
    setFocus("sinks");
  }, []);
  // ── Collapse state (per-item, manually controlled) ────────────────
  // Single source of truth: a Set of keys identifying which containers
  // are collapsed. Keys follow `<kind>:<id>` so we can address lanes,
  // chain steps, sinks, and kernel companions uniformly.
  //
  //   "lane:sinks"  "lane:chain"  "lane:kernel"
  //   "step:<id>"   "sink:<id>"   "companion:<id>"
  //
  // Behaviour split:
  //   • Chevron click → toggle that item's key only (aesthetics, no
  //     selection, no catalog focus change).
  //   • Body click   → ensure this item is expanded, and additionally
  //     drive selection / catalog focus / lane focus.
  //
  // A real Pinia binding would mirror this Set through the store; here
  // we emit a `pipelineconfig.collapsed.*` window event so the wiring
  // is observable in dev tools.
  const [collapsedKeys, setCollapsedKeys] = usePipelineStore(
    "collapsedKeys",
    () => new Set(["lane:sinks", "lane:chain", "lane:kernel", "lane:strategy"]),
  );
  const emitPinia = React.useCallback((action, detail) => {
    try {
      window.dispatchEvent(new CustomEvent("pipelineconfig.collapsed." + action, { detail }));
    } catch (e) { /* ignore in non-DOM contexts */ }
  }, []);
  const isCollapsed = React.useCallback((key) => collapsedKeys.has(key), [collapsedKeys]);
  const toggleCollapsed = React.useCallback((key) => {
    setCollapsedKeys((s) => {
      const next = new Set(s);
      const willCollapse = !next.has(key);
      if (willCollapse) next.add(key); else next.delete(key);
      emitPinia("toggle", { key, collapsed: next.has(key), keys: [...next] });
      // Collapsing a lane that contains the current selection clears the
      // detail panel — the selected card is about to be hidden anyway,
      // so leaving its config open is misleading. Same rule for cards.
      if (willCollapse) {
        setSelection((sel) => {
          if (!sel) return null;
          const selKey = sel.kind === "sink" ? "sink:" + sel.id
                       : sel.kind === "companion" ? "companion:" + sel.id
                       : sel.kind === "step" ? "step:" + sel.id
                       : null;
          if (selKey === key) return null;
          const selLane = sel.kind === "sink" ? "lane:sinks"
                        : sel.kind === "companion" ? "lane:kernel"
                        : (sel.kind === "step" || sel.kind === "filter") ? "lane:chain"
                        : null;
          if (selLane === key) return null;
          return sel;
        });
      }
      return next;
    });
  }, [emitPinia]);
  const ensureExpanded = React.useCallback((key) => {
    setCollapsedKeys((s) => {
      if (!s.has(key)) return s;
      const next = new Set(s); next.delete(key);
      emitPinia("expand", { key, keys: [...next] });
      return next;
    });
  }, [emitPinia]);
  const shrinkAllLanes = React.useCallback(() => {
    setCollapsedKeys((s) => {
      const next = new Set(s);
      next.add("lane:sinks"); next.add("lane:chain"); next.add("lane:kernel");
      emitPinia("shrink-all", { keys: [...next] });
      return next;
    });
    // Nothing visible left in the lanes → drop selection so the detail
    // panel falls back to its empty-state pitch.
    setSelection(null);
  }, [emitPinia]);
  const expandAllLanes = React.useCallback(() => {
    setCollapsedKeys((s) => {
      const next = new Set(s);
      next.delete("lane:sinks"); next.delete("lane:chain"); next.delete("lane:kernel");
      emitPinia("expand-all", { keys: [...next] });
      return next;
    });
  }, [emitPinia]);

  // Clicking a lane's background (not a card, not the chevron) focuses
  // the catalog for that lane AND collapses the other two so the
  // operator works on one stage at a time.
  const focusLane = React.useCallback((laneFocus) => {
    setFocus(laneFocus);
    let laneKey = null;
    if (laneFocus === "sinks") laneKey = "sinks";
    else if (laneFocus === "loggers" || laneFocus === "filters") laneKey = "chain";
    else if (laneFocus === "kernel") laneKey = "kernel";
    if (laneKey) {
      // Switching focus to a different lane drops any selection that
      // doesn't live in that lane — the detail panel resets to its
      // empty state so the operator can pick a card in the newly-
      // focused lane. Selection inside the same lane survives.
      setSelection((sel) => {
        if (!sel) return null;
        const selLane = sel.kind === "sink" ? "sinks"
                      : sel.kind === "companion" ? "kernel"
                      : (sel.kind === "step" || sel.kind === "filter") ? "chain"
                      : null;
        return selLane === laneKey ? sel : null;
      });
      setCollapsedKeys((s) => {
        const next = new Set(s);
        next.delete("lane:" + laneKey);
        for (const k of ["sinks", "chain", "kernel"]) {
          if (k !== laneKey) next.add("lane:" + k);
        }
        emitPinia("focus-lane", { laneKey, keys: [...next] });
        return next;
      });
    }
  }, [emitPinia]);
  const onExpandAll = expandAllLanes;
  const onShrinkAll = shrinkAllLanes;

  // ── Pipeline actions (reset / load / publish) ──────────────────────
  // Dirty is now a SET of source keys, not a counter. Each config-changing
  // action records WHICH thing changed:
  //   "sink:<id>"     — a sink's config edited (per-sink publish target)
  //   "step:<id>"     — a chain step's config edited
  //   "chain"         — chain-wide structural edit (add/remove/reorder logger)
  //   "strategy"      — strategy radio flipped
  // The Publish button stays enabled until the set is empty. Individual
  // sinks can publish themselves via REST (POST /api/registry/{name}/sinks/{id}/publish),
  // which removes ONLY their key. When the set empties on its own, the
  // reset baseline is rolled forward to match the current config and the
  // top button reverts to "Published".
  const [pendingKeys, setPendingKeys] = React.useState(() => new Set());
  const markDirty = React.useCallback((key = "general") => {
    setPendingKeys((s) => {
      if (s.has(key)) return s;
      const next = new Set(s); next.add(key); return next;
    });
  }, []);
  const clearDirty = React.useCallback((key) => {
    setPendingKeys((s) => {
      if (!s.has(key)) return s;
      const next = new Set(s); next.delete(key); return next;
    });
  }, []);
  // Legacy alias — anywhere the code says "something changed but we
  // don't want to track at the per-source level", it records a coarse
  // "chain" key. Sinks and steps use markDirty(...) directly.
  const bumpDirty = React.useCallback(() => markDirty("chain"), [markDirty]);
  const [toasts, setToasts] = React.useState([]);
  const pushToast = React.useCallback((msg, tone) => {
    const id = Date.now() + Math.random();
    setToasts((t) => [...t, { id, msg, tone: tone || "info" }]);
    setTimeout(() => setToasts((t) => t.filter((x) => x.id !== id)), 3200);
  }, []);
  const dirty = pendingKeys.size > 0;

  // Pipeline strategy — top-level radio selecting which named strategy
  // the host runs. The matrix lists FilterEarly / Default / Minimal /
  // Custom; switching is a config change and counts toward dirty until
  // Published. Sits at the V's narrow point (before compiled-out).
  const [strategy, setStrategy] = React.useState(PIPELINE.strategy);
  const onStrategyChange = React.useCallback((next) => {
    setStrategy(next);
    bumpDirty();
  }, [bumpDirty]);

  // Baselines for reset. Initially the data file, but every successful
  // publish (whole-pipeline OR last-pending-sink) rolls the baseline forward
  // to whatever was just shipped, so Reset always means "back to running".
  const baselineRef = React.useRef({ steps: STEPS, sinks: SINKS, strategy: PIPELINE.strategy });
  const onReset = React.useCallback(() => {
    setChainSteps(baselineRef.current.steps);
    setSinks(baselineRef.current.sinks);
    setStrategy(baselineRef.current.strategy);
    setSelection(null);
    setPendingKeys(new Set());
    pushToast("Reset to running pipeline", "info");
  }, [pushToast]);
  const onLoadJson = React.useCallback(() => {
    // Stub — a real impl opens a file picker, parses JSON, rebuilds the
    // chainSteps + sinks arrays. The toast keeps the affordance present
    // until that wiring lands.
    pushToast("Load JSON — file picker not wired yet", "info");
  }, [pushToast]);
  // Publish the whole draft pipeline to Herald.OSS. This is the heartbeat:
  // it assembles the bootstrap JSON from the operator's local edits
  // (chainSteps + sinks, merged onto the non-editable fields stashed on
  // boot), stages it as a draft, then POSTs publish so the server rebuilds
  // the live pipeline.
  //
  // Success: toast + roll the reset baseline forward (pending IS the new
  // running pipeline) + clear pending.
  // Failure: toast the error + KEEP pending so the operator doesn't lose
  // their draft.
  const onPublish = React.useCallback(() => {
    const n = pendingKeys.size;
    if (n === 0) return;
    const bootstrap = window.PipelineApi.buildBootstrapJson({ chainSteps, sinks });
    // Snapshot the edits we're shipping so the success branch rolls the
    // baseline to exactly what the server confirmed (not a later state).
    const shipped = { steps: chainSteps, sinks, strategy };
    pushToast(`Publishing ${n} edit${n === 1 ? "" : "s"} to Herald.OSS…`, "info");
    window.PipelineApi.publishPipeline("acme", "default", bootstrap)
      .then(function() {
        baselineRef.current = shipped;
        setPendingKeys(new Set());
        pushToast("Published to Herald.OSS", "ok");
      })
      .catch(function(err) {
        // Keep pendingKeys intact — the draft survives a failed publish.
        pushToast("Publish failed · " + (err && err.message ? err.message : "unknown error"), "warn");
      });
  }, [pendingKeys, chainSteps, sinks, strategy, pushToast]);

  // Per-sink publish. Real call: POST /api/registry/{name}/sinks/{id}/publish.
  // On success we drop ONLY that sink's key from the pending set. If that
  // was the last pending edit, the reset baseline rolls forward and the
  // header Publish button flips to "Published" (handled by dirty=size>0).
  const onPublishSink = React.useCallback((sinkId) => {
    const key = "sink:" + sinkId;
    if (!pendingKeys.has(key)) return;
    const sink = sinks.find((s) => s.id === sinkId);
    pushToast(`POST .../sinks/${sinkId}/publish…`, "info");
    setTimeout(() => {
      setPendingKeys((s) => {
        if (!s.has(key)) return s;
        const next = new Set(s); next.delete(key);
        // If this was the last pending change, roll the baseline forward
        // to the current config so Reset means "back to live" again.
        if (next.size === 0) {
          baselineRef.current = { steps: chainSteps, sinks, strategy };
        }
        return next;
      });
      pushToast(`Published sink · ${sink ? sink.name : sinkId}`, "ok");
    }, 240);
  }, [pendingKeys, chainSteps, sinks, strategy, pushToast]);

  // Per-sink run-state — real server call. runState is one of
  // "test" | "live" | "disabled". A new sink starts at "test" (not emitting);
  // setting it "live" triggers the host's hot-swap so it starts emitting with
  // no restart. We move local state optimistically so the chip flips at once,
  // fire PUT /sinks/{id} { runState }, then reconcile from the server's echoed
  // sink. On failure we surface it AND roll the chip back to its prior state
  // so the UI never claims a state the host didn't accept (defensive).
  const onSinkRunState = React.useCallback((sinkId, nextState) => {
    const scope = window.PipelineApi.getScope();
    let prevState = null;
    setSinks((arr) => arr.map((s) => {
      if (s.id !== sinkId) return s;
      prevState = s.runState;
      // Only "live" emits; "test" and "disabled" both read 0/s.
      return { ...s, runState: nextState, perSecond: nextState === "live" ? s.perSecond : 0 };
    }));
    pushToast(`Setting ${sinkId} → ${nextState}…`, "info");
    window.PipelineApi.setSinkRunState(scope.tenantId, scope.pipelineId, sinkId, nextState)
      .then((updated) => {
        // Reconcile to the server's authoritative runState (it may resolve
        // differently than requested).
        if (updated && updated.runState) {
          setSinks((arr) => arr.map((s) => s.id === sinkId
            ? { ...s, runState: updated.runState, perSecond: updated.runState === "live" ? s.perSecond : 0 }
            : s));
        }
        pushToast(`sink ${sinkId} → ${(updated && updated.runState) || nextState}`, "ok");
      })
      .catch((err) => {
        // Roll back the optimistic flip on failure.
        if (prevState != null) {
          setSinks((arr) => arr.map((s) => s.id === sinkId ? { ...s, runState: prevState } : s));
        }
        pushToast(`Run-state change failed · ${err && err.message ? err.message : "unknown error"}`, "warn");
      });
  }, [pushToast]);
  const onSinkTestMode = React.useCallback((sinkId, on) => {
    pushToast(`PATCH .../sinks/${sinkId}/testmode → ${on ? "on" : "off"}…`, "info");
    setSinks((arr) => arr.map((s) => s.id === sinkId ? { ...s, testMode: !!on } : s));
    setTimeout(() => pushToast(`sink ${sinkId} test mode ${on ? "on" : "off"}`, "ok"), 240);
  }, [pushToast]);

  // View-output button on a test-mode sink opens the Sample-events
  // dialog scoped to that sink. One dialog pattern for both
  // "what's a step filtering" and "what's a sink emitting" — the
  // operator only learns the chrome once.
  const onSinkViewOutput = React.useCallback((sinkId) => {
    setSampling("sink:" + sinkId);
  }, []);

  // Remove a sink from the lane. LOCAL operation only — server call
  // happens on Publish. The sink also drops out of pending state
  // (publishing nothing left to publish for that removed id).
  const onRemoveSink = React.useCallback((sinkId) => {
    setSinks((arr) => arr.filter((s) => s.id !== sinkId));
    setSelection((sel) => (sel && sel.kind === "sink" && sel.id === sinkId ? null : sel));
    clearDirty("sink:" + sinkId);
    markDirty("chain"); // structural change to the fan-out
    pushToast("Sink removed · publish to commit", "info");
    // LOCAL operation only. Server call happens on Publish.
  }, [clearDirty, markDirty, pushToast]);

  // Sink field-edit signal from the detail panel — marks just that sink
  // dirty so it becomes individually publishable.
  const onSinkEdited = React.useCallback((sinkId, dirtyState) => {
    if (dirtyState) markDirty("sink:" + sinkId);
    else            clearDirty("sink:" + sinkId);
  }, [markDirty, clearDirty]);

  // Load/Download dialog target. Opened from two places, both DOWNLOAD-only
  // (install the package → advertised becomes loaded; never adds to the
  // pipeline — see project_sink_catalog_model):
  //   • an advertised catalog item (onAddSink routes here when not loaded)
  //   • an already-in-lane sink whose package isn't registered (legacy path)
  const [nugetTarget, setNugetTarget] = React.useState(null);
  const onUnregisteredSink = React.useCallback((sink) => setNugetTarget(sink), []);
  const closeNuget = React.useCallback(() => setNugetTarget(null), []);
  // Real install: POST /api/sinks/{kindKey}/install. The kindKey is the
  // catalog item's id (advertised path) or the in-lane sink's kind. On 200
  // the sink is loaded host-wide; we flip the catalog item's `installed`
  // flag and refresh the catalog so the rail stops showing "needs install".
  // We do NOT add it to the pipeline — that stays a separate action.
  const installPackage = React.useCallback(() => {
    if (!nugetTarget) return;
    const target = nugetTarget;
    const kindKey = target.id || target.kindKey || target.sinkKind;
    setNugetTarget(null);
    if (!kindKey) {
      pushToast("Cannot install — missing sink kind", "warn");
      return;
    }
    pushToast(`Loading ${target.packageId || kindKey}…`, "info");
    window.PipelineApi.installSink(kindKey)
      .then(() => {
        // Flip the local catalog flag so the rail reads "loaded" at once,
        // then refresh from the server for the authoritative state.
        if (Array.isArray(window.SINK_KINDS)) {
          window.SINK_KINDS = window.SINK_KINDS.map((k) =>
            k.id === kindKey ? { ...k, installed: true } : k);
        }
        // Any in-lane sink referencing this package is now registered.
        setSinks((arr) => arr.map((s) =>
          (s.sinkKind === kindKey || s.id === target.id)
            ? { ...s, registered: true } : s));
        if (window.PipelineApi.bootCatalogs) window.PipelineApi.bootCatalogs();
        pushToast(`${target.packageId || kindKey} loaded — add it to use it`, "ok");
      })
      .catch((err) => {
        pushToast(`Load failed · ${err && err.message ? err.message : "unknown error"}`, "warn");
      });
  }, [nugetTarget, pushToast]);
  const onDropAtIndex = React.useCallback((dropIndex) => {
    setDrag((cur) => {
      if (!cur) return null;
      if (cur.source === "catalog") {
        const it = cur.item;
        // Raw kindKey as the step ID — uniqueness rule prevents duplicates.
        const synth = {
          id: it.id,
          name: it.name, kind: "step",
          icon: it.icon || "render",
          tier: it.tier || "Community",
          customised: false,
          purpose: it.sub || "",
          cost: { lane: "Chain", ns: 0, bytes: 0 },
          summary: [{ k: "status", v: "newly added" }],
          fields: [],
          // FilteringLogger needs an empty filter list so the chain card
          // expands to a "drop filters here" surface immediately.
          ...(it.id === "filtering" ? { filters: [] } : {}),
        };
        setChainSteps((arr) => {
          const next = arr.slice();
          next.splice(Math.max(0, Math.min(next.length, dropIndex)), 0, synth);
          return next;
        });
        bumpDirty();
        // FilteringLogger: select + expand + pop the filter-templates
        // section so the operator can add filters next. The step id is
        // the raw kindKey (it.id) — no timestamp suffix.
        if (it.id === "filtering") {
          setSelection({ kind: "step", id: it.id });
          setExpandedSteps((e) => ({ ...e, [it.id]: true }));
          setFocus("filters");
          ensureExpanded("lane:chain");
        }
        // Linked state is DERIVED from chainSteps — the splice above
        // already changed chainSteps, which recomputes linkedLoggerKinds
        // and hides the item from the catalog. No manual mutation needed.
      } else if (cur.source === "chain") {
        setChainSteps((arr) => {
          const next = arr.slice();
          const [moved] = next.splice(cur.fromIndex, 1);
          let to = dropIndex;
          if (cur.fromIndex < to) to -= 1;
          to = Math.max(0, Math.min(next.length, to));
          next.splice(to, 0, moved);
          return next;
        });
        bumpDirty();
      }
      return null;
    });
  }, [bumpDirty]);

  // Keep <html data-theme> + data-direction in sync with the tweaks so the
  // whole stylesheet (cards, chips, sample-drawer, V watermark) flips at once.
  React.useEffect(() => {
    document.documentElement.setAttribute("data-theme", tweaks.theme === "light" ? "light" : "dark");
  }, [tweaks.theme]);
  React.useEffect(() => {
    document.documentElement.setAttribute("data-direction", tweaks.direction === "top-down" ? "top-down" : "bottom-up");
  }, [tweaks.direction]);

  // Density preset — applies via inline CSS vars on the .app grid.
  const densityCss = {
    compact: { "--gap": "8px", "--card-pad": "8px", "--lane-gap": "10px" },
    regular: { "--gap": "12px", "--card-pad": "12px", "--lane-gap": "14px" },
    loose:   { "--gap": "16px", "--card-pad": "16px", "--lane-gap": "20px" },
  }[tweaks.density] || {};

  // When a step is selected and it has filters, auto-expand it so the
  // operator sees the filter list right away — that's the whole point of
  // selecting Filtering. Selecting any card also focuses its parent lane
  // so the other two collapse for tunnel-vision editing.
  const handleSelect = (sel) => {
    setSelection(sel);
    // Body click on an item: ensure its container is expanded so the
    // newly-selected card is visible. Chevron clicks DON'T touch
    // selection so they don't end up here.
    if (sel.kind === "sink") ensureExpanded("lane:sinks");
    else if (sel.kind === "companion") ensureExpanded("lane:kernel");
    else if (sel.kind === "step") {
      ensureExpanded("lane:chain");
      ensureExpanded("step:" + sel.id);
    } else if (sel.kind === "filter") {
      ensureExpanded("lane:chain");
    }
    if (sel.kind === "step") {
      const step = chainSteps.find((s) => s.id === sel.id);
      if (step?.filters?.length) {
        setExpandedSteps((e) => ({ ...e, [sel.id]: true }));
      }
    }
    if (sel.kind === "filter") {
      // Walking down to a filter — keep the parent step expanded.
      for (const s of chainSteps) {
        if ((s.filters || []).some((f) => f.id === sel.id)) {
          setExpandedSteps((e) => ({ ...e, [s.id]: true }));
          ensureExpanded("step:" + s.id);
          break;
        }
      }
    }
  };

  const toggleStep = (id) => {
    setExpandedSteps((e) => ({ ...e, [id]: !e[id] }));
  };

  const sourceLabel =
    sampling?.startsWith("step:") ? `step · ${sampling.slice(5)}` :
    sampling?.startsWith("sink:") ? `sink · ${sampling.slice(5)}` :
    sampling?.startsWith("filter:") ? `filter · ${sampling.slice(7)}` :
    sampling?.startsWith("companion:") ? `companion · ${sampling.slice(10)}` :
    "";

  return (
    <div className="app" style={densityCss} data-screen-label="Pipeline configuration">
      <Header tweaks={tweaks} setTweak={setTweak} />
      <div className="main" style={{ position: "relative" }}>
        <CatalogRail
          edition={PIPELINE.edition}
          focus={focus}
          linkedLoggerKinds={linkedLoggerKinds}
          catalogGeneration={catalogGeneration}
          sinkAddBlocked={sinkAddBlocked}
          sinkAddBlockedReason={FANOUT_ADD_HINT}
          onAddSink={(item) => {
            if (!item) return;
            // DOWNLOAD ≠ USE. An advertised (not-loaded) sink can't be added
            // until its package is installed. Clicking it opens the
            // Load/Download dialog — which ONLY installs (advertised →
            // loaded). It does NOT add the sink to the pipeline; that's a
            // second click after it's loaded. See project_sink_catalog_model.
            if (item.installed === false) {
              setNugetTarget(item);
              return;
            }
            // Single-sink cap without Fan-Out — same rule the server enforces.
            // Block the add and surface how to lift the cap (matches the
            // drag-to-add guard in onDropSink).
            if (sinkAddBlocked) {
              pushToast(FANOUT_ADD_HINT, "warn");
              return;
            }
            // Click-to-add (USE): synthesize a local sink entry. A newly-added
            // sink starts at runState "test" — configurable, NOT emitting —
            // until the operator explicitly sets it live (which hot-swaps it
            // in). See project_sink_catalog_model.
            const synthId = item.id.toLowerCase() + "-" + Date.now();
            const synthName = item.name.toLowerCase().replace(/\s+/g, "-");
            const synth = {
              id: synthId, name: synthName,
              kind: "sink", sinkKind: item.name,
              icon: item.icon || "http",
              tier: item.tier || "Community",
              runState: "test", testMode: false,
              domain: item.domain || "general",
              customised: false,
              summary: item.sub || "",
              perSecond: 0,
              registered: item.installed !== false,
              fields: [],
            };
            setSinks((arr) => [...arr, synth]);
            markDirty("sink:" + synthId);
            markDirty("chain");
            // LOCAL operation only. Server call happens on Publish.
            pushToast(`${item.name} added · in TEST · set it live when ready`, "ok");
          }}
          onAddLogger={onAddLogger}
          onDragLogger={onDragLogger}
          onDragSink={onDragSink}
          forceCollapsed={
            !selection &&
            collapsedKeys.has("lane:sinks") &&
            collapsedKeys.has("lane:chain") &&
            collapsedKeys.has("lane:kernel") &&
            collapsedKeys.has("lane:strategy")
          }
        />
        <PipelineFlow
          selection={selection}
          expandedSteps={expandedSteps}
          onSelect={handleSelect}
          onToggleStep={toggleStep}
          showCompiledOut={tweaks.showCompiledOut}
          direction={tweaks.direction}
          chainSteps={chainSteps}
          sinks={sinks}
          drag={drag}
          onChainDragStart={onChainDragStart}
          onChainDragEnd={onChainDragEnd}
          onDropAtIndex={onDropAtIndex}
          onDropSink={onDropSink}
          onLaneFocus={focusLane}
          onRemoveStep={onRemoveStep}
          isCollapsed={isCollapsed}
          toggleCollapsed={toggleCollapsed}
          onExpandAll={onExpandAll}
          onShrinkAll={onShrinkAll}
          onUnregisteredSink={onUnregisteredSink}
          onRemoveSink={onRemoveSink}
          onSinkTestMode={onSinkTestMode}
          onSinkViewOutput={onSinkViewOutput}
          onSinkRunState={onSinkRunState}
          onPublishSink={onPublishSink}
          pendingKeys={pendingKeys}
          onReset={onReset}
          onLoadJson={onLoadJson}
          onPublish={onPublish}
          isDirty={dirty}
          strategy={strategy}
          onStrategyChange={onStrategyChange}
        />
        <DetailPanel
          selection={selection}
          sampling={!!sampling}
          onToggleSampling={(src) => setSampling(sampling ? null : src)}
          onSinkRunState={onSinkRunState}
          onSinkTestMode={onSinkTestMode}
          onSinkViewOutput={onSinkViewOutput}
          onSinkEdited={onSinkEdited}
          onPublishSink={onPublishSink}
          pendingKeys={pendingKeys}
          onRemoveSink={onRemoveSink}
          chainSteps={chainSteps}
          sinks={sinks}
        />
        {sampling && <SampleDrawer source={sourceLabel}
                                    sink={sampling?.startsWith("sink:") ? sinks.find((s) => s.id === sampling.slice(5)) : null}
                                    onClose={() => setSampling(null)} />}
        {nugetTarget && (
          <NugetDialog target={nugetTarget} onClose={closeNuget} onInstall={installPackage} />
        )}
        {fanOutRemoveWarn && (
          <FanOutRemoveDialog
            step={fanOutRemoveWarn}
            sinks={sinks}
            onCancel={() => setFanOutRemoveWarn(null)}
            onConfirm={(step) => { setFanOutRemoveWarn(null); commitRemoveStep(step); }}
          />
        )}
        <ToastStack toasts={toasts} />
      </div>

      <TweaksPanel title="Tweaks">
        <TweakSection label="Flow" />
        <TweakRadio label="Reading order" value={tweaks.direction}
                    options={[{ value: "bottom-up", label: "↑ bottom-up" },
                              { value: "top-down",  label: "↓ top-down"  }]}
                    onChange={(v) => setTweak("direction", v)} />
        <TweakSection label="Theme" />
        <TweakRadio label="Mode" value={tweaks.theme}
                    options={["dark", "light"]}
                    onChange={(v) => setTweak("theme", v)} />
        <TweakSection label="Density" />
        <TweakRadio label="Spacing" value={tweaks.density}
                    options={["compact", "regular", "loose"]}
                    onChange={(v) => setTweak("density", v)} />
        <TweakSection label="Sections" />
        <TweakToggle label="Show compiled-out section" value={tweaks.showCompiledOut}
                     onChange={(v) => setTweak("showCompiledOut", v)} />
      </TweaksPanel>
    </div>
  );
}

ReactDOM.createRoot(document.getElementById("root")).render(<App />);
