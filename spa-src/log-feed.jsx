// log-feed.jsx — the feed table: collapsible columns, banding, pause/resume,
// spreadsheet-style range selection.

// Mirror of api-client's no-severity sentinel. The JSX modules load as
// separate scripts onto window (no imports), so we read the shared value with
// a literal fallback in case load order ever puts this file first.
const NO_LEVEL_DISPLAY = (typeof window !== "undefined" && window.NO_LEVEL_DISPLAY) || "(no level)";

const COLUMNS = [
  { key: "ln",       label: "Line",     badge: "#",            defaultWidth: 72,  collapsedWidth: 22 },
  { key: "ts",       label: "Time",     badge: "hh:mm:ss.SSS", defaultWidth: 124, collapsedWidth: 22 },
  { key: "category", label: "Category", badge: "tag",          defaultWidth: 110, collapsedWidth: 22 },
  { key: "focus1",   label: "Focus 1",  badge: "tag",          defaultWidth: 110, collapsedWidth: 22 },
  { key: "focus2",   label: "Focus 2",  badge: "tag",          defaultWidth: 110, collapsedWidth: 22 },
  { key: "level",    label: "Level",    badge: "type",         defaultWidth: 140, collapsedWidth: 22 },
  { key: "msg",      label: "Message",  badge: "",             defaultWidth: 0,   collapsedWidth: 22 },
];

// Banding period values in ms (or special "lines:N")
function bandKeyFor(log, banding, lineIdxOffset) {
  if (banding.kind === "lines") {
    const n = banding.value;
    if (!n) return 0;
    return Math.floor((log.id - 1) / n);
  }
  if (banding.kind === "time") {
    const ms = banding.value;
    if (!ms) return 0;
    return Math.floor(log.t / ms);
  }
  return 0;
}

function formatTime(t) {
  const d = new Date(t);
  const pad = (n, w = 2) => String(n).padStart(w, "0");
  return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`;
}

const Caret = (
  <svg className="caret" viewBox="0 0 8 8" fill="currentColor"><path d="M1 3h6L4 7z" /></svg>
);

// Vertical 3-dot grip rendered into every column header cell. Mousedown
// on the grip starts a horizontal drag-reorder; mousedown anywhere else
// in the cell falls through to the click-to-collapse handler.
const ColumnGrip = (
  <span className="col-grip" aria-hidden="true" title="Drag to reorder column">
    <span /><span /><span />
  </span>
);

function FeedHeader({ columns, collapsed, onToggleCollapse, focusedCols,
                     onReorderStart, dragKey, dropX }) {
  return (
    <div className={"feed-hdr" + (dragKey ? " is-reordering" : "")}>
      {columns.map((c) => {
        const isCollapsed = collapsed[c.key];
        const isFocusOn = (c.key === "focus1" && focusedCols.focus1)
                      || (c.key === "focus2" && focusedCols.focus2);
        const isDragging = dragKey === c.key;
        // Message column carries the body text and has no useful collapsed
        // state — skip the caret + click-to-collapse for it. Drag-reorder
        // still works through the grip.
        const collapsible = c.key !== "msg";
        return (
          <div key={c.key}
               className={"cell"
                          + (isCollapsed ? " collapsed" : "")
                          + (isFocusOn ? " focus-on" : "")
                          + (isDragging ? " dragging" : "")
                          + (!collapsible ? " not-collapsible" : "")}
               data-col-key={c.key}
               onClick={(e) => {
                 if (!collapsible) return;
                 if (e.defaultPrevented) return;
                 onToggleCollapse(c.key);
               }}
               title={collapsible
                 ? `${c.label} — drag handle to reorder · click to ${isCollapsed ? "expand" : "collapse"}`
                 : `${c.label} — drag handle to reorder`}>
            <button type="button"
                    className="col-drag-handle"
                    aria-label={`Drag handle for ${c.label} column`}
                    onClick={(e) => { e.stopPropagation(); e.preventDefault(); }}
                    onMouseDown={(e) => {
                      e.stopPropagation();
                      e.preventDefault();
                      onReorderStart(e, c.key);
                    }}>
              {ColumnGrip}
            </button>
            {collapsible && Caret}
            <span className="label">
              {c.label}
              {c.badge && !isCollapsed && <span className="badge">  {c.badge}</span>}
            </span>
          </div>
        );
      })}
      {dragKey && dropX != null && (
        <div className="col-drop-line" style={{ left: dropX }} />
      )}
    </div>
  );
}

function levelMeta(name, levels) {
  return levels.find((l) => l.name === name);
}

// Right-click context menu used in the feed body during pause mode. Anchors
// to the click position and clamps to the viewport so it never spills off
// the right/bottom edges. Items can be separators ({sep:true}), disabled,
// and carry an optional keyboard-shortcut hint on the right.
function ContextMenu({ x, y, items, onClose }) {
  const ref = React.useRef(null);
  const [pos, setPos] = React.useState({ left: x, top: y });
  React.useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const r = el.getBoundingClientRect();
    let left = x, top = y;
    if (left + r.width + 8 > window.innerWidth)  left = window.innerWidth - r.width - 8;
    if (top  + r.height + 8 > window.innerHeight) top  = window.innerHeight - r.height - 8;
    setPos({ left, top });
  }, [x, y]);
  return (
    <div ref={ref} className="ctx-menu" style={{ left: pos.left, top: pos.top }}
         onMouseDown={(e) => e.stopPropagation()}>
      {items.map((it, i) => it.sep
        ? <div key={i} className="ctx-sep" />
        : (
          <button key={i} className="ctx-item" disabled={!!it.disabled}
                  onClick={() => { if (!it.disabled) { it.onClick(); onClose(); } }}>
            <span className="ctx-label">{it.label}</span>
            {it.shortcut && <span className="ctx-shortcut">{it.shortcut}</span>}
          </button>
        )
      )}
    </div>
  );
}

// Renders a log message from its `parts` array. Each part is either a
// plain string or a {kind: "enricher"|"category", name, text} token. If the
// matching item in the panel is "active", the token gets that item's style
// (fg/bg + bold/italic/underline/strike). Otherwise it renders as plain
// text in the row's normal color.
function MessageParts({ parts, enrichersByName, categoriesByName, levelStyle }) {
  if (!parts) return null;
  return parts.map((p, i) => {
    if (typeof p === "string") return <span key={i}>{p}</span>;
    if (p.kind === "enricher") {
      const it = enrichersByName[p.name];
      const style = it && it.active ? window.styleFromItem(it) : null;
      return (
        <span key={i}
              className={"msg-tok" + (style ? " styled" : "")}
              style={style || undefined}
              title={`${p.name} = ${p.text}`}>
          {p.text}
        </span>
      );
    }
    if (p.kind === "category") {
      const it = categoriesByName[p.name];
      const style = it && it.active ? window.styleFromItem(it) : null;
      return (
        <span key={i}
              className={"msg-tok" + (style ? " styled" : "")}
              style={style || undefined}
              title={`category: ${p.name}`}>
          {p.text}
        </span>
      );
    }
    return <span key={i}>{p.text || ""}</span>;
  });
}

// Per-row enricher TAIL REGION. Renders AFTER the message text. Each
// [key, value] in `enricherFields` (the SSE `enrichers{}` object, keys
// already snake-cased) is looked up in `enrichersByName`. We only show a
// segment when that enricher exists AND is active — toggling an enricher
// off in the panel hides its tail token immediately. The value (and a thin
// key label) takes the enricher's persisted chrome colour via the same
// styleFromItem helper levels/categories use, so the tail tint always
// matches the panel and survives a host restart (it comes from the
// server's .style.color, never a hardcoded palette). Separators are muted
// so the tail stays visually subordinate to the message.
function MessageEnrichers({ enricherFields, enrichersByName }) {
  if (!enricherFields) return null;
  const segments = [];
  for (const key in enricherFields) {
    if (!Object.prototype.hasOwnProperty.call(enricherFields, key)) continue;
    const it = enrichersByName[key];
    if (!it || !it.active) continue; // skip inactive or unknown enrichers
    segments.push({ key, value: String(enricherFields[key]), style: window.styleFromItem(it) });
  }
  if (segments.length === 0) return null;
  return (
    <span className="msg-enrichers" aria-label="active enrichers">
      {segments.map((seg) => (
        <span key={seg.key} className="enr-tok" title={`${seg.key} = ${seg.value}`}>
          <span className="enr-sep" aria-hidden="true">·</span>
          <span className="enr-key" style={seg.style || undefined}>{seg.key}</span>
          <span className="enr-val" style={seg.style || undefined}>{seg.value}</span>
        </span>
      ))}
    </span>
  );
}

function FeedRow({
  log, lineIndex, columns, collapsed, levelsByName, banded, bandEdge,
  isSelected, onMouseDown, onMouseEnter, focusedTagFor, isFocused, dim,
  categoriesByName, enrichersByName,
}) {
  const lm = levelsByName[log.level];
  const c = lm?.color || "#888";
  const levelStyle = lm ? window.styleFromItem(lm) : null;
  const cat = categoriesByName[log.category];
  const catColor = cat?.color || "#666";
  return (
    <div className={"feed-row"
                    + (banded ? " banded" : "")
                    + (bandEdge ? " band-edge" : "")
                    + (isSelected ? " selected" : "")
                    + (isFocused ? " is-focused" : "")
                    + (dim ? " dim" : "")}
         style={{ "--c": c }}
         onMouseDown={(e) => onMouseDown(e, lineIndex)}
         onMouseEnter={(e) => onMouseEnter(e, lineIndex)}>
      {columns.map((col) => {
        // columns is pre-filtered to visible-only by the parent. Any
        // entry here that IS collapsed renders a narrow placeholder cell
        // (matches the header gutter) so rows stay aligned with the
        // grid template.
        if (collapsed[col.key]) return <div key={col.key} className="cell collapsed" />;
        if (col.key === "ln")    return <div key={col.key} className="cell ln">{String(log.id).padStart(6, "0")}</div>;
        if (col.key === "ts")    return <div key={col.key} className="cell ts">{formatTime(log.t)}</div>;
        if (col.key === "category") {
          // Category lane mirrors Focus 1/2 — only shows a chip when this
          // row's category is "active" in the Categories panel. Otherwise
          // blank, so the column stays quiet until you pick something.
          const c = categoriesByName[log.category];
          return (
            <div key={col.key} className="cell focuscell">
              {c && c.active && (
                <span className="tag" style={{ "--c": c.color }}>{log.category}</span>
              )}
            </div>
          );
        }
        if (col.key === "focus1") {
          const tag = focusedTagFor("focus1", log);
          return (
            <div key={col.key} className="cell focuscell">
              {tag && <span className="tag" style={{ "--c": tag.color }}>{tag.label}</span>}
            </div>
          );
        }
        if (col.key === "focus2") {
          const tag = focusedTagFor("focus2", log);
          return (
            <div key={col.key} className="cell focuscell">
              {tag && <span className="tag" style={{ "--c": tag.color }}>{tag.label}</span>}
            </div>
          );
        }
        if (col.key === "level") {
          // The Level cell honours level decorations (bold/italic/etc).
          // A "(no level)" anomaly has no level metadata — render it muted
          // and explicit rather than dressing it up as a real level.
          const isAnomaly = log.level === NO_LEVEL_DISPLAY;
          return (
            <div key={col.key} className="cell">
              <span className="lvl">
                <span className={"name" + (isAnomaly ? " lvl-anomaly" : "")}
                      style={isAnomaly ? undefined : (levelStyle || undefined)}>
                  {log.level}
                </span>
                {/* Demo watermark (Wave-3 piece 3). Renders only when the event
                    was stamped by the Pro LicenseModeEnricher (log.demo). In a
                    paid build the flag is always false, so this is invisible. */}
                {log.demo && (
                  <span className="lvl-demo" title="DEMO — event tagged by a demo license">DEMO</span>
                )}
              </span>
            </div>
          );
        }
        // Message cell — render parts so enrichers/categories can colorize
        // INLINE (template tokens), then the enricher TAIL region after the
        // message (the SSE enrichers{} fields, tinted by panel chrome).
        return (
          <div key={col.key} className="cell msg" title={log.msg}>
            <MessageParts parts={log.parts}
                          enrichersByName={enrichersByName}
                          categoriesByName={categoriesByName} />
            <MessageEnrichers enricherFields={log.enricherFields}
                              enrichersByName={enrichersByName} />
          </div>
        );
      })}
    </div>
  );
}

function LogFeed({
  logs, levels,
  categories, enrichers,
  paused, onTogglePause,
  banding,
  minLevel, flightRecorder, frEnabled,
  onSelectionChange,
}) {
  // Column collapse — persisted per tenant.pipeline so an operator's
  // layout survives reload. First-open behaviour: any column that has
  // NO active data backing it (no level with focus1, no level with
  // focus2, no category marked active) starts collapsed; the operator
  // pops it open if they want it visible.
  // Two orthogonal states for each column — keep them separate so the
  // gear dialog (visible/hidden) and the in-feed caret (collapsed/open)
  // don't fight each other:
  //
  //   hidden[key]    → column is gone entirely from the grid. Edited
  //                    only from the Settings dialog's Column Visibility
  //                    section. Authoritative.
  //   collapsed[key] → column is in the grid but shrunk to a narrow
  //                    `collapsedWidth` gutter. Toggled from the column
  //                    header caret. Reflects the operator's per-screen
  //                    layout preference; survives reload.
  //
  // First-open behaviour: focus1 / focus2 / category start hidden when
  // nothing's driving them yet, so the feed reads quiet on first open.
  // The auto-effect below promotes hidden→visible when the operator
  // activates one, and collapses-open→collapsed when the last driver
  // turns off (without flipping hidden).
  const initialHidden = React.useMemo(() => ({
    ln: false, ts: false, msg: false, level: false,
    category: !categories.some((c) => c.active),
    focus1:   !levels.some((l) => l.focus1),
    focus2:   !levels.some((l) => l.focus2),
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }), []);
  const [hidden, setHidden] = useStoreScalar("feedHiddenCols", initialHidden);
  const [collapsed, setCollapsed] = useStoreScalar(
    "feedCollapsedCols",
    () => ({ ln: false, ts: false, msg: false, level: false, category: false, focus1: false, focus2: false })
  );
  const toggleCol = (key) => setCollapsed((prev) => ({ ...prev, [key]: !prev[key] }));

  // Column order — operator drags a header's grip handle to reorder
  // columns. Persisted via the store so the layout survives reload. We
  // store keys, then re-derive the full column metadata array on every
  // render so additions/removals to COLUMNS still work and the grid
  // template stays in sync.
  const defaultColumnOrder = React.useMemo(() => COLUMNS.map((c) => c.key), []);
  const [columnOrder, setColumnOrder] = useStoreScalar("feedColumnOrder", () => defaultColumnOrder);
  const orderedColumns = React.useMemo(() => {
    const byKey = Object.fromEntries(COLUMNS.map((c) => [c.key, c]));
    // Honour the stored order, drop any keys that no longer exist, append
    // any newly-defined columns at the end so a fresh column isn't hidden.
    const out = [];
    const seen = new Set();
    for (const k of columnOrder) {
      if (byKey[k]) { out.push(byKey[k]); seen.add(k); }
    }
    for (const c of COLUMNS) if (!seen.has(c.key)) out.push(c);
    return out;
  }, [columnOrder]);

  // Visible columns — a column is in the grid as long as its `hidden`
  // flag is false. Hidden columns are filtered out entirely; collapsed
  // ones stay in the grid (as narrow gutters, see gridTemplate below).
  const visibleColumns = React.useMemo(
    () => orderedColumns.filter((c) => !hidden[c.key]),
    [orderedColumns, hidden]
  );

  // ── Column drag-reorder ──────────────────────────────────────────────
  // Mirrors panel-stack's pattern: track dragKey + dropIdx in state for
  // the visual feedback, keep them in refs so the mouseup handler reads
  // fresh values when committing the new order.
  const [dragKey, setDragKey] = React.useState(null);
  const [dropX, setDropX] = React.useState(null);
  const dragKeyRef = React.useRef(null);
  const dropIdxRef = React.useRef(null);
  const headerElRef = React.useRef(null);
  const onColumnReorderStart = React.useCallback((e, key) => {
    const fromIdx = orderedColumns.findIndex((c) => c.key === key);
    if (fromIdx === -1) return;
    dragKeyRef.current = key;
    dropIdxRef.current = fromIdx;
    setDragKey(key);
    setDropX(null);
    const move = (ev) => {
      const root = headerElRef.current;
      if (!root) return;
      const headerEl = root.querySelector(".feed-hdr");
      if (!headerEl) return;
      const headerRect = headerEl.getBoundingClientRect();
      // Probe live cells; skip the dragged one so it doesn't count as
      // its own drop target.
      const cells = Array.from(headerEl.querySelectorAll(".cell"));
      let target = cells.length;
      let edgeX = headerRect.right;
      for (let i = 0; i < cells.length; i++) {
        if (cells[i].getAttribute("data-col-key") === key) continue;
        const r = cells[i].getBoundingClientRect();
        if (ev.clientX < r.left + r.width / 2) {
          target = i;
          edgeX = r.left;
          break;
        }
      }
      dropIdxRef.current = target;
      // Only show the drop indicator if it would actually move the
      // column — keeps the UI quiet when the user wiggles in place.
      const from = orderedColumns.findIndex((c) => c.key === key);
      if (target === from || target === from + 1) {
        setDropX(null);
      } else {
        setDropX(edgeX - headerRect.left - 1);
      }
    };
    const up = () => {
      window.removeEventListener("mousemove", move);
      window.removeEventListener("mouseup", up);
      const k = dragKeyRef.current;
      const target = dropIdxRef.current;
      if (k != null && target != null) {
        const from = orderedColumns.findIndex((c) => c.key === k);
        if (from !== -1 && from !== target && target !== from + 1) {
          const nextKeys = orderedColumns.map((c) => c.key);
          const [moved] = nextKeys.splice(from, 1);
          const insertAt = target > from ? target - 1 : target;
          nextKeys.splice(Math.max(0, Math.min(nextKeys.length, insertAt)), 0, moved);
          setColumnOrder(nextKeys);
        }
      }
      dragKeyRef.current = null;
      dropIdxRef.current = null;
      setDragKey(null);
      setDropX(null);
    };
    window.addEventListener("mousemove", move);
    window.addEventListener("mouseup", up);
  }, [orderedColumns, setColumnOrder]);

  // Focused cols = any level with focus1/focus2 toggled on
  const focusedCols = React.useMemo(() => ({
    focus1: levels.some((l) => l.focus1),
    focus2: levels.some((l) => l.focus2),
  }), [levels]);
  const focusActive = focusedCols.focus1 || focusedCols.focus2;
  // A level is "focused" if it has either focus1 or focus2 toggled. When any
  // focus is active, only focused rows show full content.
  const focusedLevelIds = React.useMemo(() => {
    const s = new Set();
    for (const l of levels) if (l.focus1 || l.focus2) s.add(l.name);
    return s;
  }, [levels]);

  // Reactive column auto-toggle — keep the visible/hidden + collapsed
  // state honest against the data behind each column:
  //
  //   • If a focus1 / focus2 / category activates AND the column is
  //     currently hidden, reveal it (hidden → false). The action's
  //     visible effect needs the column on screen.
  //   • If a focus1 / focus2 / category activates AND the column is
  //     visible but collapsed, expand it so the chip actually shows.
  //   • If the last driver for a column turns off AND the column is
  //     visible, collapse it (collapsed → true). We deliberately do NOT
  //     hide it — hiding is the operator's explicit choice via the
  //     gear dialog; auto-collapsing keeps the column reachable for a
  //     quick re-expand from the header caret.
  React.useEffect(() => {
    const hasFocus1 = levels.some((l) => l.focus1);
    const hasFocus2 = levels.some((l) => l.focus2);
    const hasCat    = categories.some((c) => c.active);
    setHidden((prev) => {
      const next = { ...prev };
      if (hasFocus1 && next.focus1) next.focus1 = false;
      if (hasFocus2 && next.focus2) next.focus2 = false;
      if (hasCat    && next.category) next.category = false;
      return next;
    });
    setCollapsed((prev) => {
      const next = { ...prev };
      // Active drivers → ensure the column is fully open.
      if (hasFocus1 && next.focus1) next.focus1 = false;
      if (hasFocus2 && next.focus2) next.focus2 = false;
      if (hasCat    && next.category) next.category = false;
      // No drivers → collapse so the column reads as "empty for now"
      // without claiming a full track of width.
      if (!hasFocus1 && !next.focus1) next.focus1 = true;
      if (!hasFocus2 && !next.focus2) next.focus2 = true;
      if (!hasCat    && !next.category) next.category = true;
      return next;
    });
  }, [levels, categories, setHidden, setCollapsed]);

  // Build CSS grid template — visible columns only. Collapsed columns
  // get the narrow `collapsedWidth` (22 px), open ones their default
  // width (or `1fr` for the message column).
  const gridTemplate = React.useMemo(() => {
    return visibleColumns.map((c) => {
      if (collapsed[c.key]) return `${c.collapsedWidth}px`;
      if (c.key === "msg") return "1fr"; // flex
      return `${c.defaultWidth}px`;
    }).join(" ");
  }, [collapsed, visibleColumns]);

  // Lookup tables for fast per-row style lookups
  const levelsByName = React.useMemo(() => {
    const o = {};
    for (const l of levels) o[l.name] = l;
    return o;
  }, [levels]);
  const categoriesByName = React.useMemo(() => {
    const o = {};
    for (const c of (categories || [])) o[c.name] = c;
    return o;
  }, [categories]);
  const enrichersByName = React.useMemo(() => {
    const o = {};
    for (const e of (enrichers || [])) o[e.name] = e;
    return o;
  }, [enrichers]);

  // Filter: visibility flag + min/flight-recorder window.
  // Rows at or below minLevel render full; minLevel < priority ≤ flightRecorder
  // render dimmed (the "flight recorder" zone — recorded but not loud).
  // When the FR toggle is off, the recorder bound collapses to minLevel so
  // only the primary stream shows.
  const filtered = React.useMemo(() => {
    const effectiveFR = frEnabled ? Math.max(minLevel, flightRecorder) : minLevel;
    return logs.filter((log) => {
      // A "(no level)" event is an explicit anomaly (a log that arrived
      // with no severity). It has no level metadata to window against, so
      // it bypasses the min/FR filter and always shows — surfacing it is
      // the point, not hiding it behind the priority gate.
      if (log.level === NO_LEVEL_DISPLAY) return true;
      const lm = levelsByName[log.level];
      if (!lm) return false;
      if (!lm.visible) return false;
      if (lm.priority > effectiveFR) return false;
      return true;
    }).map((log) => {
      const lm = levelsByName[log.level];
      // No level metadata (the anomaly case) → never dimmed; render plain.
      return { ...log, _dim: !!lm && frEnabled && lm.priority > minLevel };
    });
  }, [logs, levelsByName, minLevel, flightRecorder, frEnabled]);

  // Tag emitter for focused columns
  const focusedTagFor = React.useCallback((which, log) => {
    const lm = levelsByName[log.level];
    if (!lm) return null;
    if (which === "focus1" && lm.focus1) return { label: lm.name, color: lm.color };
    if (which === "focus2" && lm.focus2) return { label: lm.name, color: lm.color };
    return null;
  }, [levelsByName]);

  // ── Auto-scroll in live mode ──────────────────────────────────────────
  const bodyRef = React.useRef(null);
  React.useEffect(() => {
    if (paused) return;
    const el = bodyRef.current;
    if (!el) return;
    el.scrollTop = el.scrollHeight;
  }, [filtered.length, paused]);

  // When entering pause, freeze scroll position visually at the bottom
  React.useEffect(() => {
    const el = bodyRef.current;
    if (!el) return;
    if (paused) {
      // Stay where we are
    } else {
      el.scrollTop = el.scrollHeight;
    }
  }, [paused]);

  // ── Spreadsheet-style selection ───────────────────────────────────────
  const [selStart, setSelStart] = React.useState(null);
  const [selEnd, setSelEnd] = React.useState(null);
  const draggingRef = React.useRef(false);
  const [toast, setToast] = React.useState(null);
  const [ctxMenu, setCtxMenu] = React.useState(null); // {x, y}

  // Clear selection when leaving pause
  React.useEffect(() => {
    if (!paused) { setSelStart(null); setSelEnd(null); setCtxMenu(null); }
  }, [paused]);

  const onRowMouseDown = (e, idx) => {
    if (!paused) return;
    // Right-click on a row that's NOT inside the current selection moves the
    // selection to that row, then defers to onContextMenu to open the menu.
    // (Right-click on a selected row keeps the existing range.)
    if (e.button === 2) {
      const inside = selStart != null && selEnd != null
        && idx >= Math.min(selStart, selEnd) && idx <= Math.max(selStart, selEnd);
      if (!inside) { setSelStart(idx); setSelEnd(idx); }
      return;
    }
    e.preventDefault();
    draggingRef.current = true;
    if (e.shiftKey && selStart != null) {
      setSelEnd(idx);
    } else {
      setSelStart(idx);
      setSelEnd(idx);
    }
    const up = () => {
      draggingRef.current = false;
      window.removeEventListener("mouseup", up);
    };
    window.addEventListener("mouseup", up);
  };
  const onRowMouseEnter = (e, idx) => {
    if (!paused) return;
    if (!draggingRef.current) return;
    setSelEnd(idx);
  };

  const selRange = React.useMemo(() => {
    if (selStart == null || selEnd == null) return null;
    return [Math.min(selStart, selEnd), Math.max(selStart, selEnd)];
  }, [selStart, selEnd]);

  // Build TSV from the current selection. Pulled out so it can be invoked
  // from the keyboard shortcut, the context menu, AND the toolbar icon.
  const copySelection = React.useCallback(() => {
    if (!selRange) return false;
    const [a, b] = selRange;
    const lines = filtered.slice(a, b + 1).map((log) => [
      String(log.id).padStart(6, "0"),
      formatTime(log.t),
      log.category || "",
      log.level,
      log.msg,
    ].join("\t")).join("\n");
    try {
      navigator.clipboard.writeText(lines);
      setToast(`Copied ${b - a + 1} line${b - a > 0 ? "s" : ""}`);
      setTimeout(() => setToast(null), 1400);
      return true;
    } catch (err) {
      // Some sandboxes disallow clipboard writes — surface that explicitly.
      setToast("Clipboard blocked in this sandbox");
      setTimeout(() => setToast(null), 1800);
      return false;
    }
  }, [selRange, filtered]);

  // Notify the parent when the selection state or copy callback changes so
  // the toolbar can render its clipboard icon at the right moment.
  React.useEffect(() => {
    if (!onSelectionChange) return;
    const count = selRange ? selRange[1] - selRange[0] + 1 : 0;
    onSelectionChange(count, copySelection);
  }, [selRange, copySelection, onSelectionChange]);

  // Keyboard: ⌘/Ctrl+C copies, Esc clears.
  React.useEffect(() => {
    if (!paused) return;
    const onKey = (e) => {
      if ((e.metaKey || e.ctrlKey) && (e.key === "c" || e.key === "C")) {
        if (selRange) copySelection();
      }
      if (e.key === "Escape") {
        setSelStart(null); setSelEnd(null); setCtxMenu(null);
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [paused, selRange, copySelection]);

  // Context menu on right-click anywhere in the feed body (paused only).
  const onContextMenu = (e) => {
    if (!paused) return;
    e.preventDefault();
    setCtxMenu({ x: e.clientX, y: e.clientY });
  };
  React.useEffect(() => {
    if (!ctxMenu) return;
    const dismiss = (ev) => {
      // Don't dismiss on clicks inside the menu itself
      if (ev.target && ev.target.closest && ev.target.closest(".ctx-menu")) return;
      setCtxMenu(null);
    };
    window.addEventListener("mousedown", dismiss);
    return () => window.removeEventListener("mousedown", dismiss);
  }, [ctxMenu]);

  // Banding precompute — bandKey per visible row
  const bandKeys = React.useMemo(() => {
    if (banding.kind === "none") return filtered.map(() => 0);
    return filtered.map((log) => bandKeyFor(log, banding));
  }, [filtered, banding]);

  // Only render the last N rows for perf when not paused
  const RENDER_CAP = 800;
  const renderStart = paused ? 0 : Math.max(0, filtered.length - RENDER_CAP);
  const visible = filtered.slice(renderStart);

  return (
    <div className="feed">
      <div ref={headerElRef} style={{ "--cols": gridTemplate }}>
        <FeedHeader columns={visibleColumns} collapsed={collapsed}
                    onToggleCollapse={toggleCol} focusedCols={focusedCols}
                    onReorderStart={onColumnReorderStart}
                    dragKey={dragKey} dropX={dropX} />
      </div>
      <div ref={bodyRef} className={"feed-body" + (paused ? " paused" : "")}
           style={{ "--cols": gridTemplate }}
           onContextMenu={onContextMenu}>
        {visible.map((log, i) => {
          const realIdx = renderStart + i;
          const banded = banding.kind !== "none" && (bandKeys[realIdx] % 2 === 1);
          const prev = realIdx > 0 ? bandKeys[realIdx - 1] : null;
          const bandEdge = banding.kind !== "none" && prev != null && prev !== bandKeys[realIdx];
          const isSelected = selRange && realIdx >= selRange[0] && realIdx <= selRange[1];
          return (
            <FeedRow
              key={log.id}
              log={log}
              lineIndex={realIdx}
              columns={visibleColumns}
              collapsed={collapsed}
              levelsByName={levelsByName}
              categoriesByName={categoriesByName}
              enrichersByName={enrichersByName}
              banded={banded}
              bandEdge={bandEdge}
              isSelected={isSelected}
              onMouseDown={onRowMouseDown}
              onMouseEnter={onRowMouseEnter}
              focusedTagFor={focusedTagFor}
              isFocused={focusedLevelIds.has(log.level)}
              dim={log._dim}
            />
          );
        })}

        {!paused && (
          <div className="feed-overlay" onClick={onTogglePause} title="Pause to inspect">
            <span className="pulse" />
            <span>Streaming · {filtered.length.toLocaleString()} entries</span>
          </div>
        )}
        {paused && selRange && (
          <div className="feed-overlay" style={{ bottom: 12 }}>
            <span>{selRange[1] - selRange[0] + 1} selected · ⌘C / Ctrl+C to copy</span>
          </div>
        )}
      </div>
      {toast && <div className="toast">{toast}</div>}
      {ctxMenu && (
        <ContextMenu
          x={ctxMenu.x} y={ctxMenu.y}
          onClose={() => setCtxMenu(null)}
          items={[
            {
              label: selRange
                ? `Copy ${selRange[1] - selRange[0] + 1} line${selRange[1] > selRange[0] ? "s" : ""}`
                : "Copy",
              shortcut: "⌘C",
              disabled: !selRange,
              onClick: copySelection,
            },
            {
              label: "Clear selection",
              disabled: !selRange,
              onClick: () => { setSelStart(null); setSelEnd(null); },
            },
            { sep: true },
            {
              label: "Resume streaming",
              shortcut: "Space",
              onClick: onTogglePause,
            },
          ]}
        />
      )}
    </div>
  );
}

window.LogFeed = LogFeed;
window.LogFeedColumns = COLUMNS;
