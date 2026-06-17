// pipeline-flow.jsx — center pane. Three lanes in order of dispatch:
//   1. Kernel fast path — companions running on the producer thread.
//   2. Chain pipeline — strategy steps in their canonical order.
//   3. Sinks — the fan-out targets, plus an "add" tile that opens the
//      same register-a-sink flow the catalog rail does.
// Below the lanes: compiled-out steps the binary wasn't built with.

function tierChip(tier) {
  if (!tier || tier === "Community") return null;
  const cls = tier === "Pro" ? "tier-chip pro" : tier === "Enterprise" ? "tier-chip ent" : "tier-chip";
  return <span className={cls}>{tier}</span>;
}

function StateChip({ customised, structural }) {
  if (structural) return <span className="state-chip def">structural</span>;
  return customised
    ? <span className="state-chip cust">customised</span>
    : <span className="state-chip def">default</span>;
}

function CompanionCard({ c, selected, onSelect, collapsed, onChevronClick }) {
  return (
    <div className={"companion-card" + (selected ? " selected" : "") + (collapsed ? " collapsed" : "")}
         onClick={(e) => {
           if (e.target.closest(".chev")) return;
           onSelect({ kind: "companion", id: c.id });
         }}>
      <div className="top">
        <div className="nm">
          <Chevron collapsed={collapsed} onClick={onChevronClick} label={`Toggle ${c.name}`} />
          <Icon name={c.icon} /><span>{c.name}</span>
        </div>
        {tierChip(c.tier)}
      </div>
      {!collapsed && (
        <>
          <div className="summary">{c.summary}</div>
          <div className="meta">
            <StateChip customised={c.customised} />
            <span>{c.cost.lane} · {c.cost.ns}ns</span>
          </div>
        </>
      )}
    </div>
  );
}

function StepCard({ step, selected, expanded, onSelect, draggable, dragging, onDragStart, onDragEnd, onRemove,
                   collapsed, onChevronClick }) {
  return (
    <div className="step-block">
      <div
        className={"step" + (selected ? " selected" : "") + (step.structural ? " structural" : "") + (expanded ? " expanded" : "") + (dragging ? " dragging" : "") + (collapsed ? " collapsed" : "")}
        onClick={(e) => {
          if (e.target.closest(".chev, .step-remove, .caret")) return;
          onSelect({ kind: "step", id: step.id });
        }}
        draggable={draggable ? "true" : undefined}
        onDragStart={(e) => {
          if (!draggable) return;
          e.dataTransfer.setData("application/x-pipeline-chain-step", step.id);
          e.dataTransfer.effectAllowed = "move";
          onDragStart && onDragStart(step);
        }}
        onDragEnd={() => onDragEnd && onDragEnd()}
      >
        <div className="idx">{step.idxLabel}</div>
        <div className="body">
          <div className="row1">
            <Chevron collapsed={collapsed} onClick={onChevronClick} label={`Toggle ${step.name}`} />
            <span className="nm"><Icon name={step.icon} /> {step.name}</span>
            <span className="kindlbl">strategy step</span>
            {tierChip(step.tier)}
            <StateChip customised={step.customised} structural={step.structural} />
          </div>
          {!collapsed && step.summary && step.summary.length > 0 && (
            <div className="row2">
              {step.summary.map((s, i) => (
                <span className="kv" key={i}>
                  <span>{s.k}:</span> <b>{s.v}</b>
                </span>
              ))}
            </div>
          )}
        </div>
        <div className="meta-r">
          {typeof step.deltaPctBaseline === "number" && (
            <span className={"badge-delta" + (step.deltaPctBaseline > 200 ? "" : " ok")}
                  title="Delta vs 1h baseline">
              {step.deltaPctBaseline > 0 ? "+" : ""}{step.deltaPctBaseline}%
            </span>
          )}
          {onRemove && !step.structural && (
            <button
              type="button"
              className="step-remove"
              onClick={(e) => { e.stopPropagation(); onRemove(step); }}
              aria-label={`Remove ${step.name} from chain`}
              title="Remove from chain"
            >
              <Icon name="trash" />
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

function SinkCard({ sink, selected, onSelect, collapsed, onChevronClick, onUnregistered,
                   onRemove, onTestMode, onViewOutput, onRunState, onPublish, pending }) {
  const unreg = sink.registered === false;
  // Run state is three-state now: "test" | "live" | "disabled". Only "live"
  // emits — both "test" (newly added, awaiting set-live) and "disabled" are
  // not-emitting. Test MODE (the output-tee toggle below) is a SEPARATE,
  // orthogonal flag. The publish state (unregistered / pending) is its own
  // chip. Default to "live" only when runState is genuinely absent so legacy
  // sinks without the field still read sensibly.
  const runState = sink.runState || "live";
  const isLive = runState === "live" && !unreg;
  const isTest = runState === "test" && !unreg;
  const stopCard = (e) => e.stopPropagation();
  return (
    <div className={"sink-card" + (selected ? " selected" : "") + (sink.runState === "disabled" ? " disabled" : "") + (collapsed ? " collapsed" : "") + (unreg ? " unregistered" : "") + (pending ? " pending" : "")}
         onClick={(e) => {
           if (e.target.closest(".chev, .sink-remove, .sink-pub, .chip-toggle")) return;
           if (unreg) { onUnregistered && onUnregistered(sink); return; }
           onSelect({ kind: "sink", id: sink.id });
         }}>
      <div className="top">
        <div className="nm">
          <Chevron collapsed={collapsed} onClick={onChevronClick} label={`Toggle ${sink.name}`} />
          <Icon name={unreg ? "lock" : sink.icon} /><span>{sink.name}</span>
        </div>
        <div className="sink-card-actions" onClick={stopCard}>
          {pending && !unreg && (
            <button type="button" className="sink-pub"
                    title="Publish this sink's config now (POST .../sinks/{id}/publish)"
                    onClick={() => onPublish && onPublish(sink.id)}>
              <Icon name="bolt" size={11} /> publish
            </button>
          )}
          <button type="button" className="sink-remove"
                  title="Remove sink (DELETE .../sinks/{id})"
                  aria-label={`Remove ${sink.name}`}
                  onClick={() => onRemove && onRemove(sink.id)}>
            <Icon name="trash" size={12} />
          </button>
        </div>
      </div>
      {!collapsed && (
        <>
          <div className="kind">{sink.sinkKind}</div>
          <div className="summary">{unreg
            ? <><b style={{ color: "var(--yellow)" }}>{sink.packageId}</b> · click to install</>
            : sink.summary}</div>
          {/* Chip strip \u2014 dedicated row so all three states (run, test,
              publish) fit without crowding the name. This is the extra
              line the spec called for. */}
          <div className="sink-chips">
            {/* Scope chip — only shown when the host runs a multi-tenant
                deployment. Single-tenant hosts have no peer to wall
                off from, so the chip would just add noise. Flip
                window.MULTI_TENANT_DEPLOYMENT to false when wiring
                into a single-tenant host. */}
            {window.MULTI_TENANT_DEPLOYMENT !== false && (
              <span className={"state-chip scope-" + (sink.scope || "tenant")}
                    title={sink.scope === "global"
                      ? "Global sink — shared across every tenant. Tenant admins can edit per-tenant overrides; super-admins own the base config."
                      : "Tenant sink — visible only inside this tenant's pipeline."}>
                {sink.scope === "global" ? "global" : "tenant"}
              </span>
            )}
            {/* Run-state chip: three states. TEST reads as a distinct badge
                ("added, not yet emitting") so the operator can see a fresh
                sink isn't live. Only "live" emits. */}
            <span className={"state-chip " + (isLive ? "live" : isTest ? "test-state" : "disabled")}
                  title={isLive
                    ? "Live — this sink is emitting (live REST data)"
                    : isTest
                      ? "Test — added but not yet emitting. Use Set Live to start it."
                      : "Disabled — not emitting"}>
              {isLive ? "live" : isTest ? "TEST" : "disabled"}
            </span>
            {/* Set Live — only shown when the sink is added but not emitting
                (test or disabled). Triggers the host hot-swap so it starts
                emitting with no restart. */}
            {!unreg && !isLive && (
              <button type="button" className="state-chip chip-toggle set-live"
                      title="Set this sink Live — starts emitting via a hot-swap (no restart)"
                      onClick={(e) => { e.stopPropagation(); onRunState && onRunState(sink.id, "live"); }}>
                <Icon name="bolt" size={10} /> set live
              </button>
            )}
            <button type="button"
                    className={"state-chip chip-toggle test" + (sink.testMode ? " on" : " off")}
                    disabled={unreg}
                    title={sink.testMode
                      ? "Test mode ON \u2014 tees this sink's output to the bottom drawer"
                      : "Test mode off \u2014 click to tee output for inspection"}
                    onClick={() => !unreg && onTestMode && onTestMode(sink.id, !sink.testMode)}>
              test·{sink.testMode ? "on" : "off"}
            </button>
            {sink.testMode && !unreg && (
              <button type="button" className="state-chip chip-toggle view-output"
                      title="Open a live viewer for this sink's test-mode output \u2014 see the formatted wire payload"
                      onClick={(e) => { e.stopPropagation(); onViewOutput && onViewOutput(sink.id); }}>
                <Icon name="info" size={10} /> view output
              </button>
            )}
            {unreg
              ? <span className="state-chip unreg" title="Package not installed on this host">
                  <Icon name="lock" size={10} /> unregistered
                </span>
              : pending
                ? <span className="state-chip pending" title="Config differs from what the host is running. Click publish to ship.">
                    <Icon name="bolt" size={10} /> pending
                  </span>
                : null}
          </div>
          <div className="meta">
            {!unreg && <StateChip customised={sink.customised} />}
            {!unreg && <span style={{ marginLeft: "auto", display: "inline-block" }}>{sink.perSecond.toLocaleString()} /s</span>}
          </div>
        </>
      )}
    </div>
  );
}

function Chevron({ collapsed, onClick, label }) {
  return (
    <button type="button" className="chev" aria-label={label}
            onClick={(e) => { e.stopPropagation(); onClick && onClick(); }}
            title={collapsed ? "Expand" : "Collapse"}>
      <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor"
           strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"
           style={{ transform: collapsed ? "rotate(-90deg)" : "rotate(0deg)", transition: "transform 120ms" }}>
        <path d="m4 6 4 4 4-4" />
      </svg>
    </button>
  );
}

function Lane({ kind, title, note, health, onLaneClick, collapsed, onChevronClick, children }) {
  return (
    <section className={"lane " + kind + (collapsed ? " collapsed" : "")}
             onClick={(e) => {
               if (!onLaneClick) return;
               const t = e.target;
               if (t.closest(".chev, .companion-card, .step, .filter-row, .sink-card, .sinks-grid, .drop-zone")) return;
               onLaneClick();
             }}>
      <div className="lane-hd">
        <Chevron collapsed={collapsed} onClick={onChevronClick} label={`Toggle ${title} lane`} />
        <div className="ttl">
          <span className="swatch" />
          {title}
          {note && <span className="note">— {note}</span>}
        </div>
        {health && <div className="health">{health}</div>}
      </div>
      {!collapsed && children}
    </section>
  );
}

function FlowArrow({ label }) {
  return (
    <div className="flow-arrow">
      <div className="pipe" />
      {label && <div className="label">{label}</div>}
      <div className="pipe" />
    </div>
  );
}

function CompiledOutSection({ items }) {
  const [open, setOpen] = React.useState(false);
  return (
    <div className={"compiled-out" + (open ? " open" : " collapsed")}>
      <button type="button" className="compiled-out-hd" onClick={() => setOpen((o) => !o)}
              aria-expanded={open}>
        <span className="compiled-out-caret" aria-hidden="true">
          <svg width="10" height="10" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8"
               strokeLinecap="round" strokeLinejoin="round"
               style={{ transform: open ? "rotate(0deg)" : "rotate(-90deg)", transition: "transform 120ms" }}>
            <path d="m4 6 4 4 4-4" />
          </svg>
        </span>
        <Icon name="lock" size={12} />
        <span>Compiled out</span>
        <span className="count">{items.length} unavailable</span>
      </button>
      {open && (
        <>
          <p>
            These are available, but this build doesn't include them.
            Turn one on in code with the <code>QuickLogBuilder</code> method shown, then restart.
          </p>
          <ul>
            {items.map((it) => (
              <li key={it.id} title={`Tier: ${it.tier}`}>
                <Icon name={it.icon} />
                <span>
                  {it.name} {tierChip(it.tier)}
                </span>
                <code>{it.method}</code>
              </li>
            ))}
          </ul>
        </>
      )}
    </div>
  );
}

function DropZone({ index, drag, onDrop }) {
  const [hot, setHot] = React.useState(false);
  // Chain drop zones accept only chain-targeted drags. A sink drag belongs
  // to the Sinks lane, not the chain structure, so we hide chain drop zones
  // for it.
  if (!drag || drag.source === "catalog-sink") return null;
  return (
    <div
      className={"drop-zone" + (hot ? " hot" : "")}
      onDragOver={(e) => { e.preventDefault(); e.dataTransfer.dropEffect = drag.source === "catalog" ? "copy" : "move"; setHot(true); }}
      onDragEnter={(e) => { e.preventDefault(); setHot(true); }}
      onDragLeave={() => setHot(false)}
      onDrop={(e) => { e.preventDefault(); setHot(false); onDrop(index); }}
    />
  );
}

function PipelineFlow({ selection, expandedSteps, onSelect, onToggleStep, showCompiledOut = true, direction = "bottom-up",
                       chainSteps = STEPS, sinks = SINKS, drag, onChainDragStart, onChainDragEnd, onDropAtIndex, onDropSink,
                       onLaneFocus, onRemoveStep, isCollapsed, toggleCollapsed, onExpandAll, onShrinkAll,
                       onUnregisteredSink, onRemoveSink, onSinkTestMode, onSinkViewOutput, onSinkRunState, onPublishSink, pendingKeys,
                       onReset, onLoadJson, onPublish, isDirty,
                       strategy, onStrategyChange }) {
  // Number the chain steps in dispatch order for the operator's mental map.
  // The number stays glued to dispatch order even when the visual order is
  // reversed for the bottom-up reading — so "step 1" is always Async.
  const numberedSteps = chainSteps.map((s, i) => ({ ...s, idxLabel: String(i + 1) }));
  const stepsDisplay = direction === "bottom-up" ? numberedSteps.slice().reverse() : numberedSteps;

  // Drop zones live between visual rows. We resolve a visual index back to
  // the dispatch-order index for the actual insert / move call. Visual
  // index 0 = first card; the insert site after the last card is N.
  const toDispatchIndex = (visualIndex) =>
    direction === "bottom-up" ? chainSteps.length - visualIndex : visualIndex;

  const kernelLane = (
    <Lane
      kind="kernel"
      title="Kernel fast path"
      note="runs on the producer thread, before any chain step"
      health={<><b>14,280</b>/s in</>}
      onLaneClick={() => onLaneFocus && onLaneFocus("kernel")}
      collapsed={isCollapsed && isCollapsed("lane:kernel")}
      onChevronClick={() => toggleCollapsed && toggleCollapsed("lane:kernel")}
    >
      <div className="kernel-row">
        {COMPANIONS.map((c) => (
          <CompanionCard key={c.id} c={c}
            selected={selection?.kind === "companion" && selection.id === c.id}
            onSelect={onSelect}
            collapsed={isCollapsed && isCollapsed("companion:" + c.id)}
            onChevronClick={() => toggleCollapsed && toggleCollapsed("companion:" + c.id)} />
        ))}
      </div>
    </Lane>
  );
  const chainLane = (
    <Lane
      kind="chain"
      title="Processing steps"
      note={`order set in code (${PIPELINE.strategy}) · reordering needs a code change`}
      health={<><b>13,940</b>/s through · <span style={{ color: "var(--red)" }}>12.4k drops/s</span></>}
      onLaneClick={() => onLaneFocus && onLaneFocus("loggers")}
      collapsed={isCollapsed && isCollapsed("lane:chain")}
      onChevronClick={() => toggleCollapsed && toggleCollapsed("lane:chain")}
    >
      <div className="chain-steps">
        {stepsDisplay.map((s, i) => (
          <React.Fragment key={s.id}>
            <DropZone index={toDispatchIndex(i)} drag={drag}
                      onDrop={(idx) => onDropAtIndex(idx)} />
            <StepCard step={s}
              selected={selection?.kind === "step" && selection.id === s.id}
              expanded={!!expandedSteps[s.id]}
              onSelect={onSelect}
              draggable={true}
              dragging={drag?.source === "chain" && drag?.id === s.id}
              onDragStart={onChainDragStart}
              onDragEnd={onChainDragEnd}
              onRemove={onRemoveStep}
              collapsed={isCollapsed && isCollapsed("step:" + s.id)}
              onChevronClick={() => toggleCollapsed && toggleCollapsed("step:" + s.id)} />
          </React.Fragment>
        ))}
        <DropZone index={toDispatchIndex(stepsDisplay.length)} drag={drag}
                  onDrop={(idx) => onDropAtIndex(idx)} />
      </div>
    </Lane>
  );

  const sinksLane = (
    <Lane
      kind="sinks"
      title="Sinks (destinations)"
      note={`${sinks.filter(s=>s.runState==="live").length} live · ${sinks.length} set up · where your logs end up`}
      health={<><b>{sinks.reduce((a,s)=>a+s.perSecond,0).toLocaleString()}</b>/s out</>}
      onLaneClick={() => onLaneFocus && onLaneFocus("sinks")}
      collapsed={isCollapsed && isCollapsed("lane:sinks")}
      onChevronClick={() => toggleCollapsed && toggleCollapsed("lane:sinks")}
    >
      <div
        className={"sinks-grid" + (drag?.source === "catalog-sink" ? " drop-active" : "")}
        onDragOver={(e) => { if (drag?.source === "catalog-sink") { e.preventDefault(); e.dataTransfer.dropEffect = "copy"; } }}
        onDrop={(e) => { if (drag?.source === "catalog-sink") { e.preventDefault(); onDropSink && onDropSink(); } }}
      >
        {sinks.map((s) => (
          <SinkCard key={s.id} sink={s}
            selected={selection?.kind === "sink" && selection.id === s.id}
            onSelect={onSelect}
            collapsed={isCollapsed && isCollapsed("sink:" + s.id)}
            onChevronClick={() => toggleCollapsed && toggleCollapsed("sink:" + s.id)}
            onUnregistered={onUnregisteredSink}
            onRemove={onRemoveSink}
            onTestMode={onSinkTestMode}
            onViewOutput={onSinkViewOutput}
            onRunState={onSinkRunState}
            onPublish={onPublishSink}
            pending={!!(pendingKeys && pendingKeys.has("sink:" + s.id))} />
        ))}
        <button className="sink-card sink-add" type="button">
          <Icon name="plus" size={18} />
          <span>{drag?.source === "catalog-sink" ? "Drop to add" : "Add sink"}</span>
        </button>
      </div>
    </Lane>
  );

  // Strategy lane — the very entry point of the pipeline. Sits between
  // the kernel and the compiled-out section as the narrowest band; it's
  // the smallest control surface but the most consequential.
  const STRATEGIES = [
    { id: "FilterEarly", desc: "drop unwanted events first · cheapest · good default for production" },
    { id: "Default",     desc: "balanced: reshape events, then filter" },
    { id: "Minimal",     desc: "no background worker, no grouping · one thread" },
    { id: "Custom",      desc: "you build the order · drag to reorder" },
  ];
  const strategyLane = (
    <section className={"lane strategy" + ((isCollapsed && isCollapsed("lane:strategy")) ? " collapsed" : "")}
             onClick={(e) => {
               if (!onLaneFocus) return;
               if (e.target.closest(".chev, .strat-opt")) return;
               onLaneFocus("strategy");
             }}>
      <div className="lane-hd">
        <Chevron collapsed={isCollapsed && isCollapsed("lane:strategy")}
                 onClick={() => toggleCollapsed && toggleCollapsed("lane:strategy")}
                 label="Toggle Pipeline strategy lane" />
        <div className="ttl">
          <span className="swatch" />
          Pipeline strategy
          <span className="note">— the step order this build was compiled with</span>
        </div>
        <div className="health">
          running · <b>{strategy}</b>
        </div>
      </div>
      {!(isCollapsed && isCollapsed("lane:strategy")) && (
        <div className="strat-row">
          {STRATEGIES.map((s) => (
            <button key={s.id} type="button"
                    className={"strat-opt" + (strategy === s.id ? " on" : "")}
                    onClick={(e) => { e.stopPropagation(); onStrategyChange && onStrategyChange(s.id); }}>
              <span className="strat-name">{s.id}</span>
              <span className="strat-desc">{s.desc}</span>
            </button>
          ))}
        </div>
      )}
    </section>
  );

  // Arrows: in bottom-up the visual order is sinks → chain → kernel, so
  // events flow UPWARD through the diagram (kernel produces, chain passes
  // through, sinks receive). Top-down keeps the conventional reading.
  const upArrow = (label) => (
    <div className="flow-arrow">
      <div className="pipe" />
      {label && <div className="label">↑ {label}</div>}
      <div className="pipe" />
    </div>
  );
  const downArrow = (label) => (
    <div className="flow-arrow">
      <div className="pipe" />
      {label && <div className="label">↓ {label}</div>}
      <div className="pipe" />
    </div>
  );

  return (
    <main className="flow">
      <div className="flow-title">
        <h2>Pipeline configuration</h2>
        <span className="sub">
          {direction === "bottom-up"
            ? "bottom-up · sinks first, walk back to source"
            : "top-down · source first, follow dispatch order"}
        </span>
        <div className="flow-actions">
          <button type="button" className="action-btn" onClick={(e) => { e.stopPropagation(); onLoadJson && onLoadJson(); }}
                  title="Load a pipeline JSON from disk">
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinejoin="round" strokeLinecap="round">
              <path d="M3 1.5h6l4 4V14a.5.5 0 0 1-.5.5h-9a.5.5 0 0 1-.5-.5z"/><path d="M9 1.5V5h4"/><path d="M6 9h4M8 7v4"/>
            </svg>
            Load JSON
          </button>
          <button type="button" className="action-btn" onClick={(e) => { e.stopPropagation(); onReset && onReset(); }}
                  title="Discard pending edits and re-read the running pipeline">
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinejoin="round" strokeLinecap="round">
              <path d="M14 7a6 6 0 1 1-1.8-4.2L14 4M14 1.5V4h-2.5"/>
            </svg>
            Reset
          </button>
          <button type="button" className={"action-btn primary" + (isDirty ? " dirty" : "")}
                  onClick={(e) => { e.stopPropagation(); onPublish && onPublish(); }}
                  disabled={!isDirty}
                  title={isDirty ? "Publish pending edits to the host" : "No pending edits"}>
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinejoin="round" strokeLinecap="round">
              <path d="M8 13V3M4 7l4-4 4 4"/><path d="M2 14h12"/>
            </svg>
            {isDirty ? "Publish…" : "Published"}
          </button>
        </div>
        {(isCollapsed && (isCollapsed("lane:sinks") || isCollapsed("lane:chain") || isCollapsed("lane:kernel"))) ? (
          <button type="button" className="flow-expand-all"
                  onClick={(e) => { e.stopPropagation(); onExpandAll && onExpandAll(); }}
                  title="Expand every lane">
            <svg width="11" height="11" viewBox="0 0 16 16" fill="none" stroke="currentColor"
                 strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
              <path d="M3 6 1.5 4.5 3 3M13 6l1.5-1.5L13 3M3 10 1.5 11.5 3 13M13 10l1.5 1.5L13 13" />
              <path d="M1.5 4.5h13M1.5 11.5h13" opacity="0.5" />
            </svg>
            Expand all lanes
          </button>
        ) : (
          <button type="button" className="flow-expand-all"
                  onClick={(e) => { e.stopPropagation(); onShrinkAll && onShrinkAll(); }}
                  title="Collapse every lane to just its header">
            <svg width="11" height="11" viewBox="0 0 16 16" fill="none" stroke="currentColor"
                 strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
              <path d="M3 4 1.5 5.5 3 7M13 4l1.5 1.5L13 7M3 12 1.5 10.5 3 9M13 12l1.5-1.5L13 9" />
              <path d="M1.5 5.5h13M1.5 10.5h13" opacity="0.5" />
            </svg>
            Shrink all lanes
          </button>
        )}
      </div>
      <div className="flow-filter-chips">
        <button className="on">All <span className="count">{COMPANIONS.length + chainSteps.length + sinks.length}</span></button>
        <button>Customised <span className="count">{
          COMPANIONS.filter((c) => c.customised).length +
          chainSteps.filter((s) => s.customised).length +
          sinks.filter((s) => s.customised).length
        }</span></button>
        <button>Hot rows <span className="count">1</span></button>
        <button>Disabled <span className="count">1</span></button>
      </div>

      <div className="flow-content">
        {showCompiledOut && direction === "top-down" && (
          <>
            <CompiledOutSection items={COMPILED_OUT} />
            <div className="flow-arrow to-compiled-out">
              <div className="pipe" />
              <div className="label">↓ strategy below selects the chain</div>
              <div className="pipe" />
            </div>
            {strategyLane}
            <FlowArrow label="↓ to chain" />
          </>
        )}

        {direction === "bottom-up" ? (
          <>
            {sinksLane}
            {upArrow("fan-out from chain")}
            {chainLane}
            {upArrow("events from kernel")}
            {kernelLane}
          </>
        ) : (
          <>
            {kernelLane}
            {downArrow("to chain")}
            {chainLane}
            {downArrow("fan-out to sinks")}
            {sinksLane}
          </>
        )}

        {showCompiledOut && direction === "bottom-up" && (
          <>
            <FlowArrow label="↑ strategy is the chain shape" />
            {strategyLane}
            <div className="flow-arrow to-compiled-out">
              <div className="pipe" />
              <div className="label">↓ not built in this binary</div>
              <div className="pipe" />
            </div>
            <CompiledOutSection items={COMPILED_OUT} />
          </>
        )}
      </div>
    </main>
  );
}

window.PipelineFlow = PipelineFlow;
