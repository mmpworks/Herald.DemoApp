// tagged-panel.jsx — generic items panel for Categories and Enrichers.
// No numbers, just names. Click a name to toggle the "active" flag (which
// turns on the colour replacement in the live feed). Edit button opens
// StyleDialog. Sort control cycles unsorted / A-Z / Z-A. Search box appears
// when the list overflows (or has a value) — same rule as the levels panel.

const SortIcon = ({ dir }) => (
  <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5"
       strokeLinecap="round" strokeLinejoin="round">
    {/* base triangle: original order indicator */}
    {dir === "none" && (
      <>
        <path d="M5 4h6" /><path d="M5 8h4" /><path d="M5 12h2" />
      </>
    )}
    {dir === "asc" && (
      <>
        <path d="M5 4h6" /><path d="M5 8h4" /><path d="M5 12h2" />
        <path d="m11 10 2 2 2-2" /><path d="M13 5v7" />
      </>
    )}
    {dir === "desc" && (
      <>
        <path d="M5 4h2" /><path d="M5 8h4" /><path d="M5 12h6" />
        <path d="m11 7 2-2 2 2" /><path d="M13 5v7" />
      </>
    )}
  </svg>
);

const SearchIcon = (
  <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5">
    <circle cx="7" cy="7" r="4.5" /><path d="m10.5 10.5 3 3" strokeLinecap="round" />
  </svg>
);

const EditIcon = (
  <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5"
       strokeLinecap="round" strokeLinejoin="round">
    <path d="M11.5 2.5 13.5 4.5 5 13H3v-2L11.5 2.5Z" />
  </svg>
);

// Renders the inline-style preview of an item's name using the same
// styleFromItem helper the live feed uses, so what the user sees in the
// panel is exactly what they get in the messages.
function TaggedRow({ item, onToggleActive, onEdit }) {
  const previewStyle = window.styleFromItem(item);
  return (
    <div className={"tagged-row" + (item.active ? " active" : "")}
         style={{ "--c": item.color }}>
      <div className="tagged-toggle"
           role="checkbox"
           aria-checked={item.active}
           onClick={() => onToggleActive(item.id)}
           title={item.active
             ? `Stop colouring "${item.name}" in messages`
             : `Colour "${item.name}" in messages with this style`}>
        <span className="tagged-swatch" style={{ background: item.color }} />
        <span className="tagged-name" style={item.active ? previewStyle : null}>
          {item.name}
        </span>
      </div>
      <button className="tagged-edit"
              title="Edit colour & decoration"
              onClick={() => onEdit(item)}>
        {EditIcon}
      </button>
    </div>
  );
}

function TaggedPanel({ items, setItems, kind }) {
  // kind: "category" | "enricher" — used only for tooltip phrasing
  const [sort, setSort] = React.useState("none"); // none | asc | desc
  const [search, setSearch] = React.useState("");
  const [editing, setEditing] = React.useState(null);
  const listRef = React.useRef(null);
  const [overflowing, setOverflowing] = React.useState(false);

  React.useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    const check = () => setOverflowing(el.scrollHeight > el.clientHeight + 1);
    check();
    const ro = new ResizeObserver(check);
    ro.observe(el);
    return () => ro.disconnect();
  }, [items.length]);

  // Same rule as levels panel — search only if there's something to scroll
  // through or the user has already typed.
  const showSearch = search.length > 0 || overflowing;

  const filtered = React.useMemo(() => {
    const q = search.trim().toLowerCase();
    let out = q ? items.filter((it) => it.name.toLowerCase().includes(q)) : items.slice();
    if (sort === "asc")  out.sort((a, b) => a.name.localeCompare(b.name));
    if (sort === "desc") out.sort((a, b) => b.name.localeCompare(a.name));
    return out;
  }, [items, search, sort]);

  const cycleSort = () => setSort((s) => s === "none" ? "asc" : s === "asc" ? "desc" : "none");

  // 2026-05-23 (Tom): toggling active or saving a style fires the matching
  // server PATCH. We update local state optimistically (so the panel feels
  // instant), then send the request. A failure is swallowed silently for
  // now — the next hydration will reconcile. When the server starts
  // emitting LiveViewerConfigChangeBroadcaster envelopes through SSE,
  // we'll consume those to settle the optimistic update; until then the
  // local mutation IS the canonical view between hydrations.
  const tenantId = window.LiveViewerStore.tenantId;
  const pipelineId = window.LiveViewerStore.pipelineId;
  const onToggleActive = (id) => {
    let nextActive = false;
    setItems((prev) => prev.map((it) => {
      if (it.id !== id) return it;
      nextActive = !it.active;
      return { ...it, active: nextActive };
    }));
    const fire = kind === "category"
      ? window.LiveViewerApi.setCategoryActive
      : window.LiveViewerApi.setEnricherActive;
    fire.call(window.LiveViewerApi, tenantId, pipelineId, id, nextActive)
      .catch((err) => { console.warn("LiveViewerApi PATCH failed (tagged-panel)", err); });
  };
  const onSaveStyle = (style) => {
    setItems((prev) => prev.map((it) => it.id === editing.id ? { ...it, ...style } : it));
    const targetId = editing.id;
    const serverStyle = window.styleFromItemToServer({ ...editing, ...style });
    const fire = kind === "category"
      ? window.LiveViewerApi.setCategoryStyle
      : window.LiveViewerApi.setEnricherStyle;
    fire.call(window.LiveViewerApi, tenantId, pipelineId, targetId, serverStyle)
      .catch((err) => { console.warn("LiveViewerApi PATCH failed (tagged-panel)", err); });
    setEditing(null);
  };

  const activeCount = items.filter((i) => i.active).length;

  return (
    <>
      <div className="tagged-toolbar">
        {showSearch && (
          <div className="tagged-search">
            {SearchIcon}
            <input value={search}
                   placeholder={`Search ${kind}s`}
                   onChange={(e) => setSearch(e.target.value)} />
            {search && <button onClick={() => setSearch("")}>×</button>}
          </div>
        )}
        <button className={"tagged-sort" + (sort !== "none" ? " on" : "")}
                onClick={cycleSort}
                title={`Sort: ${sort === "none" ? "original order" : sort === "asc" ? "A → Z" : "Z → A"}`}>
          <SortIcon dir={sort} />
        </button>
      </div>
      <div ref={listRef} className="tagged-list">
        {filtered.map((it) => (
          <TaggedRow key={it.id} item={it}
                     onToggleActive={onToggleActive}
                     onEdit={setEditing} />
        ))}
        {filtered.length === 0 && (
          <div className="tagged-empty">No {kind}s match “{search}”.</div>
        )}
      </div>
      <div className="tagged-foot">
        <span>{activeCount} of {items.length} active</span>
        {activeCount > 0 && (
          <button onClick={() => setItems((p) => p.map((it) => ({ ...it, active: false })))}>
            Clear all
          </button>
        )}
      </div>
      {editing && (
        <window.StyleDialog
          item={editing}
          label={`Style — ${editing.name}`}
          onClose={() => setEditing(null)}
          onSave={onSaveStyle}
        />
      )}
    </>
  );
}

window.TaggedPanel = TaggedPanel;
