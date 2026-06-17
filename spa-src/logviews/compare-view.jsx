// compare-view.jsx — the dual-pane diff view + single-file viewer.

function formatTime(t) {
  const d = new Date(t);
  const pad = (n, w = 2) => String(n).padStart(w, "0");
  return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`;
}

const LVL_BY_NAME = {};
for (const l of window.LogData.LEVELS) LVL_BY_NAME[l.name] = l;
const CAT_BY_NAME = {};
for (const c of window.LogData.CATEGORIES) CAT_BY_NAME[c.name] = c;

// Render message parts (mixed strings + tagged segments).
function MessageParts({ parts }) {
  if (!parts) return null;
  return parts.map((p, i) => {
    if (typeof p === "string") return <span key={i}>{p}</span>;
    if (p.kind === "category") {
      const c = CAT_BY_NAME[p.name];
      return (
        <span key={i} className="msg-tok tok-cat" style={{ "--tok-c": c?.color || "#888" }}>
          {p.text}
        </span>
      );
    }
    if (p.kind === "enricher") {
      return <span key={i} className="msg-tok tok-enr">{p.text}</span>;
    }
    return <span key={i}>{p.text || ""}</span>;
  });
}

// Inline word-diff: render the message of one side highlighted against
// the other side's. Used in "changed" rows.
function MessageDiff({ partsA, partsB, side }) {
  const a = (partsA || []).map((p) => typeof p === "string" ? p : p.text).join("");
  const b = (partsB || []).map((p) => typeof p === "string" ? p : p.text).join("");
  const { a: aDiff, b: bDiff } = window.DiffEngine.wordDiff(a, b);
  const segments = side === "a" ? aDiff : bDiff;
  return segments.map((s, i) => {
    if (s.op === "=") return <span key={i}>{s.str}</span>;
    if (s.op === "+") return <span key={i} className="w-add">{s.str}</span>;
    if (s.op === "-") return <span key={i} className="w-rem">{s.str}</span>;
    return <span key={i}>{s.str}</span>;
  });
}

// One log row. `pairKind` is the diff kind of the surrounding pair.
function LogRow({ log, pairKind, otherParts, side, hovered, onHover, rowIdx }) {
  if (!log) {
    return (
      <div className="cmp-row k-empty"
           onMouseEnter={() => onHover && onHover(rowIdx)}>
        <div className="cell ln" />
        <div className="cell ts" />
        <div className="cell" />
        <div className="cell msg" />
      </div>
    );
  }
  const lm = LVL_BY_NAME[log.level];
  const c = lm?.color || "#888";
  const cls = "cmp-row k-" + pairKind + (hovered ? " hovered" : "");
  // For "changed" pairs we show inline word-diff in the message cell so the
  // user can see the actual differing tokens without scrolling.
  const showWordDiff = pairKind === "changed" && otherParts;
  return (
    <div className={cls} style={{ "--c": c }}
         onMouseEnter={() => onHover && onHover(rowIdx)}>
      <div className="cell ln">{String(log.line).padStart(6, "0")}</div>
      <div className="cell ts">{formatTime(log.t)}</div>
      <div className="cell">
        <span className="lvl">
          <span className="swatch" />
          <span className="name">{log.level}</span>
        </span>
      </div>
      <div className="cell msg" title={log.msg}>
        {showWordDiff
          ? <MessageDiff partsA={side === "a" ? log.parts : otherParts}
                         partsB={side === "b" ? log.parts : otherParts}
                         side={side} />
          : <MessageParts parts={log.parts} />}
      </div>
    </div>
  );
}

// ── Single-file mode (no diff) ─────────────────────────────────────────
function SingleView({ fileA, nameA }) {
  return (
    <div className="cmp-body single">
      <div className="pane-hd a">
        <span className="pip" />
        <span className="name">{nameA}</span>
        <span className="scope">· {fileA.length.toLocaleString()} lines</span>
      </div>
      <div className="pane a">
        {fileA.map((log) => (
          <LogRow key={`a-${log.line}`} log={log} pairKind="match" side="a" />
        ))}
      </div>
    </div>
  );
}

// ── Dual-pane compare ──────────────────────────────────────────────────
function CompareView({ fileA, fileB, nameA, nameB, pairs, syncScroll,
                       showOnlyDiffs, t }) {
  const aRef = React.useRef(null);
  const bRef = React.useRef(null);
  const gRef = React.useRef(null);
  const [hoveredIdx, setHoveredIdx] = React.useState(null);

  // Filter pairs when "show only diffs" is on. We KEEP the empty-slot rows
  // for diff rows so left/right stay aligned, but drop pure matches.
  const visiblePairs = React.useMemo(() => {
    if (!showOnlyDiffs) return pairs;
    return pairs.filter((p) => p.kind !== "match");
  }, [pairs, showOnlyDiffs]);

  // Synchronized scroll. Use a ref-flag to avoid feedback loops between
  // panes firing each other's onScroll.
  const lockRef = React.useRef(false);
  const onScroll = (which) => (e) => {
    if (!syncScroll) return;
    if (lockRef.current) { lockRef.current = false; return; }
    const src = e.currentTarget;
    const top = src.scrollTop;
    const setOn = (target) => {
      if (!target || target === src) return;
      lockRef.current = true;
      target.scrollTop = top;
    };
    if (which !== "a") setOn(aRef.current);
    if (which !== "b") setOn(bRef.current);
    if (which !== "g") setOn(gRef.current);
  };

  // Minimap derived from full (unfiltered) pairs.
  const minimapTicks = React.useMemo(() => {
    const N = pairs.length || 1;
    return pairs.map((p, i) => {
      if (p.kind === "match") return null;
      return { top: (i / N) * 100, kind: p.kind };
    }).filter(Boolean);
  }, [pairs]);

  return (
    <div className="cmp-body dual">
      <div className="pane-hd a">
        <span className="pip" />
        <span className="name">{nameA}</span>
        <span className="scope">· {fileA.length.toLocaleString()} lines</span>
      </div>
      <div className="gutter-hd" />
      <div className="pane-hd b">
        <span className="pip" />
        <span className="name">{nameB}</span>
        <span className="scope">· {fileB.length.toLocaleString()} lines</span>
      </div>

      <div ref={aRef} className="pane a" onScroll={onScroll("a")}>
        {showOnlyDiffs && (
          <div className="diff-only-banner">
            <span>SHOWING DIFFERENCES ONLY · {visiblePairs.length} rows</span>
          </div>
        )}
        {visiblePairs.map((p, i) => {
          const log = p.a || null;
          const otherParts = p.b?.parts || null;
          return (
            <LogRow key={`a-${i}`} log={log} pairKind={p.kind}
                    otherParts={otherParts} side="a"
                    rowIdx={i}
                    hovered={hoveredIdx === i}
                    onHover={setHoveredIdx} />
          );
        })}
      </div>

      <div ref={gRef} className="gutter" onScroll={onScroll("g")}>
        {showOnlyDiffs && (
          <div style={{ height: 33 }} />  /* spacer to match banner height */
        )}
        {visiblePairs.map((p, i) => (
          <div key={i}
               className={"glyph-row k-" + p.kind + (hoveredIdx === i ? " hovered" : "")}
               onMouseEnter={() => setHoveredIdx(i)}>
            <span className="glyph">{glyphFor(p.kind)}</span>
          </div>
        ))}
      </div>

      <div ref={bRef} className="pane b" onScroll={onScroll("b")}>
        {showOnlyDiffs && (
          <div className="diff-only-banner">
            <span>SHOWING DIFFERENCES ONLY · {visiblePairs.length} rows</span>
          </div>
        )}
        {visiblePairs.map((p, i) => {
          const log = p.b || null;
          const otherParts = p.a?.parts || null;
          return (
            <LogRow key={`b-${i}`} log={log} pairKind={p.kind}
                    otherParts={otherParts} side="b"
                    rowIdx={i}
                    hovered={hoveredIdx === i}
                    onHover={setHoveredIdx} />
          );
        })}
      </div>
    </div>
  );
}

function glyphFor(kind) {
  switch (kind) {
    case "match":    return "·";
    case "changed":  return "≈";
    case "tag-diff": return "◐";
    case "a-only":   return "−";
    case "b-only":   return "+";
    default:         return "·";
  }
}

window.SingleView = SingleView;
window.CompareView = CompareView;
