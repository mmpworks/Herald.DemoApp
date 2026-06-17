// empty-state.jsx — drop zone + recent sessions card.

const DropIcon = (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6"
       strokeLinecap="round" strokeLinejoin="round">
    <path d="M12 3v12" />
    <path d="m7 8 5-5 5 5" />
    <path d="M5 15v4a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2v-4" />
  </svg>
);

const FolderIcon = (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6"
       strokeLinecap="round" strokeLinejoin="round">
    <path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2Z" />
  </svg>
);

// Captured runs card — the runs the operator snapshotted in the Live Viewer.
// Two-slot staging: pick one run for A and one for B, then "Compare these two"
// loads both at once. This is the flight-recorder demo's compare entry point —
// stage the "perfect run" as A and the "bad run" as B, and the diff's b-only
// (+) rows are the recorder's recovered tail. We stage both before leaving the
// empty state so the operator lands straight in the dual pane.
function CapturedRunsCard({ runs, onLoadCaptured }) {
  const [pickA, setPickA] = React.useState(null);
  const [pickB, setPickB] = React.useState(null);
  if (!runs || runs.length === 0) return null;
  const canCompare = pickA && pickB && pickA !== pickB;
  const compare = () => {
    if (!canCompare) return;
    // Load A first, then B — loadCapturedRun honours the explicit slot.
    onLoadCaptured(pickA, "a");
    onLoadCaptured(pickB, "b");
  };
  return (
    <div className="cmp-recent cmp-captured">
      <div className="hd">
        <h2>Captured runs</h2>
        <span className="count">{runs.length} saved</span>
      </div>
      <div className="list">
        {runs.map((r) => {
          const isA = pickA === r.id;
          const isB = pickB === r.id;
          return (
            <div key={r.id} className={"item" + (isA || isB ? " staged" : "")}>
              <div className="info">
                <div className="files">
                  <span className="file">{r.name}</span>
                </div>
                <div className="meta">
                  <span>{r.lineCount.toLocaleString()} rows</span>
                </div>
              </div>
              <div className="cap-slots">
                <button type="button"
                        className={"cap-slot a" + (isA ? " on" : "")}
                        title="Use this run as A"
                        onClick={() => { setPickA(isA ? null : r.id); if (pickB === r.id) setPickB(null); }}>
                  A
                </button>
                <button type="button"
                        className={"cap-slot b" + (isB ? " on" : "")}
                        title="Use this run as B"
                        onClick={() => { setPickB(isB ? null : r.id); if (pickA === r.id) setPickA(null); }}>
                  B
                </button>
                <button type="button"
                        className="cap-single"
                        title="View this run on its own"
                        onClick={() => onLoadCaptured(r.id, "a")}>
                  View
                </button>
              </div>
            </div>
          );
        })}
      </div>
      <button type="button"
              className={"btn primary cap-compare" + (canCompare ? "" : " disabled")}
              disabled={!canCompare}
              onClick={compare}>
        Compare these two
      </button>
    </div>
  );
}

function EmptyState({ recent, onPickDemo, onLoadRecent, capturedRuns, onLoadCaptured }) {
  const [over, setOver] = React.useState(false);
  const sessions = recent && recent.length ? recent : window.LogData.RECENT_SESSIONS;
  const onDrop = (e) => {
    e.preventDefault();
    setOver(false);
    // For this prototype, any drop loads the demo dataset.
    onPickDemo("dropped.log");
  };
  return (
    <div className="cmp-empty">
      <div className={"cmp-drop" + (over ? " over" : "")}
           onDragEnter={(e) => { e.preventDefault(); setOver(true); }}
           onDragOver={(e)  => { e.preventDefault(); setOver(true); }}
           onDragLeave={()  => setOver(false)}
           onDrop={onDrop}>
        <div className="icon">{DropIcon}</div>
        <h1>Drop a log file to begin</h1>
        <p>
          View one file or drop a second to compare. Pairs by event signature,
          timestamp, or raw line — your call.
        </p>
        <div className="actions">
          <button className="btn primary" onClick={() => onPickDemo("prod-east-2026-05-18.log")}>
            Open file…
          </button>
          <button className="btn ghost" onClick={() => onPickDemo("demo-A.log", "demo-B.log")}>
            Try demo pair
          </button>
        </div>
        <div className="hint">.log · .txt · .json (one event per line) · up to 2 GB</div>
      </div>

      <div className="cmp-empty-col">
      <CapturedRunsCard runs={capturedRuns} onLoadCaptured={onLoadCaptured} />

      <div className="cmp-recent">
        <div className="hd">
          <h2>Recent sessions</h2>
          <span className="count">{sessions.length} saved</span>
        </div>
        <div className="list">
          {sessions.map((s) => (
            <div key={s.id} className="item" onClick={() => onLoadRecent(s)}>
              <div className="info">
                <div className="files">
                  <span style={{ color: "oklch(0.78 0.12 220)", fontWeight: 600 }}>A</span>
                  <span className="file">{s.a}</span>
                  {s.b && <>
                    <span className="vs">VS</span>
                    <span style={{ color: "oklch(0.78 0.12 30)", fontWeight: 600 }}>B</span>
                    <span className="file">{s.b}</span>
                  </>}
                </div>
                <div className="meta">
                  <span><b>{s.when}</b></span>
                  <span>·</span>
                  <span>{s.lines.toLocaleString()} lines</span>
                </div>
              </div>
              <span className={"diffs-pill"
                                + (s.b ? (typeof s.diffs === "number" && s.diffs > 0 ? " has-diffs" : "") : " solo")}>
                {s.b ? (typeof s.diffs === "number" ? `${s.diffs} diffs` : "compare") : "single"}
              </span>
            </div>
          ))}
        </div>
      </div>
      </div>
    </div>
  );
}

window.CapturedRunsCard = CapturedRunsCard;
window.EmptyState = EmptyState;
