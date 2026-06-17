// toolbar.jsx — top chrome: brand, two file slots, diff summary, controls.

const TbIcon = {
  swap: (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5"
         strokeLinecap="round" strokeLinejoin="round">
      <path d="M3 5h9m0 0-2.5-2.5M12 5l-2.5 2.5" />
      <path d="M13 11H4m0 0 2.5 2.5M4 11l2.5-2.5" />
    </svg>
  ),
  close: (
    <svg viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="1.6"
         strokeLinecap="round"><path d="m3 3 6 6M9 3l-6 6" /></svg>
  ),
  prev: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.6"
         strokeLinecap="round" strokeLinejoin="round">
      <path d="m9 3-4 4 4 4" />
    </svg>
  ),
  next: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.6"
         strokeLinecap="round" strokeLinejoin="round">
      <path d="m5 3 4 4-4 4" />
    </svg>
  ),
  download: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.5"
         strokeLinecap="round" strokeLinejoin="round">
      <path d="M7 2v7m0 0L4.5 6.5M7 9l2.5-2.5" />
      <path d="M2.5 11h9" />
    </svg>
  ),
  home: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.5"
         strokeLinecap="round" strokeLinejoin="round">
      <path d="M2 7 7 3l5 4v5a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1Z" />
      <path d="M6 12V9h2v3" />
    </svg>
  ),
  font: (
    <svg viewBox="0 0 12 12" fill="currentColor">
      <path d="M3.5 9.5 5.5 3h1l2 6.5h-1l-.5-1.7h-2l-.5 1.7zM6 4.4 5.2 7h1.6Z"/>
    </svg>
  ),
  density: (
    <svg viewBox="0 0 14 14" fill="none" stroke="currentColor" strokeWidth="1.4"
         strokeLinecap="round">
      <path d="M2 3.5h10M2 7h10M2 10.5h10" />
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
};

const FONT_OPTIONS = [
  "IBM Plex Mono", "JetBrains Mono", "Fira Code", "Geist Mono", "ui-monospace",
];
const DENSITY_OPTIONS = [
  { v: "compact", label: "Compact" },
  { v: "regular", label: "Regular" },
  { v: "loose",   label: "Loose" },
];

function FileSlot({ side, name, lineCount, onPick, onClose }) {
  if (!name) {
    return (
      <button className={"cmp-slot empty " + side} onClick={onPick}>
        <span className="plus">+</span>
        <span style={{ fontSize: 11.5 }}>
          {side === "a" ? "Open file…" : "Compare with…"}
        </span>
      </button>
    );
  }
  return (
    <div className={"cmp-slot " + side} title={name}>
      <span className="lbl">{side.toUpperCase()}</span>
      <span className="name">{name}</span>
      {lineCount != null && (
        <span className="meta">{lineCount.toLocaleString()}</span>
      )}
      <button className="x" onClick={onClose} aria-label="Close file" title="Close">
        {TbIcon.close}
      </button>
    </div>
  );
}

function DiffSummary({ summary }) {
  if (!summary) return null;
  return (
    <span className="cmp-summary" title="Diff summary across both files">
      <span className="seg match"><span className="gly" /><b>{summary.match.toLocaleString()}</b>match</span>
      <span className="seg chg"><span className="gly" /><b>{summary.changed}</b>changed</span>
      <span className="seg tag"><span className="gly" /><b>{summary.tagDiff}</b>tags</span>
      <span className="seg rem"><span className="gly" /><b>{summary.aOnly}</b>A only</span>
      <span className="seg add"><span className="gly" /><b>{summary.bOnly}</b>B only</span>
    </span>
  );
}

function DiffUnitPicker({ value, onChange }) {
  const opts = [
    { v: "line",  label: "Line" },
    { v: "event", label: "Event" },
    { v: "tag",   label: "Tag" },
  ];
  return (
    <span className="cmp-seg" title="Diff comparison unit">
      {opts.map((o) => (
        <button key={o.v}
                className={value === o.v ? "on" : ""}
                onClick={() => onChange(o.v)}>
          {o.label}
        </button>
      ))}
    </span>
  );
}

function Toolbar({
  nameA, nameB, fileA, fileB,
  onPickA, onPickB, onCloseA, onCloseB,
  summary, diffUnit, setDiffUnit,
  onSwap, onPrevDiff, onNextDiff,
  onHome,
  hasAny,
  tenantId, pipelineId,
  rowFont, setRowFont, rowFontSize, setRowFontSize,
  density, setDensity,
  theme, setTheme,
}) {
  return (
    <div className="cmp-toolbar">
      <div className="cmp-brand">
        <span className="dot" />
        Logfile Comparer
        {tenantId && (
          <span className="ctx-badge"
                title={`Pinia scope: ${tenantId}.${pipelineId}`}>
            <span className="ctx-tenant">{tenantId}</span>
            <span className="ctx-dot">·</span>
            <span className="ctx-pipeline">{pipelineId}</span>
          </span>
        )}
      </div>

      <button className="pill icon-only" onClick={onHome} title="Home / new session">
        {TbIcon.home}
      </button>

      <div className="sep" />

      <FileSlot side="a" name={nameA} lineCount={fileA?.length} onPick={onPickA} onClose={onCloseA} />
      {(nameA || nameB) && (
        <>
          <span className="cmp-vs">vs</span>
          <FileSlot side="b" name={nameB} lineCount={fileB?.length} onPick={onPickB} onClose={onCloseB} />
          {nameA && nameB && (
            <button className="pill icon-only" onClick={onSwap}
                    title="Swap A and B">
              {TbIcon.swap}
            </button>
          )}
        </>
      )}

      {summary && (
        <>
          <div className="sep" />
          <DiffSummary summary={summary} />
        </>
      )}

      <div className="grow" />

      {summary && (
        <>
          <DiffUnitPicker value={diffUnit} onChange={setDiffUnit} />
          <button className="pill icon-only" onClick={onPrevDiff} title="Previous difference (⌥↑)">
            {TbIcon.prev}
          </button>
          <button className="pill icon-only" onClick={onNextDiff} title="Next difference (⌥↓)">
            {TbIcon.next}
          </button>
          <div className="sep" />
        </>
      )}

      {/* Display controls — promoted out of Tweaks per design feedback so the
          density / font / size / theme knobs are always one click away. */}
      <span className="ico" style={{ color: "var(--fg-3)", display: "inline-flex" }}>{TbIcon.density}</span>
      <span className="cmp-seg" title="Row density">
        {DENSITY_OPTIONS.map((o) => (
          <button key={o.v}
                  className={density === o.v ? "on" : ""}
                  onClick={() => setDensity(o.v)}
                  title={o.label}>
            {o.label[0]}
          </button>
        ))}
      </span>

      <span className="ico" style={{ color: "var(--fg-3)", display: "inline-flex" }}>{TbIcon.font}</span>
      <select className="pill"
              value={rowFont}
              style={{ fontFamily: `"${rowFont}", monospace`, appearance: "none", paddingRight: 22,
                       backgroundImage: "url(\"data:image/svg+xml;utf8,<svg xmlns='http://www.w3.org/2000/svg' width='8' height='5' viewBox='0 0 8 5'><path fill='%23999' d='M0 0h8L4 5z'/></svg>\")",
                       backgroundRepeat: "no-repeat", backgroundPosition: "right 8px center" }}
              onChange={(e) => setRowFont(e.target.value)}
              title="Row font family">
        {FONT_OPTIONS.map((f) => (
          <option key={f} value={f} style={{ fontFamily: `"${f}", monospace` }}>{f}</option>
        ))}
      </select>

      <div className="pill stepper" title="Row font size"
           style={{ display: "inline-flex", padding: 0 }}>
        <button onClick={() => setRowFontSize(Math.max(9, rowFontSize - 1))}
                aria-label="Smaller">−</button>
        <span className="val">{rowFontSize}px</span>
        <button onClick={() => setRowFontSize(Math.min(22, rowFontSize + 1))}
                aria-label="Larger">+</button>
      </div>

      <button className="pill icon-only"
              onClick={() => setTheme(theme === "dark" ? "light" : "dark")}
              title={theme === "dark" ? "Switch to light mode" : "Switch to dark mode"}>
        {theme === "dark" ? TbIcon.sun : TbIcon.moon}
      </button>

      {summary && (
        <>
          <div className="sep" />
          <button className="pill" title="Export diff report (.txt)">
            {TbIcon.download}
            <span>Export</span>
          </button>
        </>
      )}
    </div>
  );
}

window.Toolbar = Toolbar;
