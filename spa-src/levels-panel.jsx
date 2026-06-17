// levels-panel.jsx — body component for the Levels panel. Renders inside
// PanelStack, no outer chrome. Uses the shared StyleDialog for color +
// decoration editing.
//
// The level palette is DATA-DRIVEN. This panel renders whatever `levels`
// prop app.jsx hands it, and app.jsx builds that array from the server's
// LiveViewerState payload on every hydration (REPLACE not merge — see
// project_pinia_scope_rules.md). There is no hardcoded fallback palette
// here on purpose: a stale client constant is exactly how a non-seeded
// level could sneak onto the surface even when Herald.OSS seeds only the
// Serilog 6 (Fatal/Error/Warning/Information/Debug/Verbose). Before
// hydration completes app.jsx holds an empty array, so the panel renders
// empty rather than guessing.

const LvIcon = {
  search: (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5">
      <circle cx="7" cy="7" r="4.5" /><path d="m10.5 10.5 3 3" strokeLinecap="round" />
    </svg>
  ),
  eye: (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5">
      <path d="M1.5 8s2.5-4.5 6.5-4.5S14.5 8 14.5 8s-2.5 4.5-6.5 4.5S1.5 8 1.5 8Z" />
      <circle cx="8" cy="8" r="2" />
    </svg>
  ),
  eyeOff: (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round">
      <path d="M2 8s2.5-4.5 6.5-4.5c1.2 0 2.3.4 3.2.9M14 8s-.6 1.1-1.8 2.3M9.8 12.3c-.5.1-1 .2-1.6.2-4 0-6.5-4.5-6.5-4.5" />
      <path d="m2 2 12 12" /><circle cx="8" cy="8" r="2" />
    </svg>
  ),
  edit: (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      <path d="M11.5 2.5 13.5 4.5 5 13H3v-2L11.5 2.5Z" />
    </svg>
  ),
};

function LevelRow({
  level, index, mode, minLevel, flightRecorder, frEnabled,
  onSplitToggle, onSetMinLevel, onSetFlightRecorder, onSetBoth,
  onToggleVisible, onEditColor, onDragStart, isDragging, dragDy,
}) {
  if (mode === "set") {
    const isMin = level.priority === minLevel;
    const isFR = level.priority === flightRecorder;
    const frDisabled = level.priority < minLevel;
    const bodyStyle = isDragging
      ? { transform: `translateY(${dragDy}px)` }
      : undefined;

    return (
      <div className={"level set-mode"
                      + (isDragging ? " dragging" : "")
                      + (isMin ? " is-min" : "")}
           style={{ "--c": level.color }}>
        <div className={"lvl-num" + (frEnabled ? "" : " single")}>
          <span className="slash" />
          <span className="digit">{level.priority}</span>
          {frEnabled ? (
            <>
              <button className="half f1"
                      data-on={isMin ? "1" : "0"}
                      title={`Set ${level.name} as the minimum visible level`}
                      onClick={() => onSetMinLevel(level.priority)} />
              <button className="half f2"
                      data-on={isFR ? "1" : "0"}
                      data-disabled={frDisabled ? "1" : "0"}
                      title={frDisabled
                        ? `Flight recorder must be at or below the min (priority ≥ ${minLevel})`
                        : `Set ${level.name} as the flight recorder level`}
                      onClick={() => { if (!frDisabled) onSetFlightRecorder(level.priority); }} />
            </>
          ) : (
            <button className="full"
                    data-on={isMin ? "1" : "0"}
                    title={isMin
                      ? `Clear minimum level (currently ${level.name})`
                      : `Set ${level.name} as the minimum visible level`}
                    onClick={() => onSetMinLevel(isMin ? null : level.priority)} />
          )}
        </div>
        <div className="lvl-body" style={bodyStyle}>
          <div className="lvl-name clickable"
               title={`Set both min and recorder to ${level.name}`}
               onClick={() => onSetBoth(level.priority)}>
            <span className="nm">{level.name}</span>
          </div>
          <div className="lvl-acts">
            <button title="Edit style" onClick={() => onEditColor(level)}>{LvIcon.edit}</button>
            <div className="lvl-grip" title="Drag to reorder"
                 onMouseDown={(e) => onDragStart(e, index)} />
          </div>
        </div>
      </div>
    );
  }

  // VIEW mode
  const dimmedByThreshold = level.priority > minLevel;
  const isMin = level.priority === minLevel;
  return (
    <div className={"level"
                    + (level.visible ? "" : " hidden-from-view")
                    + (dimmedByThreshold ? " below-threshold" : "")
                    + (isMin ? " is-min" : "")}
         style={{ "--c": level.color }}>
      <div className="lvl-num">
        <span className="slash" />
        <span className="digit">{level.priority}</span>
        <button className="half f1"
                data-on={level.focus1 ? "1" : "0"}
                title={`Toggle Focus 1 highlight for ${level.name}`}
                onClick={() => onSplitToggle(level.id, "focus1")} />
        <button className="half f2"
                data-on={level.focus2 ? "1" : "0"}
                title={`Toggle Focus 2 highlight for ${level.name}`}
                onClick={() => onSplitToggle(level.id, "focus2")} />
      </div>
      <div className="lvl-body clickable"
           onClick={() => onToggleVisible(level.id)}
           title={level.visible ? `Hide ${level.name} from viewer` : `Show ${level.name} in viewer`}>
        <div className="lvl-name">
          <span className="nm">{level.name}</span>
        </div>
        <div className="lvl-acts">
          <button title="Edit style"
                  onClick={(e) => { e.stopPropagation(); onEditColor(level); }}>
            {LvIcon.edit}
          </button>
          <button title={level.visible ? "Hide from viewer" : "Show in viewer"}
                  className={level.visible ? "" : "eye-off"}
                  onClick={(e) => { e.stopPropagation(); onToggleVisible(level.id); }}>
            {level.visible ? LvIcon.eye : LvIcon.eyeOff}
          </button>
        </div>
      </div>
    </div>
  );
}

function LevelsPanel({
  levels, setLevels, mode, setMode,
  minLevel, setMinLevel, flightRecorder, setFlightRecorder,
  frEnabled,
  search, setSearch,
}) {
  const [editing, setEditing] = React.useState(null);
  const listRef = React.useRef(null);
  const [overflowing, setOverflowing] = React.useState(false);

  const maxPriority = levels.length;
  const handleSetMin = (p) => setMinLevel(p == null ? maxPriority : p);
  const handleSetBoth = (p) => { setMinLevel(p); setFlightRecorder(p); };

  // Drag state
  const [dragIdx, setDragIdx] = React.useState(null);
  const [dropIdx, setDropIdx] = React.useState(null);
  const [dragDy, setDragDy] = React.useState(0);

  React.useEffect(() => {
    const el = listRef.current;
    if (!el) return;
    const check = () => setOverflowing(el.scrollHeight > el.clientHeight + 1);
    check();
    const ro = new ResizeObserver(check);
    ro.observe(el);
    return () => ro.disconnect();
  }, [levels.length, mode]);

  const filtered = React.useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return levels;
    return levels.filter((l) => l.name.toLowerCase().includes(q));
  }, [levels, search]);

  const showSearch = search.length > 0 || overflowing;

  const onDragStart = (e, idx) => {
    e.preventDefault();
    setDragIdx(idx);
    setDropIdx(idx);
    setDragDy(0);
    const list = listRef.current;
    const startY = e.clientY;

    // Use refs (not state) for the LATEST drag/drop indexes so the mouseup
    // handler reads current values without nested-setState anti-pattern
    // (React 18 warns about side effects inside updater functions).
    const dragRef = { current: idx };
    const dropRef = { current: idx };
    let lastY = e.clientY;

    // Auto-scroll when the cursor is within SCROLL_EDGE px of the container's
    // top or bottom edge. Speed scales with proximity — fast at the edge,
    // slow when you've just entered the zone. Steve 2026-05-23: "if the drag
    // reaches the top of the viewable container, the list needs to scroll".
    const SCROLL_EDGE_PX = 40;
    const SCROLL_MAX_SPEED = 14;
    const SCROLL_TICK_MS = 16;
    let scrollTimer = null;

    const recomputeTarget = () => {
      const rows = Array.from(list.querySelectorAll(".level"));
      let target = rows.length;
      for (let i = 0; i < rows.length; i++) {
        const r = rows[i].getBoundingClientRect();
        if (lastY < r.top + r.height / 2) { target = i; break; }
      }
      dropRef.current = target;
      setDropIdx(target);
    };

    const stopScroll = () => {
      if (scrollTimer) { clearInterval(scrollTimer); scrollTimer = null; }
    };

    const startScroll = (direction, speed) => {
      stopScroll();
      scrollTimer = setInterval(() => {
        const before = list.scrollTop;
        list.scrollTop += direction * speed;
        // If the container can't scroll further (already at top/bottom), stop
        // burning ticks. Comparison after assignment because the browser
        // clamps scrollTop into [0, scrollHeight - clientHeight].
        if (list.scrollTop === before) { stopScroll(); return; }
        recomputeTarget();
      }, SCROLL_TICK_MS);
    };

    const move = (ev) => {
      lastY = ev.clientY;
      setDragDy(ev.clientY - startY);

      const listRect = list.getBoundingClientRect();
      const distFromTop = ev.clientY - listRect.top;
      const distFromBottom = listRect.bottom - ev.clientY;

      if (distFromTop < SCROLL_EDGE_PX && distFromTop >= 0) {
        const proximity = (SCROLL_EDGE_PX - distFromTop) / SCROLL_EDGE_PX;
        startScroll(-1, Math.max(2, Math.ceil(proximity * SCROLL_MAX_SPEED)));
      } else if (distFromBottom < SCROLL_EDGE_PX && distFromBottom >= 0) {
        const proximity = (SCROLL_EDGE_PX - distFromBottom) / SCROLL_EDGE_PX;
        startScroll(1, Math.max(2, Math.ceil(proximity * SCROLL_MAX_SPEED)));
      } else {
        stopScroll();
      }

      recomputeTarget();
    };

    const up = () => {
      stopScroll();
      window.removeEventListener("mousemove", move);
      window.removeEventListener("mouseup", up);

      // Read latest indexes from refs so we avoid the nested-setState
      // anti-pattern the React DevTools previously flagged.
      const curDrag = dragRef.current;
      const targetIdx = dropRef.current;
      setDragIdx(null);
      setDropIdx(null);
      setDragDy(0);

      if (curDrag != null && targetIdx != null && curDrag !== targetIdx) {
        // Steve 2026-05-23: min level (and FR) must follow the LEVEL ITEM
        // they point to, not the priority NUMBER. Three cases:
        //   1. Inject ABOVE min → the level currently at min shifts down
        //      one priority → minLevel++ so the cutoff still points there.
        //   2. Move a level FROM at-or-below min → the min item's
        //      priority may shift up → minLevel decreases.
        //   3. Move the MIN item itself → minLevel follows it to the new
        //      position (handled naturally by the by-id tracking).
        //
        // Snapshot the IDs at the current threshold positions, then re-bind
        // after the reorder. Use the closure-captured `levels` for the
        // snapshot — the drag window is short enough that the worst race
        // (one stale render) self-heals on the next hydration.
        const minLevelId = (minLevel >= 1 && minLevel <= levels.length)
          ? levels[minLevel - 1].id : null;
        const frId = (flightRecorder >= 1 && flightRecorder <= levels.length)
          ? levels[flightRecorder - 1].id : null;

        // Compute the new arrangement ONCE so the setLevels push and the
        // threshold re-binding use the same priorities.
        const arr = [...levels];
        const [moved] = arr.splice(curDrag, 1);
        const insertAt = targetIdx > curDrag ? targetIdx - 1 : targetIdx;
        arr.splice(insertAt, 0, moved);
        const renumbered = arr.map((l, i) => ({ ...l, priority: i + 1 }));

        setLevels(renumbered);

        // 2026-05-24: consolidated PUT /levels replaces the granular
        // PATCH /levels/order + PATCH /levels/min calls. One atomic
        // round-trip carries the full desired state (ordered names +
        // min-level name). The server reconciles creates/deletes/reorder/
        // min in one shot and returns the resolved end-state. The local
        // min/FR re-bind below still fires the wrapped setters (which
        // trigger their own PATCHes) — harmless redundancy; the PUT
        // already carries the correct min. The old reorderLevels PATCH
        // stays in api-client.jsx as a fallback for servers that haven't
        // landed the consolidated endpoint yet.
        const orderedNames = renumbered.map((l) => l.name);
        const tenantId = window.LiveViewerStore.tenantId;
        const pipelineId = window.LiveViewerStore.pipelineId;
        // Derive the current min-level NAME from the renumbered array so
        // the PUT carries it. minLevel is a priority number; look up the
        // name at that priority in the NEW arrangement (the id-tracking
        // below corrects if the min item moved, but the PUT needs the
        // pre-correction name — the server auto-rebinds if needed).
        const currentMinName = minLevelId
          ? (renumbered.find((l) => l.id === minLevelId) || renumbered[renumbered.length - 1]).name
          : renumbered[Math.min(minLevel, renumbered.length) - 1]?.name || orderedNames[orderedNames.length - 1];
        window.LiveViewerApi.putLevelState(tenantId, pipelineId, orderedNames, currentMinName)
          .catch((err) => { console.warn("LiveViewerApi putLevelState failed (reorder)", err); });

        if (minLevelId) {
          const newMin = renumbered.find((l) => l.id === minLevelId);
          if (newMin && newMin.priority !== minLevel) {
            setMinLevel(newMin.priority);
          }
        }
        if (frId) {
          const newFr = renumbered.find((l) => l.id === frId);
          if (newFr && newFr.priority !== flightRecorder) {
            setFlightRecorder(newFr.priority);
          }
        }
      }
    };

    window.addEventListener("mousemove", move);
    window.addEventListener("mouseup", up);
  };

  const onSplitToggle = (id, key) => {
    setLevels((prev) => prev.map((l) => l.id === id ? { ...l, [key]: !l[key] } : l));
  };
  const onToggleVisible = (id) => {
    setLevels((prev) => prev.map((l) => l.id === id ? { ...l, visible: !l.visible } : l));
  };
  // 2026-05-23 (Tom): saving the style fires PATCH /levels/{id}/style
  // against the FakeServer. Optimistic — local state moves first, the
  // server reconciliation arrives via the next hydration. Failure is
  // silent for now (same pattern as the tagged panels).
  const onSaveStyle = (style) => {
    setLevels((prev) => prev.map((l) => l.id === editing.id ? { ...l, ...style } : l));
    const targetId = editing.id;
    const serverStyle = window.styleFromItemToServer({ ...editing, ...style });
    const tenantId = window.LiveViewerStore.tenantId;
    const pipelineId = window.LiveViewerStore.pipelineId;
    window.LiveViewerApi.setLevelStyle(tenantId, pipelineId, targetId, serverStyle)
      .catch((err) => { console.warn("LiveViewerApi PATCH failed (levels-panel)", err); });
    setEditing(null);
  };

  return (
    <>
      <div className="lp-hd">
        {showSearch && (
          <div className="side-search">
            {LvIcon.search}
            <input value={search}
                   onChange={(e) => setSearch(e.target.value)}
                   placeholder="Search levels" />
            {search && <button onClick={() => setSearch("")}>×</button>}
          </div>
        )}
        <div className="side-tabs" role="tablist">
          <div className={"thumb" + (mode === "set" ? " set" : "")} />
          <button role="tab" aria-selected={mode === "view"} onClick={() => setMode("view")}>View</button>
          <button role="tab" aria-selected={mode === "set"}  onClick={() => setMode("set")}>Set</button>
        </div>
      </div>

      <div ref={listRef} className="levels">
        {filtered.map((level) => {
          const fullIdx = levels.findIndex((l) => l.id === level.id);
          return (
            <React.Fragment key={level.id}>
              {mode === "set" && dropIdx === fullIdx && dragIdx !== fullIdx && (
                <div className="drop-line" />
              )}
              <LevelRow
                level={level}
                index={fullIdx}
                mode={mode}
                minLevel={minLevel}
                flightRecorder={flightRecorder}
                frEnabled={frEnabled}
                onSplitToggle={onSplitToggle}
                onSetMinLevel={handleSetMin}
                onSetFlightRecorder={setFlightRecorder}
                onSetBoth={handleSetBoth}
                onToggleVisible={onToggleVisible}
                onEditColor={setEditing}
                onDragStart={onDragStart}
                isDragging={dragIdx === fullIdx}
                dragDy={dragIdx === fullIdx ? dragDy : 0}
              />
            </React.Fragment>
          );
        })}
        {mode === "set" && dropIdx === levels.length && (
          <div className="drop-line" />
        )}
        {filtered.length === 0 && (
          <div className="tagged-empty">No levels match “{search}”.</div>
        )}
      </div>

      <div className="lp-ft">
        <span>
          {mode === "view"
            ? `${levels.filter((l) => l.visible && l.priority <= minLevel).length} visible · ≤ priority ${minLevel}`
            : (frEnabled
                ? `min ${minLevel} · record ≤ ${flightRecorder} · drag to reorder`
                : `min ${minLevel} · drag to reorder`)}
        </span>
        {mode === "view" && (
          <button onClick={() => setLevels((p) => p.map((l) => ({ ...l, visible: true })))}>
            Show all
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

window.LevelsPanel = LevelsPanel;
