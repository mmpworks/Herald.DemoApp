// panel-stack.jsx — vertical stack of named panels with:
//   • drag-to-reorder by title bar
//   • drag-to-resize via horizontal gutters between adjacent panels
// Panels are described by an `order` array of ids and a `flex` map storing
// each panel's flex-grow value. The stack owns no styling beyond the
// chrome — bodies render whatever component the caller drops in.

function PanelStackPanel({ id, title, children, isDragging, dragDy, onReorderStart, collapsed, onToggleCollapsed }) {
  return (
    <section className={"ps-panel" + (isDragging ? " ps-panel-dragging" : "") + (collapsed ? " ps-panel-collapsed" : "")}
             data-panel-id={id}>
      <header className="ps-hd">
        {/* Drag handle owns the mousedown for reorder. We split it from the
            title bar so the chevron + title-text taps don't accidentally
            start a drag, and so the grip can be visibly the "grab here"
            affordance with its own grab cursor + hover state. */}
        <button type="button"
                className="ps-drag-handle"
                title="Drag to reorder"
                aria-label={`Drag handle for ${title}`}
                onMouseDown={(e) => onReorderStart(e, id)}>
          <span className="ps-grip" aria-hidden="true">
            <span /><span /><span />
            <span /><span /><span />
          </span>
        </button>
        <span className="ps-title">{title}</span>
        {/* Chevron is a button with its own click handler. stopPropagation
            on mousedown prevents the drag-handle handler from firing if the
            user clicks anywhere near it. */}
        <button type="button"
                className="ps-collapse"
                title={collapsed ? `Expand ${title}` : `Collapse ${title}`}
                aria-label={collapsed ? `Expand ${title}` : `Collapse ${title}`}
                aria-expanded={!collapsed}
                onMouseDown={(e) => e.stopPropagation()}
                onClick={(e) => { e.stopPropagation(); onToggleCollapsed(id); }}>
          <svg width="11" height="11" viewBox="0 0 16 16" fill="none" stroke="currentColor"
               strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"
               style={{ transform: collapsed ? "rotate(-90deg)" : "rotate(0deg)", transition: "transform 120ms" }}>
            <path d="m4 6 4 4 4-4" />
          </svg>
        </button>
      </header>
      {!collapsed && <div className="ps-body">{children}</div>}
    </section>
  );
}

function PanelStack({ order, setOrder, flex, setFlex, panels, collapsedSet, onToggleCollapsed }) {
  const stackRef = React.useRef(null);
  const [dragId, setDragId] = React.useState(null);
  const [dragDy, setDragDy] = React.useState(0);
  const [dropIdx, setDropIdx] = React.useState(null);

  // ── Resize ────────────────────────────────────────────────────────────
  // Gutter dragging transfers space between the FIRST expanded panel
  // above the gutter and the FIRST expanded panel below it. Collapsed
  // panels between them are fixed-height headers and don't participate.
  // The gutter is "live" as long as there's at least one expanded panel
  // on each side — matches VS Code / Photoshop / WebStorm: collapsed
  // sections just sit there while the expanded ones around them resize.
  const isPanelCollapsed = (id) => !!(collapsedSet && collapsedSet.has(id));
  const findExpandedAbove = (gutterIdx) => {
    for (let i = gutterIdx; i >= 0; i--) if (!isPanelCollapsed(order[i])) return i;
    return -1;
  };
  const findExpandedBelow = (gutterIdx) => {
    for (let i = gutterIdx + 1; i < order.length; i++) if (!isPanelCollapsed(order[i])) return i;
    return -1;
  };
  const onResizeStart = (e, gutterIdx) => {
    e.preventDefault();
    const aIdx = findExpandedAbove(gutterIdx);
    const bIdx = findExpandedBelow(gutterIdx);
    if (aIdx === -1 || bIdx === -1) return;
    const aId = order[aIdx];
    const bId = order[bIdx];

    const stack = stackRef.current;
    const aEl = stack.querySelector(`[data-panel-id="${aId}"]`);
    const bEl = stack.querySelector(`[data-panel-id="${bId}"]`);
    const aH0 = aEl.getBoundingClientRect().height;
    const bH0 = bEl.getBoundingClientRect().height;
    const sumH = aH0 + bH0;
    const sumFlex = (flex[aId] || 1) + (flex[bId] || 1);
    const minPx = 80; // matches CSS min-height — keeps a panel always grabbable
    const startY = e.clientY;

    const move = (ev) => {
      const dy = ev.clientY - startY;
      let aHnew = aH0 + dy;
      aHnew = Math.max(minPx, Math.min(sumH - minPx, aHnew));
      const bHnew = sumH - aHnew;
      // Convert back to flex units so the rest of the stack's flex layout
      // stays consistent.
      const aFlexNew = (aHnew / sumH) * sumFlex;
      const bFlexNew = (bHnew / sumH) * sumFlex;
      setFlex((prev) => ({ ...prev, [aId]: aFlexNew, [bId]: bFlexNew }));
    };
    const up = () => {
      window.removeEventListener("mousemove", move);
      window.removeEventListener("mouseup", up);
    };
    window.addEventListener("mousemove", move);
    window.addEventListener("mouseup", up);
  };

  // ── Reorder ──────────────────────────────────────────────────────────
  // Track pointer-Y delta and figure out the insertion index by comparing
  // the cursor against each panel's midline. Renders a drop indicator just
  // like the levels panel.
  // We mirror the dragId / dropIdx React state into refs so the mouseup
  // handler reads the LATEST values when the user releases — the
  // previous nested `setDropIdx((target) => setDragId((curId) => …))`
  // pattern was prone to firing setOrder with stale closure values, so
  // panels never actually reordered.
  const dragIdRef = React.useRef(null);
  const dropIdxRef = React.useRef(null);
  const onReorderStart = (e, id) => {
    e.preventDefault();
    const fromIdx = order.indexOf(id);
    dragIdRef.current = id;
    dropIdxRef.current = fromIdx;
    setDragId(id);
    setDropIdx(fromIdx);
    setDragDy(0);
    const startY = e.clientY;

    const move = (ev) => {
      setDragDy(ev.clientY - startY);
      const panels = Array.from(stackRef.current.querySelectorAll(".ps-panel"));
      let target = panels.length;
      for (let i = 0; i < panels.length; i++) {
        if (panels[i].getAttribute("data-panel-id") === id) continue;
        const r = panels[i].getBoundingClientRect();
        if (ev.clientY < r.top + r.height / 2) { target = i; break; }
      }
      dropIdxRef.current = target;
      setDropIdx(target);
    };
    const up = () => {
      window.removeEventListener("mousemove", move);
      window.removeEventListener("mouseup", up);
      const curId = dragIdRef.current;
      const target = dropIdxRef.current;
      if (curId != null && target != null) {
        const from = order.indexOf(curId);
        if (from !== -1 && from !== target) {
          const next = order.slice();
          const [moved] = next.splice(from, 1);
          const insertAt = target > from ? target - 1 : target;
          next.splice(Math.max(0, Math.min(next.length, insertAt)), 0, moved);
          setOrder(next);
        }
      }
      dragIdRef.current = null;
      dropIdxRef.current = null;
      setDragId(null);
      setDropIdx(null);
      setDragDy(0);
    };
    window.addEventListener("mousemove", move);
    window.addEventListener("mouseup", up);
  };

  return (
    <div ref={stackRef} className="panel-stack">
      {order.map((id, i) => {
        const def = panels[id];
        if (!def) return null;
        const isDragging = dragId === id;
        const isCollapsed = !!(collapsedSet && collapsedSet.has(id));
        // Collapsed panels don't take flex — they shrink to just the
        // header height. Gutter activity is determined per-gutter below
        // by looking at the nearest expanded panel on each side.
        // While dragging we transform the wrapper (not the inner panel),
        // because the wrapper carries the slot's position in the flex
        // layout — translating the inner panel still left it stacked
        // under its sibling wrappers' painted backgrounds. We also lift
        // the wrapper's z-index above the gutters and other slots so
        // the dragged card paints on top.
        const baseStyle = isCollapsed
          ? { flex: "0 0 auto", minHeight: 0 }
          : { flex: flex[id] || 1 };
        const wrapStyle = isDragging
          ? { ...baseStyle, transform: `translateY(${dragDy}px)`, zIndex: 10, position: "relative" }
          : baseStyle;
        return (
          <React.Fragment key={id}>
            {dragId && dropIdx === i && dropIdx !== order.indexOf(dragId) && (
              <div className="ps-drop-line" />
            )}
            <div className="ps-flex-wrap" style={wrapStyle}>
              <PanelStackPanel
                id={id} title={def.title}
                isDragging={isDragging}
                dragDy={isDragging ? dragDy : 0}
                onReorderStart={onReorderStart}
                collapsed={isCollapsed}
                onToggleCollapsed={onToggleCollapsed}
              >
                {def.content}
              </PanelStackPanel>
            </div>
            {i < order.length - 1 && (() => {
              // Gutter is live as long as there's an expanded panel on
              // each side — even if its immediate neighbours are
              // collapsed. The collapsed headers in between just stack.
              const live = findExpandedAbove(i) !== -1 && findExpandedBelow(i) !== -1;
              return (
                <div className={"ps-gutter" + (live ? "" : " ps-gutter-disabled")}
                     onMouseDown={(e) => { if (live) onResizeStart(e, i); }}
                     title={live
                       ? "Drag to resize"
                       : "Expand a lane on each side to resize"} />
              );
            })()}
          </React.Fragment>
        );
      })}
      {dragId && dropIdx === order.length && dropIdx !== order.indexOf(dragId) && (
        <div className="ps-drop-line" />
      )}
    </div>
  );
}

window.PanelStack = PanelStack;
