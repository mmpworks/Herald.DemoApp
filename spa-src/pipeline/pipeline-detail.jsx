// pipeline-detail.jsx — right-side configuration panel. Renders the
// selected item's form (mmpform-shape) plus a header (icon, name, tier,
// purpose, cost) and a footer (Sample-events toggle, Reset, Save with
// an impact warning when the row currently affects >0 events/sec).

// Level Filtering fields whose APPLY path isn't wired in Core yet. They
// persist (the catalog GET returns saved values) but don't take effect until
// Richard's apply seam lands. We render them greyed + read-only with an
// honest tooltip rather than letting the operator think a toggle does
// something it doesn't. Sampling (enableSampling/sampleRate) is NOT here —
// that one applies and saves via PUT /loggers/filtering/config.
var NOT_YET_ACTIVE_FILTER_FIELDS = {
  enableThrottling: true,
  maxEventsPerWindow: true,
  windowDurationMs: true,
  enableAdaptiveSampling: true,
  normalSampleRate: true,
  errorThreshold: true,
};
var NOT_YET_ACTIVE_TOOLTIP = "Saved, but not live yet. This build stores the setting but doesn't act on it.";

// The Flight Recorder step's capture floor (its `minimumLevel` field) is a
// pipeline FLOOR pointer, not a per-step config value — and it carries a
// hard contract: the capture floor may sit AT or below the visible min, never
// above it. That guard already lives in the Levels panel's split-button
// (the `frDisabled` check in levels-panel.jsx), which drives the floor by
// PRIORITY through PATCH /levels/flight-recorder and re-hydrates.
//
// Rendering the same floor as an editable level-name field here would be a
// second, UNGUARDED write path for the same contract — and today it doesn't
// even persist (handleSave only dispatches minimumLevel for the filtering
// step). Rather than duplicate the guard, we drop the field from the FR
// detail view and point the operator at the one control that's wired and
// guarded. The front-end reflects the decision: the capture floor is set in
// the Levels panel, in exactly one place.
//
// Loose match on the step id so a future rename (flightRecorder →
// FlightRecorderLogger, flight-recorder, …) still resolves. Mirrors the
// loose `lower.includes("flight")` matching resolveIconForKind already uses.
function isFlightRecorderStep(item) {
  if (!item || item.kind !== "step" || typeof item.id !== "string") return false;
  return item.id.toLowerCase().replace(/[^a-z0-9]/g, "").indexOf("flightrecord") !== -1;
}

function FieldLabel({ field, changed }) {
  return (
    <div className="field-label">
      <span className="lbl">{field.label}</span>
      {field.hint && <span className="hint">{field.hint}</span>}
      {changed && <span className="hint" style={{ color: "var(--yellow)" }}>edited</span>}
    </div>
  );
}

function FormField({ field, value, onChange }) {
  const changed = value !== field.value && field.kind !== "info";
  const cls = changed ? "changed" : "";
  if (field.kind === "info") {
    return (
      <div className="field">
        <FieldLabel field={field} />
        <div className="field-help" style={{ padding: "6px 10px", border: "1px solid var(--border)",
                                              background: "var(--bg)", borderRadius: 5, fontFamily: "var(--mono)",
                                              color: "var(--fg2)" }}>{field.value}</div>
      </div>
    );
  }
  // "Persisted, not yet active" — render the control greyed + read-only with
  // an honest tooltip so the operator isn't misled into thinking the setting
  // applies. One block handles toggle/number/select/text uniformly; the
  // active branches below are untouched.
  if (field.notYetActive) {
    return (
      <div className="field field-inactive" title={NOT_YET_ACTIVE_TOOLTIP}
           style={{ opacity: 0.55 }}>
        <div className="field-label" style={{ marginBottom: 2 }}>
          <span className="lbl">{field.label}</span>
          <span className="hint" style={{ color: "var(--fg3)" }}>persisted · not yet active</span>
        </div>
        {field.kind === "toggle" ? (
          <button className="toggle" data-on={value ? "1" : "0"}
                  disabled aria-disabled="true" aria-pressed={!!value}
                  style={{ cursor: "not-allowed" }} />
        ) : (
          <input type={field.kind === "number" ? "number" : "text"}
                 value={value} readOnly disabled
                 style={{ cursor: "not-allowed" }} />
        )}
        {field.help && <div className="field-help">{field.help}</div>}
      </div>
    );
  }
  if (field.kind === "toggle") {
    return (
      <div className="field-toggle">
        <div style={{ minWidth: 0 }}>
          <div className="field-label" style={{ marginBottom: 2 }}>
            <span className="lbl">{field.label}</span>
          </div>
          {field.help && <div className="field-help">{field.help}</div>}
        </div>
        <button className="toggle" data-on={value ? "1" : "0"}
                onClick={() => onChange(!value)} aria-pressed={!!value} />
      </div>
    );
  }
  if (field.kind === "select") {
    return (
      <div className="field">
        <FieldLabel field={field} changed={changed} />
        <select className={cls} value={value} onChange={(e) => onChange(e.target.value)}>
          {field.options.map((o) => <option key={o} value={o}>{o}</option>)}
        </select>
        {field.help && <div className="field-help">{field.help}</div>}
      </div>
    );
  }
  if (field.kind === "number") {
    return (
      <div className="field">
        <FieldLabel field={field} changed={changed} />
        <input
          className={cls} type="number" value={value}
          min={field.min} max={field.max} step={field.step ?? 1}
          onChange={(e) => onChange(Number(e.target.value))}
        />
        {field.help && <div className="field-help">{field.help}</div>}
      </div>
    );
  }
  if (field.kind === "list") {
    return (
      <div className="field">
        <FieldLabel field={field} />
        <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
          {value.map((row, i) => (
            <div key={i} style={{ display: "grid", gridTemplateColumns: "1fr 1fr auto", gap: 6 }}>
              <input className="" type="text" value={row.name}
                     onChange={(e) => {
                       const next = value.slice(); next[i] = { ...row, name: e.target.value }; onChange(next);
                     }} />
              <input className="" type="text" value={row.val}
                     onChange={(e) => {
                       const next = value.slice(); next[i] = { ...row, val: e.target.value }; onChange(next);
                     }} />
              <button className="btn" style={{ height: 30, width: 30, justifyContent: "center", padding: 0 }}
                      onClick={() => {
                        const next = value.slice(); next.splice(i, 1); onChange(next);
                      }}
                      title="Remove">
                <Icon name="trash" />
              </button>
            </div>
          ))}
          <button className="add-filter" type="button" style={{ marginTop: 6 }}
                  onClick={() => onChange([...value, { name: "", val: "" }])}>
            <Icon name="plus" size={12} /> Add entry
          </button>
        </div>
        {field.help && <div className="field-help" style={{ marginTop: 6 }}>{field.help}</div>}
      </div>
    );
  }
  // default: text
  return (
    <div className="field">
      <FieldLabel field={field} changed={changed} />
      <input className={cls} type="text" value={value} onChange={(e) => onChange(e.target.value)} />
      {field.help && <div className="field-help">{field.help}</div>}
    </div>
  );
}

function DiffPopover({ diff }) {
  if (!diff || diff.length === 0) return null;
  return (
    <div className="diff-popover">
      <div style={{ fontSize: 10, letterSpacing: "0.08em", textTransform: "uppercase",
                    color: "var(--fg3)", marginBottom: 4, fontFamily: "var(--ui)" }}>
        Differs from default
      </div>
      {diff.map((d, i) => (
        <div className="diff-row" key={i}>
          <span className="k">{d.k}</span>
          <span className="from">{d.from}</span>
          <span className="to">→ {d.to}</span>
        </div>
      ))}
    </div>
  );
}

// ── Selection resolution ────────────────────────────────────────────────
// Maps a configSchema entry from the server catalog to the FormField shape
// that FormField already renders. Same system the seed companions use for
// their fields — one form renderer, every item kind.
//   Server shape:  { name, fieldType, defaultValue, description, options?, help }
//   FormField shape: { id, kind, label, value, help, options?, min?, max?, step? }
function mapSchemaToField(entry) {
  var kind = "text";
  if (entry.fieldType === "int" || entry.fieldType === "number") kind = "number";
  else if (entry.fieldType === "bool" || entry.fieldType === "boolean") kind = "toggle";
  else if (entry.fieldType === "choice" || entry.fieldType === "select") kind = "select";

  var value = entry.defaultValue;
  if (kind === "toggle") value = value === true || value === "true" || value === "True";
  if (kind === "number") value = Number(value) || 0;

  var field = {
    id: entry.name,
    kind: kind,
    label: entry.description || entry.name,
    value: value,
    help: entry.help || "",
    // Throttling/adaptive settings persist but don't apply yet — flag them
    // so FormField renders them greyed + read-only with a tooltip.
    notYetActive: !!NOT_YET_ACTIVE_FILTER_FIELDS[entry.name],
  };
  if (kind === "select" && Array.isArray(entry.options)) {
    // Include the default so the dropdown always has it.
    var opts = entry.options.slice();
    if (entry.defaultValue && opts.indexOf(entry.defaultValue) === -1) {
      opts.unshift(entry.defaultValue);
    }
    field.options = opts;
  }
  return field;
}

// Builds the fields array for a chain step by looking up its catalog entry
// in window.LOGGERS and mapping configSchema. Falls back to the step's own
// fields[] (if any were already populated).
function resolveStepFields(step) {
  if (step.fields && step.fields.length > 0) return step.fields;
  // The step's id is the kindKey (e.g. "async", "filtering") — a direct
  // catalog lookup. Chain steps use the raw kindKey, no timestamp suffix.
  var catalog = (window.LOGGERS || []);
  var entry = catalog.find(function(l) { return l.id === step.id; });
  if (!entry || !entry.configSchema || entry.configSchema.length === 0) return [];
  return entry.configSchema.map(mapSchemaToField);
}

function resolveSelection(sel, chainSteps, sinks) {
  if (!sel) return null;
  if (sel.kind === "companion") {
    const item = COMPANIONS.find((c) => c.id === sel.id);
    return item && { ...item, breadcrumb: ["Kernel fast path", "Companion"], kindLabel: "Companion" };
  }
  if (sel.kind === "step") {
    const item = chainSteps.find((s) => s.id === sel.id);
    if (!item) return null;
    var fields = resolveStepFields(item);
    var resolved = { ...item, fields: fields, breadcrumb: ["Chain pipeline", "Strategy step"], kindLabel: "Strategy step" };
    // Flight Recorder: drop the capture-floor field — it's set in the Levels
    // panel (guarded), not here. Flag it so the detail body can show the
    // pointer helper in the field's place.
    if (isFlightRecorderStep(item)) {
      resolved.fields = fields.filter(function(f) { return f.id !== "minimumLevel"; });
      resolved.isFlightRecorder = true;
    }
    return resolved;
  }
  if (sel.kind === "sink") {
    const item = sinks.find((s) => s.id === sel.id);
    return item && { ...item, breadcrumb: ["Sinks", item.sinkKind], kindLabel: "Sink" };
  }
  return null;
}

function DetailPanel({ selection, sampling, onToggleSampling, onSinkRunState, onSinkTestMode, onSinkEdited, onPublishSink, pendingKeys, onRemoveSink, chainSteps, sinks }) {
  const item = resolveSelection(selection, chainSteps || [], sinks || []);
  const [values, setValues] = React.useState({});
  // Save lifecycle for the step-config form: idle | saving | saved | error.
  // Only the Level Filtering step persists today (PUT /levels); see handleSave.
  const [saveState, setSaveState] = React.useState("idle");
  const [saveError, setSaveError] = React.useState(null);

  // Reset working values when the selection changes so each item edits in
  // its own scope. Real implementation would diff against the server state.
  React.useEffect(() => {
    if (!item) { setValues({}); return; }
    const seed = {};
    (item.fields || []).forEach((f) => { seed[f.id] = f.value; });
    setValues(seed);
    setSaveState("idle");
    setSaveError(null);
  }, [selection?.kind, selection?.id]);

  // Compute dirty BEFORE the early-return so the dependent effect below
  // sees a stable hook order — otherwise removing the selected sink (or
  // collapsing the lane that holds it) flips item to null and React
  // throws "Rendered fewer hooks than expected".
  const dirty = item ? Object.keys(values).some((k) => {
    const f = (item.fields || []).find((x) => x.id === k);
    return f && JSON.stringify(values[k]) !== JSON.stringify(f.value);
  }) : false;
  // Notify App when this sink becomes locally dirty / clean. App tracks
  // per-sink dirty as Pinia-shaped Set keys so individual sinks can be
  // published in isolation.
  const sinkIdForEffect = item && item.kind === "sink" ? item.id : null;
  React.useEffect(() => {
    if (!sinkIdForEffect) return;
    if (onSinkEdited) onSinkEdited(sinkIdForEffect, dirty);
  }, [dirty, sinkIdForEffect, onSinkEdited]);

  // Re-seed the working values from the field defaults so the form drops back
  // to its last-known (server) state and `dirty` clears.
  function reseedValues() {
    const seed = {};
    (item.fields || []).forEach((f) => { seed[f.id] = f.value; });
    setValues(seed);
  }

  function handleReset() {
    reseedValues();
    setSaveState("idle");
    setSaveError(null);
  }

  // Persist the Level Filtering step's minimumLevel via the consolidated
  // level-mutation contract (PUT /levels). We fetch the live level list +
  // ETag fresh at save time (the pipeline page doesn't hydrate level state of
  // its own), assemble the full level NAME array the contract expects, and
  // send the chosen minimumLevel — which is already a valid level NAME from
  // the choice field's options, so no value transform is needed.
  //
  // PER-STEP DISPATCH: the Save button is generic across every selection
  // (companion / step / filter / sink), so this handler routes by identity.
  // Only the Level Filtering step (item.id === "filtering") has a wired
  // persistence path through PUT /levels. The Flight Recorder step's capture
  // floor is NOT a config field here — it's dropped from the FR detail view
  // (see isFlightRecorderStep / resolveSelection) and set in the Levels panel,
  // which drives PATCH /levels/flight-recorder by priority with the
  // at-or-below-min guard. Gating on the filtering step id keeps the floor
  // contract in exactly one place; nothing on this page can send an FR floor
  // edit down the PUT /levels path.
  async function persistLevelFilteringMinimum() {
    const api = window.LiveViewerApi;
    const scope = window.PipelineApi.getScope();
    const minimumLevel = values["minimumLevel"];
    // Pull the authoritative level list + ETag the contract requires.
    const state = await api.hydrateLiveViewer(scope.tenantId, scope.pipelineId);
    const levelNames = Array.isArray(state && state.levels)
      ? state.levels.map((l) => l.name)
      : [];
    const etagRaw = state && state.levelsETag;
    const etag = etagRaw && etagRaw.value ? etagRaw.value : etagRaw;
    const result = await api.putLevelState(
      scope.tenantId, scope.pipelineId, levelNames, minimumLevel, etag);
    // Reflect the server-resolved minimumLevel back into the form so the
    // field's baseline matches what actually persisted (the contract may
    // auto-rebind if the chosen level fell out of the list). The field
    // objects are rebuilt from the catalog on the next selection; until
    // then, re-seeding values to the resolved choice clears `dirty`.
    const resolved = (result && result.minimumLevel) || minimumLevel;
    const seed = {};
    (item.fields || []).forEach((f) => {
      seed[f.id] = f.id === "minimumLevel" ? resolved : (values[f.id] ?? f.value);
    });
    setValues(seed);
    // Tell any listeners the floor moved so the live feed reflects it.
    try {
      window.dispatchEvent(new CustomEvent("pipeline:levels-changed",
        { detail: { minimumLevel: resolved } }));
    } catch (e) { /* CustomEvent unsupported — non-fatal */ }
  }

  // True when a given field's working value differs from its loaded baseline.
  function fieldChanged(fieldId) {
    const f = (item.fields || []).find((x) => x.id === fieldId);
    return f && Object.prototype.hasOwnProperty.call(values, fieldId)
      && JSON.stringify(values[fieldId]) !== JSON.stringify(f.value);
  }

  // Build the config bag a logger step persists via /loggers/{kind}/config.
  // GENERIC across every logger kind: walk the step's own schema fields and
  // take their current working values. Two exclusions keep the body honest:
  //   • `minimumLevel` — the pipeline FLOOR, persisted via PUT /levels, not
  //     the config bag (only the filtering step exposes it anyway).
  //   • `notYetActive` fields — throttling/adaptive settings whose Core apply
  //     path isn't wired; they render greyed and read-only, so we never send
  //     them. The moment Core wires their apply, drop the flag and they flow.
  // For filtering this yields exactly { enableSampling, sampleRate }; for
  // async it yields { capacity, dropStrategy }; for any future logger it
  // yields whatever active fields its Core schema declares — no per-kind code.
  function buildLoggerConfigBody() {
    const body = {};
    (item.fields || []).forEach((f) => {
      if (!f || f.notYetActive) return;
      if (f.id === "minimumLevel") return;
      body[f.id] = values[f.id] === undefined ? f.value : values[f.id];
    });
    return body;
  }

  // True when any config-bag field (anything except the floor) changed.
  function configFieldsChanged() {
    return (item.fields || []).some((f) =>
      f && !f.notYetActive && f.id !== "minimumLevel" && fieldChanged(f.id));
  }

  // Persist a logger step's config bag. `item.id` is the step kind, so the
  // same call serves filtering / async / batching / rendering / any logger.
  async function persistLoggerConfig() {
    const scope = window.PipelineApi.getScope();
    await window.PipelineApi.setLoggerConfig(
      scope.tenantId, scope.pipelineId, item.id, buildLoggerConfigBody());
  }

  async function handleSave() {
    if (!dirty || saveState === "saving") return;
    // Save persists configuration for any logger/strategy STEP. Two routes:
    //   • config bag → PUT /loggers/{item.id}/config  (GENERIC, every kind)
    //   • minimumLevel → PUT /levels                  (the pipeline FLOOR)
    // Only the filtering step exposes minimumLevel, and the floor is a
    // different contract than the config bag — so filtering routes BOTH when
    // both groups changed; every other logger routes its config bag alone.
    // Gate on the step kind (not field presence) so the Flight Recorder
    // step's own minimumLevel never routes down the floor path.
    if (item.kind !== "step") return;

    const floorChanged = item.id === "filtering" && fieldChanged("minimumLevel");
    const configChanged = configFieldsChanged();
    if (!floorChanged && !configChanged) return;

    setSaveState("saving");
    setSaveError(null);
    try {
      // Config bag first, then the floor — order is independent (different
      // endpoints), but doing the floor last keeps its value re-seed (which
      // clears dirty) as the final state write.
      if (configChanged) await persistLoggerConfig();
      if (floorChanged) await persistLevelFilteringMinimum();
      // For a config-only save there's nothing to re-seed: the saved values
      // already live in `values`, and saveState "saved" drives the button.
      // A fresh edit flips saveState back via the field onChange below.
      setSaveState("saved");
    } catch (e) {
      setSaveState("error");
      setSaveError(e && e.message ? e.message : "Save failed");
    }
  }

  if (!item) {
    return (
      <section className="detail">
        <div className="detail-empty">
          <div className="ico"><Icon name="info" /></div>
          <h3 style={{ margin: 0, fontSize: 14, color: "var(--fg)", fontWeight: 600 }}>Nothing selected</h3>
          <p>Pick a companion, chain step, filter, or sink in the center to configure it.</p>
          <div style={{ display: "flex", flexDirection: "column", gap: 6, marginTop: 6, width: "100%", maxWidth: 280 }}>
            <div style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 11.5, color: "var(--fg2)" }}>
              <span style={{ width: 6, height: 6, borderRadius: "50%", background: "var(--accent)" }} />
              <span>Click a card to edit its configuration here</span>
            </div>
            <div style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 11.5, color: "var(--fg2)" }}>
              <span style={{ width: 6, height: 6, borderRadius: "50%", background: "var(--green)" }} />
              <span>Drag from the catalog rail to add new loggers, filters, or sinks</span>
            </div>
            <div style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 11.5, color: "var(--fg2)" }}>
              <span style={{ width: 6, height: 6, borderRadius: "50%", background: "var(--cyan)" }} />
              <span>Strategy is set in code — this page tunes the running pipeline</span>
            </div>
          </div>
          <div style={{ marginTop: 14, padding: "10px 12px", background: "var(--bg)",
                        border: "1px solid var(--border)", borderRadius: 6, fontFamily: "var(--mono)",
                        fontSize: 11, color: "var(--fg3)", textAlign: "left", width: "100%", maxWidth: 280 }}>
            <div style={{ color: "var(--fg2)", marginBottom: 4 }}>Running</div>
            <div><b style={{ color: "var(--fg)" }}>{PIPELINE.name}</b></div>
            <div>strategy · <b style={{ color: "var(--accent)" }}>{PIPELINE.strategy}</b></div>
            <div>build · {PIPELINE.build}</div>
          </div>
        </div>
      </section>
    );
  }

  const sinkPending = item.kind === "sink"
    && pendingKeys && pendingKeys.has("sink:" + item.id);

  const hot = item.kind === "step" && item.deltaPctBaseline > 200 ||
              item.kind === "sink" && item.runState === "live";

  const flowsPerSec = item.kind === "sink" ? item.perSecond
                   : item.kind === "step" && item.id === "filtering" ? 12400
                   : PIPELINE.perSecond;

  return (
    <section className="detail">
      <div className="detail-hd">
        <div className="crumbs">
          {item.breadcrumb.map((b, i) => (
            <React.Fragment key={i}>
              {i > 0 && <span className="sep">/</span>}
              <span>{b}</span>
            </React.Fragment>
          ))}
        </div>
        <h2><Icon name={item.icon || "filter"} size={18} /> {item.name}</h2>
        <div className="chips">
          <span className="state-chip def" style={{ color: "var(--fg2)", borderColor: "var(--border)" }}>
            {item.kindLabel}
          </span>
          {tierChip(item.tier)}
          {item.customised
            ? <span className="state-chip cust">customised</span>
            : <span className="state-chip def">default</span>}
          {item.kind === "sink" && item.runState === "live" && <span className="state-chip live">live</span>}
          {item.kind === "sink" && item.runState === "test" && <span className="state-chip test-state" title="Added but not yet emitting — use Set Live to start it">TEST</span>}
          {item.kind === "sink" && item.runState === "disabled" && <span className="state-chip disabled">disabled</span>}
          {item.kind === "sink" && item.testMode && <span className="state-chip test on">test·on</span>}
          {item.kind === "sink" && sinkPending && <span className="state-chip pending"><Icon name="bolt" size={10} /> pending</span>}
        </div>
        {item.purpose && <p className="purpose">{item.purpose}</p>}
        {item.cost && (
          <div className="cost">
            <span className="lane-name">{item.cost.lane} cost</span>
            <span>·</span>
            <b>{item.cost.ns} ns</b>
            <span>/</span>
            <b>{item.cost.bytes} B</b>
            <span style={{ marginLeft: "auto", color: "var(--fg3)" }}>
              ~{flowsPerSec.toLocaleString()}/s through
            </span>
          </div>
        )}
        {item.diff && <DiffPopover diff={item.diff} />}
      </div>

      <div className="detail-body">
        {item.fields && item.fields.length > 0 && (
          <div className="detail-section">
            <div className="detail-section-hd">
              <span>Configuration</span>
              {dirty && <span className="diff">unsaved edits</span>}
            </div>
            {item.fields.map((f) => (
              <FormField key={f.id} field={f}
                value={values[f.id] ?? f.value}
                onChange={(v) => {
                  setValues({ ...values, [f.id]: v });
                  // A fresh edit after a completed save returns the button to
                  // its dirty "Save…" state instead of staying "Saved".
                  if (saveState !== "idle") { setSaveState("idle"); setSaveError(null); }
                }} />
            ))}
          </div>
        )}

        {item.isFlightRecorder && (
          <div className="detail-section">
            <div className="detail-section-hd"><span>Capture floor</span></div>
            <div className="field-help">
              The flight recorder captures every event down to its capture floor,
              then dumps that buffered tail when an error trips it. Set the
              capture floor in the <b>Levels</b> panel — click the lower half of a
              level's split marker. The floor may sit at or below the visible
              minimum, never above it, and that's enforced there.
            </div>
          </div>
        )}

        {item.kind === "step" && item.filters && (
          <div className="detail-section">
            <div className="detail-section-hd"><span>Filter list</span><span className="diff">{item.filters.length} active</span></div>
            <div className="field-help" style={{ marginBottom: 6 }}>
              Filters run in order, top to bottom. Click one to edit its rule.
            </div>
            {item.filters.map((f) => (
              <div key={f.id} style={{ display: "flex", justifyContent: "space-between",
                                       padding: "6px 0", borderBottom: "1px solid var(--border)",
                                       fontFamily: "var(--mono)", fontSize: 11.5 }}>
                <span style={{ color: "var(--fg)" }}>{f.name}</span>
                <span style={{ color: "var(--fg3)" }}>{f.verdict}</span>
              </div>
            ))}
          </div>
        )}

        {item.kind === "sink" && (
          <div className="detail-section">
            <div className="detail-section-hd"><span>Run state</span><span className="diff">set live = hot-swap</span></div>
            {/* Three states: test (added, not emitting) · live (emitting via
                hot-swap) · disabled (not emitting). Only "live" emits. */}
            <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr 1fr", gap: 6 }}>
              {["test", "live", "disabled"].map((s) => (
                <button key={s} type="button"
                        className={"btn" + ((item.runState || "live") === s ? " primary" : "")}
                        style={{ justifyContent: "center", textTransform: "capitalize" }}
                        title={s === "live" ? "Set Live — starts emitting via a hot-swap (no restart)"
                             : s === "test" ? "Test — configurable, not emitting"
                             : "Disabled — not emitting"}
                        onClick={() => onSinkRunState && (item.runState || "live") !== s && onSinkRunState(item.id, s)}>
                  {s === "live" ? "Set Live" : s}
                </button>
              ))}
            </div>
            <div className="field-toggle" style={{ marginTop: 10 }}>
              <div style={{ minWidth: 0 }}>
                <div className="field-label" style={{ marginBottom: 2 }}>
                  <span className="lbl">Test mode</span>
                </div>
                <div className="field-help">
                  Mirrors this sink's output into the bottom drawer so you can watch it. Other sinks aren't touched, and it works whether the sink is live or disabled.
                </div>
              </div>
              <button className="toggle" data-on={item.testMode ? "1" : "0"}
                      aria-pressed={!!item.testMode}
                      onClick={() => onSinkTestMode && onSinkTestMode(item.id, !item.testMode)} />
            </div>
            <div className="field-help" style={{ marginTop: 6 }}>
              Run state hits <code style={{ fontFamily: "var(--mono)" }}>PUT /sinks/{item.id}</code> with the new <code style={{ fontFamily: "var(--mono)" }}>runState</code> (set live triggers the host hot-swap);
              test mode is a separate output-tee toggle.
            </div>
          </div>
        )}

        {item.kind === "sink" && sinkPending && (
          <div className="detail-section">
            <div className="detail-section-hd">
              <span>Pending publish</span>
              <span className="diff" style={{ color: "var(--yellow)" }}>config differs from running</span>
            </div>
            <div className="field-help" style={{ marginBottom: 8 }}>
              This sink has edits that haven't been shipped to the host yet.
              Publish it on its own (and the top Publish button will drop one
              pending entry) or publish the whole pipeline together.
            </div>
            <button type="button" className="action-btn primary dirty"
                    onClick={() => onPublishSink && onPublishSink(item.id)}
                    style={{ width: "100%", justifyContent: "center" }}>
              <Icon name="bolt" /> Publish {item.name} now
            </button>
          </div>
        )}

        {item.kind === "sink" && (
          <div className="detail-section">
            <div className="detail-section-hd"><span>Danger zone</span></div>
            {/* Tenant assignment lives here because reassigning a sink
                breaks every pipeline that pushed into the old tenant's
                view of it. Two-step interaction (pick + Apply) so a
                stray dropdown click can't move a sink mid-debug. */}
            <TenantAssignment sink={item} />
            <button type="button" className="action-btn"
                    onClick={() => onRemoveSink && onRemoveSink(item.id)}
                    style={{ width: "100%", justifyContent: "center", color: "var(--red)", borderColor: "rgba(247,118,142,0.4)", marginTop: 10 }}>
              <Icon name="trash" /> Remove sink
            </button>
            <div className="field-help" style={{ marginTop: 6 }}>
              <code style={{ fontFamily: "var(--mono)" }}>DELETE /api/registry/{"{name}"}/sinks/{item.id}</code> · publishes as a chain change.
            </div>
          </div>
        )}
      </div>

      <footer className="detail-foot">
        <div className={"impact" + (hot ? " hot" : "")}>
          <Icon name={hot ? "warn" : "info"} />
          {hot
            ? <>This row affects <b style={{ fontFamily: "var(--mono)" }}>~{flowsPerSec.toLocaleString()}</b> events/sec. Save will gate.</>
            : <>Cold row. Save commits without an impact prompt.</>
          }
        </div>
        <div className="actions">
          <button className={"sample" + (sampling ? " live" : "")}
                  onClick={() => onToggleSampling(item.kind + ":" + item.id)}>
            <Icon name="eye" />
            {sampling ? "Sampling · live" : "Sample events"}
          </button>
          <button className="btn" disabled={!dirty || saveState === "saving"}
                  onClick={handleReset}>Reset</button>
          <button className={"btn primary"}
                  disabled={(!dirty || saveState === "saved") && saveState !== "error" || saveState === "saving"}
                  onClick={handleSave}
                  title={saveError || undefined}>
            {saveState === "saving" ? "Saving…"
              : saveState === "error" ? "Retry save"
              : saveState === "saved" ? "Saved"
              : dirty ? "Save…" : "Saved"}
          </button>
        </div>
        {saveState === "error" && saveError && (
          <div className="impact hot" style={{ marginTop: 6 }}>
            <Icon name="warn" /> {saveError}
          </div>
        )}
      </footer>
    </section>
  );
}

// Tenant assignment editor — picker + Apply button. Sits inside the
// sink's Danger zone in the detail panel. Two-step interaction so a
// stray dropdown click can't move a sink mid-debug. For single-tenant
// deployments this whole section hides — there's only one place a
// sink could live.
function TenantAssignment({ sink }) {
  const TENANTS = (window.PIPELINE_TENANTS) || [
    { id: "acme",    label: "acme" },
    { id: "globex",  label: "globex" },
    { id: "initech", label: "initech" },
  ];
  const singleTenant = window.MULTI_TENANT_DEPLOYMENT === false;
  const initial = sink.assignedTenant
    || (sink.scope === "global" ? "__global__" : TENANTS[0].id);
  const [draft, setDraft] = React.useState(initial);
  const [busy, setBusy]   = React.useState(false);
  const [last, setLast]   = React.useState(initial);
  if (singleTenant) return null;
  const dirty = draft !== last;
  const apply = () => {
    setBusy(true);
    setTimeout(() => {
      sink.assignedTenant = draft;
      sink.scope = draft === "__global__" ? "global" : "tenant";
      setLast(draft);
      setBusy(false);
    }, 400);
  };
  return (
    <div className="tenant-assign">
      <div className="tenant-assign-row">
        <label htmlFor={"tenant-assign-" + sink.id}>Tenant</label>
        <select id={"tenant-assign-" + sink.id}
                value={draft}
                disabled={busy}
                onChange={(e) => setDraft(e.target.value)}>
          <option value="__global__">(global · shared across all tenants)</option>
          {TENANTS.map((t) => (
            <option key={t.id} value={t.id}>{t.label}</option>
          ))}
        </select>
        <button type="button" className="action-btn primary"
                disabled={!dirty || busy}
                onClick={apply}
                title={dirty
                  ? "Apply the new tenant assignment. Pipelines that pushed into the old assignment will need a hot-reload."
                  : "No pending change."}>
          {busy ? "Applying…" : "Apply"}
        </button>
      </div>
      <div className="field-help">
        Reassigning a sink moves it out of the current tenant's namespace.
        Pipelines that referenced it under the old tenant will see a
        config drift and need a publish.
      </div>
    </div>
  );
}

window.DetailPanel = DetailPanel;
window.TenantAssignment = TenantAssignment;
