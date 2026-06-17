// banding-dialog.jsx — modal for configuring log feed banding.
//
// Banding visually groups rows by row-count or wall-clock time. The
// dialog lets the operator set a count + unit (lines, seconds, minutes,
// hours, days, weeks) or turn banding off entirely. Inside the dialog
// we use a vertical radio list (per spec) rather than a dropdown so
// every choice is visible at a glance.
//
// Banding round-trips as the existing { kind, value, label } shape so
// callers don't have to change. `bandingFromForm()` is the only place
// that does the unit → ms maths.

const BANDING_UNITS = [
  { id: "lines",   label: "Lines",   ms: null },
  { id: "seconds", label: "Seconds", ms: 1000 },
  { id: "minutes", label: "Minutes", ms: 60 * 1000 },
  { id: "hours",   label: "Hours",   ms: 60 * 60 * 1000 },
  { id: "days",    label: "Days",    ms: 24 * 60 * 60 * 1000 },
  { id: "weeks",   label: "Weeks",   ms: 7 * 24 * 60 * 60 * 1000 },
];

// Convert {unit, count, off} → the banding object the feed consumes.
function bandingFromForm(unit, count, off) {
  if (off || !count || count < 1) {
    return { kind: "none", value: 0, label: "Off" };
  }
  const u = BANDING_UNITS.find((x) => x.id === unit) || BANDING_UNITS[0];
  if (u.id === "lines") {
    return { kind: "lines", value: count, label: `Every ${count} line${count === 1 ? "" : "s"}` };
  }
  const ms = count * u.ms;
  const noun = u.label.toLowerCase();
  const stripped = count === 1 ? noun.replace(/s$/, "") : noun;
  return { kind: "time", value: ms, label: `${count} ${stripped}` };
}

// Reverse — derive {unit, count, off} from an existing banding so the
// dialog opens with the current values pre-selected.
function formFromBanding(banding) {
  if (!banding || banding.kind === "none") {
    return { unit: "lines", count: 25, off: true };
  }
  if (banding.kind === "lines") {
    return { unit: "lines", count: banding.value || 25, off: false };
  }
  // Pick the largest unit that divides evenly so a 60_000 ms band reads
  // as "1 Minute", not "60000 milliseconds".
  const ms = banding.value || 0;
  for (let i = BANDING_UNITS.length - 1; i >= 0; i--) {
    const u = BANDING_UNITS[i];
    if (u.ms && ms % u.ms === 0) {
      return { unit: u.id, count: ms / u.ms, off: false };
    }
  }
  return { unit: "seconds", count: Math.max(1, Math.round(ms / 1000)), off: false };
}

function BandingDialog({ banding, onApply, onClose }) {
  const initial = React.useMemo(() => formFromBanding(banding), [banding]);
  const [unit, setUnit] = React.useState(initial.unit);
  const [count, setCount] = React.useState(initial.count);
  const [off, setOff] = React.useState(initial.off);

  // Esc to close
  React.useEffect(() => {
    const onKey = (e) => { if (e.key === "Escape") onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const preview = bandingFromForm(unit, count, off);

  const apply = () => {
    onApply(preview);
    onClose();
  };

  return (
    <div className="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="modal" style={{ width: 380 }}>
        <h3>Banding</h3>
        <div className="body">
          <p className="dlg-hint">Group log rows by count or by wall-clock interval. Banded rows alternate with a subtle tint so segments are scannable.</p>

          <label className="banding-off">
            <input type="checkbox" checked={off}
                   onChange={(e) => setOff(e.target.checked)} />
            <span>Turn banding off</span>
          </label>

          <div className={"banding-form" + (off ? " disabled" : "")}>
            <div className="banding-count">
              <label htmlFor="band-count">Every</label>
              <input id="band-count" type="number" min="1" max="9999"
                     value={count}
                     disabled={off}
                     onChange={(e) => {
                       const n = parseInt(e.target.value, 10);
                       if (Number.isFinite(n) && n > 0) setCount(n);
                       else if (e.target.value === "") setCount(1);
                     }} />
            </div>
            <div className="banding-units">
              {BANDING_UNITS.map((u) => (
                <label key={u.id} className={"banding-unit-row" + (unit === u.id ? " on" : "")}>
                  <input type="radio" name="band-unit"
                         disabled={off}
                         checked={unit === u.id}
                         onChange={() => setUnit(u.id)} />
                  <span>{u.label}</span>
                </label>
              ))}
            </div>
          </div>

          <div className="banding-preview">
            <span className="banding-preview-label">Result</span>
            <span className="banding-preview-value">{preview.label}</span>
          </div>
        </div>
        <div className="actions">
          <button onClick={onClose}>Cancel</button>
          <button className="primary" onClick={apply}>Apply</button>
        </div>
      </div>
    </div>
  );
}

window.BandingDialog = BandingDialog;
