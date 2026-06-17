// style-dialog.jsx — modal for editing the visual style of any tagged item
// (level / category / enricher). Edits foreground, background, and the four
// text decorations (bold, italic, underline, strike-through) with a live
// sample at the top so the user can see what they'll get.

const PALETTE = [
  "#E84C5C", "#F08A4B", "#E8C547", "#A4D158", "#5FD1A1", "#5BB6F4", "#7B8CF4", "#B58CE8",
  "#D871A8", "#6B6F76", "#9AA0A8", "#4A9D7E", "#D85F5F", "#C39B3E", "#3B8AC9", "#8A6FB8",
];
const BG_PALETTE = [
  "", // transparent
  "#2A1518", "#2A2418", "#1F2A18", "#182A22", "#182328", "#1E1F2D", "#2A1E2C", "#2A1A24",
];

// Computes a CSS style object for a tagged item — used by the dialog preview
// and by the live feed when an item is "active". Centralised so both
// surfaces stay identical.
function styleFromItem(item) {
  if (!item) return null;
  const decos = [];
  if (item.underline) decos.push("underline");
  if (item.strike) decos.push("line-through");
  return {
    color: item.color,
    background: item.bg && item.bg !== "transparent" ? item.bg : "transparent",
    fontWeight: item.bold ? 700 : 500,
    fontStyle: item.italic ? "italic" : "normal",
    textDecoration: decos.length ? decos.join(" ") : "none",
  };
}

function DecoButton({ active, onClick, title, label, style }) {
  return (
    <button type="button"
            className={"deco-btn" + (active ? " on" : "")}
            title={title}
            onClick={onClick}
            style={style}>
      {label}
    </button>
  );
}

function StyleDialog({ item, label, onClose, onSave }) {
  const [draft, setDraft] = React.useState({
    color: item.color || "#888",
    bg: item.bg || "",
    bold: !!item.bold,
    italic: !!item.italic,
    underline: !!item.underline,
    strike: !!item.strike,
  });
  React.useEffect(() => {
    const onKey = (e) => { if (e.key === "Escape") onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const patch = (p) => setDraft((d) => ({ ...d, ...p }));
  const preview = styleFromItem(draft);

  return (
    <div className="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="modal">
        <h3>{label || `Style — ${item.name}`}</h3>
        <div className="body">
          <div className="preview" style={{ background: "var(--bg-0)" }}>
            <span className="preview-sample" style={{
              ...preview,
              padding: "4px 10px",
              borderRadius: 4,
              fontFamily: "var(--mono)",
              fontSize: 13,
            }}>{item.name}</span>
            <div style={{ marginLeft: "auto", fontFamily: "var(--mono)",
                          fontSize: 10.5, color: "var(--fg-3)", textAlign: "right" }}>
              <div>fg {draft.color.toUpperCase()}</div>
              <div>bg {draft.bg ? draft.bg.toUpperCase() : "—"}</div>
            </div>
          </div>

          <div className="dlg-section">
            <div className="dlg-section-label">Foreground</div>
            <div className="swatches">
              {PALETTE.map((c) => (
                <div key={c}
                     className={"sw-pick" + (c.toLowerCase() === draft.color.toLowerCase() ? " on" : "")}
                     style={{ background: c }} onClick={() => patch({ color: c })} />
              ))}
            </div>
            <div className="row">
              <input type="text" value={draft.color}
                     onChange={(e) => patch({ color: e.target.value })} spellCheck={false} />
              <input type="color" value={/^#[0-9a-f]{6}$/i.test(draft.color) ? draft.color : "#888888"}
                     onChange={(e) => patch({ color: e.target.value })}
                     className="native-color" />
            </div>
          </div>

          <div className="dlg-section">
            <div className="dlg-section-label">Background</div>
            <div className="swatches">
              {BG_PALETTE.map((c, i) => (
                <div key={i}
                     className={"sw-pick" + ((c || "") === (draft.bg || "") ? " on" : "")
                                + (c === "" ? " sw-clear" : "")}
                     style={{ background: c || "transparent" }}
                     title={c === "" ? "Transparent" : c}
                     onClick={() => patch({ bg: c })} />
              ))}
            </div>
            <div className="row">
              <input type="text" value={draft.bg}
                     placeholder="transparent"
                     onChange={(e) => patch({ bg: e.target.value })} spellCheck={false} />
              <input type="color" value={/^#[0-9a-f]{6}$/i.test(draft.bg) ? draft.bg : "#1a1a1a"}
                     onChange={(e) => patch({ bg: e.target.value })}
                     className="native-color" />
            </div>
          </div>

          <div className="dlg-section">
            <div className="dlg-section-label">Decoration</div>
            <div className="deco-row">
              <DecoButton active={draft.bold} onClick={() => patch({ bold: !draft.bold })}
                          title="Bold" label="B" style={{ fontWeight: 700 }} />
              <DecoButton active={draft.italic} onClick={() => patch({ italic: !draft.italic })}
                          title="Italic" label="I" style={{ fontStyle: "italic", fontFamily: "serif" }} />
              <DecoButton active={draft.underline} onClick={() => patch({ underline: !draft.underline })}
                          title="Underline" label="U" style={{ textDecoration: "underline" }} />
              <DecoButton active={draft.strike} onClick={() => patch({ strike: !draft.strike })}
                          title="Strike-through" label="S" style={{ textDecoration: "line-through" }} />
            </div>
          </div>
        </div>
        <div className="actions">
          <button onClick={onClose}>Cancel</button>
          <button className="primary" onClick={() => onSave(draft)}>Save</button>
        </div>
      </div>
    </div>
  );
}

window.StyleDialog = StyleDialog;
window.styleFromItem = styleFromItem;
