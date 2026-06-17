// pipeline-catalog.jsx — left rail. Two collapsible sections:
//   • Loggers — strategy-step kinds. Drag a logger into the chain pipeline
//     to add it; the chain area lights up insertion points while a drag is
//     in flight.
//   • Sink kinds — clicking adds a sink to the sinks lane.
// (The operator-filter seam was removed server-side, so there is no longer
//  a filter-templates section.)
//
// The host announces a drag via `onDragStartItem` so the flow component can
// show drop zones; the actual insert happens through `onDropLogger` once the
// chain confirms a drop position.

// ── Rich tooltip ───────────────────────────────────────────────────────────────────
// Appears to the right of the hovered CatalogItem after a 400ms delay so
// the operator can scan the list without tooltips firing on every pixel.
// Content is ENTIRELY server-driven: description + help text arrive from
// the logger/sink catalog endpoints (authored in Herald.OSS PipelineStep
// registrations). The SPA does not author or hardcode any tooltip text.
// When both description and help are empty/null, no tooltip renders.
//
// Positioned with `position: fixed` relative to the item's bounding
// rect so it floats clear of the scroll container. Rendered via a React
// portal to avoid overflow clipping from the CatalogRail's `overflow:
// auto`.
function CatalogTooltip({ item, anchorRect }) {
  if (!anchorRect) return null;
  var desc = item.description || item.sub || "";
  var help = item.help || "";
  // Per Steve's clarification: if both are empty, don't show a tooltip
  // at all. Don't invent placeholder text.
  if (!desc && !help) return null;

  var tierCls = item.tier === "Pro" ? " pro"
    : item.tier === "Enterprise" ? " ent" : "";
  var tierLabel = item.tier === "Community" ? "FREE"
    : (item.tier || "Community").toUpperCase();

  // Flush with the item's top edge, offset right of the catalog rail.
  // Viewport-bottom clamp: shift up if the tooltip would overflow.
  var GAP = 8;
  var topRaw = anchorRect.top;
  var maxTop = window.innerHeight - 200;
  var style = {
    position: "fixed",
    left: anchorRect.right + GAP,
    top: Math.min(topRaw, maxTop),
    zIndex: 9999,
    pointerEvents: "none",
  };

  return ReactDOM.createPortal(
    React.createElement("div", { className: "cat-tooltip", style: style, role: "tooltip" },
      React.createElement("div", { className: "cat-tooltip-hd" },
        React.createElement("span", { className: "cat-tooltip-name" }, item.name),
        React.createElement("span", { className: "cat-tooltip-badge" + tierCls }, tierLabel)
      ),
      desc ? React.createElement("p", { className: "cat-tooltip-desc" }, desc) : null,
      help ? React.createElement("p", { className: "cat-tooltip-help" }, help) : null,
      item.domain ? React.createElement("div", { className: "cat-tooltip-meta" },
        React.createElement("span", null, item.domain)
      ) : null,
      (item.installed === false && item.packageId) ? React.createElement("div", { className: "cat-tooltip-install" },
        "Package: ", item.packageId,
        item.installHint ? " — " + item.installHint : null
      ) : null
    ),
    document.body
  );
}

// ── Availability filter (CUPID: one function, all sections) ─────────────────
// Pure function: (catalog, linkedKindKeys) -> visibleCatalog.
// Used for loggers. The caller supplies a Set of kindKeys currently on the
// pipeline chain — the function hides any catalog item whose id is in that
// Set. Sinks pass an empty/null set so nothing is hidden (0..n, no
// uniqueness constraint).
//
// Linked state is DERIVED from chainSteps, not stored on the catalog
// items. Adding to or removing from the chain changes chainSteps,
// which recomputes the linked set, which recomputes this filter.
// No manual linked-field mutation needed.
// See project_pipeline_logger_uniqueness_rule.
function computeAvailable(catalog, linkedKindKeys) {
  if (!catalog || !Array.isArray(catalog)) return [];
  if (!linkedKindKeys || linkedKindKeys.size === 0) return catalog;
  return catalog.filter(function(item) { return !linkedKindKeys.has(item.id); });
}

function CatalogItem({ item, locked, lockedReason, draggable, onPick, onDragStart }) {
  // `installed: false` means the sink package isn't loaded in this binary.
  // It can still be dragged — dropping just lands the sink as
  // "unregistered" + opens the NuGet install dialog — but the row reads
  // muted with an install hint so it's obviously not ready to use.
  var notInstalled = item.installed === false;

  // ── Rich tooltip state ─────────────────────────────────────────────────────────────
  // 400ms hover delay so scanning the list does not strobe tooltips.
  // Killed on pointer-leave and on drag-start.
  var [tooltipRect, setTooltipRect] = React.useState(null);
  var timerRef = React.useRef(null);
  var itemRef = React.useRef(null);
  var clearTimer = function() {
    if (timerRef.current) { clearTimeout(timerRef.current); timerRef.current = null; }
  };
  var onPointerEnter = function() {
    clearTimer();
    timerRef.current = setTimeout(function() {
      if (itemRef.current) setTooltipRect(itemRef.current.getBoundingClientRect());
    }, 400);
  };
  var onPointerLeave = function() { clearTimer(); setTooltipRect(null); };
  React.useEffect(function() { return clearTimer; }, []);

  return (
    <React.Fragment>
      <button
        ref={itemRef}
        type="button"
        title={locked && lockedReason ? lockedReason : undefined}
        className={"cat-item" + (locked ? " disabled" : "") + (draggable ? " draggable" : "") + (notInstalled ? " not-installed" : "")}
        onClick={() => !locked && onPick && onPick(item)}
        draggable={draggable && !locked ? "true" : undefined}
        onDragStart={(e) => {
          if (!draggable || locked) return;
          e.dataTransfer.setData("application/x-pipeline-item", item.id);
          e.dataTransfer.effectAllowed = "copy";
          onDragStart && onDragStart(item);
          clearTimer();
          setTooltipRect(null);
        }}
        onDragEnd={() => onDragStart && onDragStart(null)}
        onPointerEnter={onPointerEnter}
        onPointerLeave={onPointerLeave}
      >
        {draggable && (
          <span className="cat-grip" aria-hidden="true">
            <Icon name="grip" size={12} />
          </span>
        )}
        <span className="ic">
          <Icon name={item.icon} />
          {notInstalled && <span className="cat-install-dot" aria-hidden="true" />}
        </span>
        <span className="nm">
          {item.name}
          <span className="sub">
            {notInstalled
              ? <><span className="install-label">needs install</span> {"·"} {item.sub}</>
              : item.sub}
          </span>
        </span>
        {notInstalled
          ? <span className="tier install" title="Click to install — opens the NuGet dialog">
              <svg width="11" height="11" viewBox="0 0 16 16" fill="none" stroke="currentColor"
                   strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round">
                <path d="M8 2v8M4 8l4 4 4-4M2.5 14h11" />
              </svg>
              install
            </span>
          : <span className={"tier" + (item.tier === "Pro" ? " pro" : item.tier === "Enterprise" ? " ent" : "")}>
              {item.tier === "Community" ? "free" : item.tier}
            </span>}
      </button>
      <CatalogTooltip item={item} anchorRect={tooltipRect} />
    </React.Fragment>
  );
}

// Sub-group inside a section — collapsible category band. Default closed
// so the Sinks section reads as a short navigable list of categories that
// expand on demand. Any active search query forces every group open so
// matches are visible without extra clicks.
function SubGroup({ cat, rows, forceOpen, locked, lockedReason, draggable, onPick, onDragStart }) {
  const [open, setOpen] = React.useState(false);
  const isOpen = forceOpen || open;
  return (
    <div className={"cat-subgroup" + (isOpen ? " open" : " collapsed")}>
      <button type="button" className="cat-subgroup-hd"
              onClick={() => setOpen((o) => !o)}
              aria-expanded={isOpen}>
        <span className="cat-subgroup-caret" aria-hidden="true">
          <svg width="9" height="9" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8"
               strokeLinecap="round" strokeLinejoin="round"
               style={{ transform: isOpen ? "rotate(0deg)" : "rotate(-90deg)", transition: "transform 120ms" }}>
            <path d="m4 6 4 4 4-4" />
          </svg>
        </span>
        <span>{cat}</span>
        <span className="count">{rows.length}</span>
      </button>
      {isOpen && rows.map((it) => (
        <CatalogItem
          key={it.id} item={it}
          locked={locked(it)}
          lockedReason={lockedReason}
          draggable={draggable}
          onPick={onPick}
          onDragStart={onDragStart}
        />
      ))}
    </div>
  );
}

function CatalogSection({ id, title, items, draggable, locked, lockedReason, onPick, onDragStart, defaultOpen = true, q, groupBy, focus, forceCollapsed, emptyLabel }) {
  const [open, setOpen] = React.useState(defaultOpen);
  // When the page focuses a section (e.g. the user clicked a sink in the
  // center), force this section open and the rest closed. User can still
  // click the header after to toggle locally. `forceCollapsed` overrides
  // everything — used when the pipeline has nothing open and nothing
  // selected (catalog has nothing to act on, so it shrinks too).
  React.useEffect(() => {
    if (forceCollapsed) { setOpen(false); return; }
    if (focus == null) return;
    setOpen(focus === id);
  }, [focus, id, forceCollapsed]);
  const filtered = items.filter((it) =>
    !q || it.name.toLowerCase().includes(q.toLowerCase()) || (it.sub || "").toLowerCase().includes(q.toLowerCase())
      || (it.domain || "").toLowerCase().includes(q.toLowerCase())
  );
  // Group items by the requested key (e.g. "category" for sinks). Group
  // order is the first-seen order in the source array so the data file
  // controls how the rail reads top-to-bottom.
  let groups = null;
  if (groupBy) {
    const seen = new Map();
    for (const it of filtered) {
      const k = it[groupBy] || "other";
      if (!seen.has(k)) seen.set(k, []);
      seen.get(k).push(it);
    }
    groups = Array.from(seen.entries());
  }
  return (
    <div className={"cat-section" + (open ? "" : " collapsed")}>
      <button type="button" className="cat-section-hd" onClick={() => setOpen((o) => !o)}
              aria-expanded={open}>
        <span className="cat-section-caret" aria-hidden="true">
          <svg width="10" height="10" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8"
               strokeLinecap="round" strokeLinejoin="round"
               style={{ transform: open ? "rotate(0deg)" : "rotate(-90deg)", transition: "transform 120ms" }}>
            <path d="m4 6 4 4 4-4" />
          </svg>
        </span>
        <span>{title}</span>
        <span className="count">{filtered.length}/{items.length}</span>
      </button>
      {open && (
        <div className="cat-section-body">
          {groups ? groups.map(([cat, rows]) => (
            <SubGroup key={cat} cat={cat} rows={rows} forceOpen={!!q}
                      locked={locked} lockedReason={lockedReason}
                      draggable={draggable} onPick={onPick} onDragStart={onDragStart} />
          )) : filtered.map((it) => (
            <CatalogItem
              key={it.id} item={it}
              locked={locked(it)}
              lockedReason={lockedReason}
              draggable={draggable}
              onPick={onPick}
              onDragStart={onDragStart}
            />
          ))}
          {filtered.length === 0 && <div className="cat-empty">{
            items.length === 0 && emptyLabel ? emptyLabel : "no matches"
          }</div>}
        </div>
      )}
    </div>
  );
}

function CatalogRail({ edition, focus, linkedLoggerKinds, catalogGeneration, onAddLogger, onAddSink, onDragLogger, onDragSink, forceCollapsed, sinkAddBlocked, sinkAddBlockedReason }) {
  const [q, setQ] = React.useState("");
  const tierRank = { Community: 0, Pro: 1, Enterprise: 2 };
  const userRank = tierRank[edition] ?? 0;
  const lockedFn = (it) => (tierRank[it.tier] ?? 0) > userRank;
  // Sinks get an extra lock layer: when the pipeline has no Fan-Out step and
  // already has one sink, adding another is blocked (the server caps it).
  // Locking the catalog rows makes that visible before the operator drops
  // one. Tier-lock still applies on top.
  const sinkLockedFn = (it) => sinkAddBlocked || lockedFn(it);
  const sinkLockedReason = sinkAddBlocked ? sinkAddBlockedReason : undefined;

  // Loggers use the availability filter: items already on the pipeline
  // chain are hidden and reappear when the operator removes them. Linked
  // state is DERIVED from chainSteps (via the linkedLoggerKinds Set), not
  // stored on the catalog items — changing chainSteps recomputes the Set,
  // which recomputes this list. Sinks skip this (0..n, no uniqueness rule).
  // (The operator-filter seam was removed server-side, so there is no
  // filter-templates section anymore.)
  const visibleLoggers = React.useMemo(
    function() { return computeAvailable(LOGGERS, linkedLoggerKinds); },
    [catalogGeneration, linkedLoggerKinds]
  );

  // Two tabs: "components" (loggers — the chain-step building blocks) and
  // "sinks" (the fan-out destinations). When the host focuses the "sinks"
  // section (e.g. operator clicks a sink), flip to that tab; when it
  // focuses loggers, flip to components.
  const [tab, setTab] = React.useState("components");
  React.useEffect(function() {
    if (focus === "sinks") setTab("sinks");
    else if (focus === "loggers" || focus === "filters") setTab("components");
  }, [focus]);

  return (
    <aside className="cat">
      <div className="cat-search">
        <input
          type="text" placeholder="Search add-ons…"
          value={q} onChange={(e) => setQ(e.target.value)}
        />
      </div>
      <div className="cat-tabs" role="tablist">
        <button type="button" role="tab"
                className={"cat-tab" + (tab === "components" ? " active" : "")}
                aria-selected={tab === "components"}
                onClick={() => setTab("components")}>
          Components
        </button>
        <button type="button" role="tab"
                className={"cat-tab" + (tab === "sinks" ? " active" : "")}
                aria-selected={tab === "sinks"}
                onClick={() => setTab("sinks")}>
          Sinks
        </button>
      </div>
      <div className="cat-body">
        {tab === "components" && (
          <CatalogSection
            id="loggers" title="Loggers" items={visibleLoggers}
            draggable={true} locked={lockedFn}
            onDragStart={onDragLogger} onPick={onAddLogger}
            defaultOpen={true} q={q} focus={focus} forceCollapsed={forceCollapsed}
            emptyLabel="all loggers active"
          />
        )}
        {tab === "sinks" && (
          <>
            {sinkAddBlocked && (
              <div className="cat-sink-gate" role="note" title={sinkAddBlockedReason}>
                <Icon name="info" size={12} />
                <span>{sinkAddBlockedReason}</span>
              </div>
            )}
            <CatalogSection
              id="sinks" title="Sink kinds" items={SINK_KINDS}
              draggable={!sinkAddBlocked} locked={sinkLockedFn} lockedReason={sinkLockedReason}
              onDragStart={onDragSink} onPick={onAddSink}
              defaultOpen={true} q={q} groupBy="domain" focus={focus} forceCollapsed={forceCollapsed}
            />
          </>
        )}
      </div>
      <div className="cat-foot">
        <span>edition</span>
        <span style={{ color: "var(--fg2)" }}>{edition}</span>
      </div>
    </aside>
  );
}

window.CatalogRail = CatalogRail;
