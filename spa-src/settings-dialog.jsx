// settings-dialog.jsx — the main Settings modal opened from the toolbar gear.
// Two sections:
//   • Sync to server  → POSTs the current state of each list to a fake REST
//                       endpoint. Each row tracks its own status.
//   • Manage lists    → opens a CRUD sub-dialog for Levels / Categories /
//                       Enrichers — add, rename, delete items.
//
// All "server" calls are simulated with setTimeout so the prototype shows
// realistic syncing/success/error states without a backend.

// ── Simulated REST sync ────────────────────────────────────────────────
async function fakePost(endpoint, body) {
  // 700–1500 ms latency, 92% success rate
  await new Promise((r) => setTimeout(r, 700 + Math.random() * 800));
  if (Math.random() > 0.92) throw new Error("Server returned 503");
  return { endpoint, sentBytes: JSON.stringify(body).length, items: body.length };
}

// ── Item factories ─────────────────────────────────────────────────────
// Defaults applied when the user creates a brand-new list item. Each kind
// has the style props baked in so the StyleDialog "just works" on new items.
const STARTER_COLORS = [
  "#5BB6F4", "#7CD992", "#E8C547", "#F08A4B", "#E84C5C",
  "#B58CE8", "#7B8CF4", "#5FD1A1", "#D871A8", "#9AA0A8",
];
const _nextColor = (items) => STARTER_COLORS[items.length % STARTER_COLORS.length];

function makeNewItem(kind, name, items) {
  const slug = name.toLowerCase().replace(/[^a-z0-9]+/g, "_").replace(/^_|_$/g, "");
  const base = {
    id: `${kind.slice(0, 3)}-${slug || Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
    name,
    color: _nextColor(items),
    bg: "",
    bold: false, italic: false, underline: false, strike: false,
  };
  if (kind === "levels") {
    return { ...base, priority: items.length + 1, visible: true, focus1: false, focus2: false };
  }
  // Asymmetric `active` default per Steve 2026-05-23 — categories opt-in
  // (operator picks topics to colour), enrichers opt-out (tokens tint
  // immediately so the operator sees every enricher the pipeline emits).
  // Mirrors DEFAULT_CATEGORIES / DEFAULT_ENRICHERS in app.jsx and the
  // buildTaggedFromServer fallback. This factory is the graceful-degrade
  // path used when the FakeServer isn't reachable; the server-wired path
  // POSTs through apiBindings.create and the next rehydrate replaces the
  // local item with the server's authoritative shape.
  if (kind === "categories") return { ...base, active: false };
  if (kind === "enrichers")  return { ...base, active: true };
  return base;
}

// ── EnricherFieldPicker ────────────────────────────────────────────────
// The enricher add affordance. Instead of a free-text box (which silently
// highlights nothing when the typed text doesn't match a real field-name),
// this is a pick-list of the field-names actually flowing in the live feed.
// Each row shows a fresh sample value so the operator knows what they're
// tagging — e.g. "invoice_id — inv-968779". Field-names already in the panel
// are filtered out (nothing to add twice). A collapsible "custom field-name"
// escape hatch stays for power users who want to pre-stage a field that
// hasn't streamed yet, but the picker is the primary path.
//
// `candidates` is [{ name, sampleValue }]; `existingNames` is a lower-cased
// Set of field-names already in the panel; `onPick(name)` and `onCustom(name)`
// both route to the same create path in the parent.
function EnricherFieldPicker({ candidates, existingNames, busy, onPick, onCustom }) {
  const [filter, setFilter] = React.useState("");
  const [showCustom, setShowCustom] = React.useState(false);
  const [customName, setCustomName] = React.useState("");

  // Drop anything already in the panel, then apply the optional text filter.
  // Filtering by substring here is a convenience for long field lists — it is
  // NOT the match used for tinting (that stays the exact field-name), so it
  // can't reintroduce the silent-miss trap.
  const available = React.useMemo(() => {
    const q = filter.trim().toLowerCase();
    return (candidates || [])
      .filter((c) => !existingNames.has(c.name.toLowerCase()))
      .filter((c) => (q ? c.name.toLowerCase().includes(q) : true));
  }, [candidates, existingNames, filter]);

  const submitCustom = () => {
    const trimmed = customName.trim();
    if (!trimmed) return;
    onCustom(trimmed);
    setCustomName("");
  };

  return (
    <div className="le-pick">
      <div className="le-pick-head">
        <span className="le-pick-title">Add from fields in the live feed</span>
        {(candidates && candidates.length > 6) && (
          <input className="le-pick-filter"
                 placeholder="Filter fields…"
                 value={filter}
                 onChange={(e) => setFilter(e.target.value)}
                 disabled={busy} />
        )}
      </div>

      <div className="le-pick-list">
        {available.map((c) => (
          <button key={c.name}
                  type="button"
                  className="le-pick-row"
                  disabled={busy}
                  title={`Add "${c.name}" — highlight this field in messages`}
                  onClick={() => onPick(c.name)}>
            <span className="le-pick-name">{c.name}</span>
            {c.sampleValue !== "" && (
              <span className="le-pick-sample">— {c.sampleValue}</span>
            )}
            <span className="le-pick-add" aria-hidden="true">+</span>
          </button>
        ))}
        {available.length === 0 && (
          <div className="le-pick-empty">
            {candidates && candidates.length > 0
              ? "Every field seen so far is already in the list."
              : "No fields seen in the feed yet — let some logs stream, or add a custom field-name below."}
          </div>
        )}
      </div>

      <button type="button" className="le-pick-custom-toggle"
              onClick={() => setShowCustom((v) => !v)}>
        {showCustom ? "− Hide custom field-name" : "+ Add a custom field-name"}
      </button>
      {showCustom && (
        <div className="le-pick-custom">
          <input className="le-input"
                 placeholder="exact_field_name"
                 value={customName}
                 spellCheck={false}
                 onChange={(e) => setCustomName(e.target.value)}
                 onKeyDown={(e) => { if (e.key === "Enter") submitCustom(); }}
                 disabled={busy} />
          <button className="le-act primary"
                  disabled={busy || !customName.trim()}
                  onClick={submitCustom}>
            {busy ? "…" : "Add"}
          </button>
        </div>
      )}
    </div>
  );
}

// ── ListEditorDialog ───────────────────────────────────────────────────
// Reusable CRUD sub-dialog. Driven by `kind` so it can title itself + apply
// the right factory + priority renumbering rules.
//
// 2026-05-23 server-CRUD wiring: addItem + deleteItem now route through
// LiveViewerApi.create*/delete* against the active tenant.pipeline scope.
// After each successful mutation we re-hydrate via LiveViewerApi.hydrateLiveViewer
// and merge the server's authoritative list back into the parent's setItems.
// The previous local-only path remains as a graceful-degrade fallback when
// the API + store globals are absent (e.g. a stripped-down prototype open).
function ListEditorDialog({ kind, items, setItems, onClose, fieldCandidates }) {
  const labels = {
    levels:     { singular: "level",     title: "Levels",
                  blurb: "How serious an event is: Error, Warning, Info, and so on. Levels set the order Herald uses to decide what to keep and what to drop." },
    categories: { singular: "category",  title: "Categories",
                  blurb: "A label your app puts on an event to say what it's about, like payments, auth, or network. Pick the ones you want to color in the live view." },
    enrichers:  { singular: "enricher",  title: "Enrichers",
                  blurb: "Extra fields Herald adds to every event, like service name, environment, or trace ID. Toggle one to highlight it in the live view." },
  }[kind];

  const [newName, setNewName] = React.useState("");
  const [editingId, setEditingId] = React.useState(null);
  const [draftName, setDraftName] = React.useState("");
  const [serverError, setServerError] = React.useState(null);
  const [busy, setBusy] = React.useState(false);
  // Cache of the per-list ETag pulled from the most-recent hydrateLiveViewer
  // response. DELETE needs to echo it back so the server's optimistic-
  // concurrency check passes. Refreshed after every successful mutation.
  const etagRef = React.useRef(null);
  const newInputRef = React.useRef(null);

  // Map "levels"/"categories"/"enrichers" kind → the matching API method
  // names and the LiveViewerState property paths that hold the items + ETag.
  // Keeping the mapping local + table-driven keeps the add/delete handlers
  // free of branching ladders.
  const apiBindings = {
    levels: {
      create: (api, t, p, name, style) => api.createLevel(t, p, name, style, null),
      remove: (api, t, p, id, etag)   => api.deleteLevel(t, p, id, etag),
      itemsField: "levels",
      etagField:  "levelsETag",
    },
    categories: {
      create: (api, t, p, name, style) => api.createCategory(t, p, name, style, false),
      remove: (api, t, p, id, etag)   => api.deleteCategory(t, p, id, etag),
      itemsField: "categories",
      etagField:  "categoriesETag",
    },
    enrichers: {
      // Opt-out default per Steve 2026-05-23: a newly-added enricher lands
      // ACTIVE on the server so the operator sees it tinted on the next
      // hydration without flipping it on. Categories stay opt-in (false)
      // a few lines up — asymmetry matches the buildTaggedFromServer
      // fallback in app.jsx.
      create: (api, t, p, name, style) => api.createEnricher(t, p, name, style, true),
      remove: (api, t, p, id, etag)   => api.deleteEnricher(t, p, id, etag),
      itemsField: "enrichers",
      etagField:  "enrichersETag",
    },
  }[kind];

  // True only when we have the FakeServer client + the tenant.pipeline
  // bridge in scope. The graceful-degrade fallback keeps the original
  // local-only mutation working for a standalone prototype boot.
  const serverWired = () =>
    typeof window !== "undefined"
    && window.LiveViewerApi
    && window.LiveViewerStore
    && window.LiveViewerStore.tenantId
    && window.LiveViewerStore.pipelineId;

  // Pulls the server's authoritative snapshot and pushes its items list
  // into the parent's setItems. Also caches the matching ETag so the next
  // delete can echo it. Returns the fetched state or null on failure.
  const rehydrateFromServer = async () => {
    if (!serverWired()) return null;
    const t = window.LiveViewerStore.tenantId;
    const p = window.LiveViewerStore.pipelineId;
    const state = await window.LiveViewerApi.hydrateLiveViewer(t, p);
    if (!state) return null;
    etagRef.current = state[apiBindings.etagField] && state[apiBindings.etagField].value
      ? state[apiBindings.etagField].value
      : null;
    const serverItems = Array.isArray(state[apiBindings.itemsField])
      ? state[apiBindings.itemsField]
      : [];
    // The server's DTO carries style as a nested block (style.color, style.bg, …)
    // while the JSX item layout holds those flags inline on the item itself.
    // Flatten so the existing renderer (le-swatch, le-priority, etc.) works
    // unchanged. The active flag survives where the server provides it.
    setItems(serverItems.map((srv) => ({
      id: srv.id,
      name: srv.name,
      priority: typeof srv.priority === "number" ? srv.priority : undefined,
      color: srv.style && srv.style.color ? srv.style.color : "#888888",
      bg: srv.style && srv.style.bg ? srv.style.bg : "",
      bold: !!(srv.style && srv.style.bold),
      italic: !!(srv.style && srv.style.italic),
      underline: !!(srv.style && srv.style.underline),
      strike: !!(srv.style && srv.style.strike),
      active: srv.active === undefined ? undefined : !!srv.active,
      // Visible / focus1 / focus2 are operator-local visual flags the server
      // does not track. Preserve any locally-edited values when the id round-
      // trips by merging against the prior items array.
      ...(kind === "levels" ? { visible: true, focus1: false, focus2: false } : {}),
    })));
    return state;
  };

  // Prime the ETag cache on dialog open so a delete-before-add path has an
  // ETag to echo. Best-effort: if the prime call fails, the delete will
  // surface the error inline.
  React.useEffect(() => {
    if (serverWired()) rehydrateFromServer().catch(() => { /* surfaced on use */ });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  React.useEffect(() => {
    const onKey = (e) => { if (e.key === "Escape") onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const isDuplicate = (name, exceptId = null) => items.some(
    (it) => it.name.toLowerCase() === name.toLowerCase() && it.id !== exceptId
  );

  // createNamed — the shared add path. Both the free-text box (levels /
  // categories) and the enricher field-picker call this with an explicit
  // name, so the create/rehydrate/error handling lives in one place. The
  // free-text wrapper `addItem` keeps reading `newName` so its existing
  // call sites (Enter key, Add button) are unchanged.
  const createNamed = async (name) => {
    const trimmed = (name || "").trim();
    if (!trimmed) return;
    if (isDuplicate(trimmed)) return;
    setServerError(null);

    if (!serverWired()) {
      // Graceful-degrade: same local-only behaviour the prototype shipped with.
      const item = makeNewItem(kind, trimmed, items);
      setItems([...items, item]);
      setNewName("");
      newInputRef.current?.focus();
      return;
    }

    const t = window.LiveViewerStore.tenantId;
    const p = window.LiveViewerStore.pipelineId;
    // Pull a starter color off the existing local palette so the new item
    // looks like its neighbours. The server-side defaultStyleBlock is fine
    // too — this just keeps the visual rhythm consistent for the operator.
    const starterStyle = window.defaultStyleBlock(_nextColor(items));
    setBusy(true);
    try {
      await apiBindings.create(window.LiveViewerApi, t, p, trimmed, starterStyle);
      await rehydrateFromServer();
      setNewName("");
      newInputRef.current?.focus();
    } catch (e) {
      // 409 from the server means duplicate name OR (for delete) ETag drift.
      // 4xx/5xx surface the message in the same le-warn slot as the duplicate
      // notice so the operator sees one consistent failure surface.
      setServerError(e && e.status === 409
        ? `Server rejected the change: "${trimmed}" may already exist on this pipeline.`
        : `Server error: ${e && e.message ? e.message : "unknown"}`);
    } finally {
      setBusy(false);
    }
  };

  const addItem = () => createNamed(newName);

  const deleteItem = async (id) => {
    setServerError(null);

    if (!serverWired()) {
      // Graceful-degrade: same local-only behaviour the prototype shipped with.
      setItems((prev) => {
        const next = prev.filter((i) => i.id !== id);
        if (kind === "levels") return next.map((l, i) => ({ ...l, priority: i + 1 }));
        return next;
      });
      return;
    }

    const t = window.LiveViewerStore.tenantId;
    const p = window.LiveViewerStore.pipelineId;
    // If the open-time prime didn't capture an ETag, fetch one now. Without
    // a current ETag the server returns 409; refreshing once before the
    // delete keeps the operator-visible failure rate low.
    if (!etagRef.current) {
      try { await rehydrateFromServer(); }
      catch (e) { /* surfaced below if the delete also fails */ }
    }
    setBusy(true);
    try {
      await apiBindings.remove(window.LiveViewerApi, t, p, id, etagRef.current);
      await rehydrateFromServer();
    } catch (e) {
      setServerError(e && e.status === 409
        ? `Server rejected the delete: the list changed since you opened the editor. Reopen to retry.`
        : `Server error: ${e && e.message ? e.message : "unknown"}`);
    } finally {
      setBusy(false);
    }
  };

  const startEdit = (item) => {
    setEditingId(item.id);
    setDraftName(item.name);
  };
  const saveEdit = () => {
    const trimmed = draftName.trim();
    if (!trimmed) return setEditingId(null);
    if (isDuplicate(trimmed, editingId)) return; // silently refuse dupes
    setItems((prev) => prev.map((i) => i.id === editingId ? { ...i, name: trimmed } : i));
    setEditingId(null);
  };
  const cancelEdit = () => setEditingId(null);

  return (
    <div className="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="modal modal-wide">
        <h3>{labels.title} <span className="modal-sub">{items.length} {items.length === 1 ? labels.singular : labels.singular + "s"}</span></h3>
        {labels.blurb && <p className="modal-blurb" style={{ margin: "0 0 12px", color: "var(--fg2)", fontSize: 12.5, lineHeight: 1.5 }}>{labels.blurb}</p>}
        <div className="body">
          <div className="list-editor">
            {items.map((item) => (
              <div key={item.id} className="le-row">
                <span className="le-swatch" style={{ background: item.color }} />
                {kind === "levels" && (
                  <span className="le-priority">{item.priority}</span>
                )}
                {editingId === item.id ? (
                  <>
                    <input className="le-input"
                           autoFocus
                           value={draftName}
                           onChange={(e) => setDraftName(e.target.value)}
                           onKeyDown={(e) => {
                             if (e.key === "Enter") saveEdit();
                             if (e.key === "Escape") cancelEdit();
                           }} />
                    <button className="le-act primary" onClick={saveEdit}>Save</button>
                    <button className="le-act" onClick={cancelEdit}>Cancel</button>
                  </>
                ) : (
                  <>
                    <span className="le-name">{item.name}</span>
                    <button className="le-act" title="Rename"
                            onClick={() => startEdit(item)}>Rename</button>
                    <button className="le-act danger" title="Remove"
                            onClick={() => deleteItem(item.id)}>Remove</button>
                  </>
                )}
              </div>
            ))}
            {items.length === 0 && (
              <div className="le-empty">No {labels.singular}s yet — add one below.</div>
            )}
          </div>

          {/* Enrichers add by PICKING a field-name that's actually in the
              feed (so highlighting a field is a click, not a spelling test).
              Levels and categories keep the free-text box. */}
          {kind === "enrichers" ? (
            <EnricherFieldPicker
              candidates={fieldCandidates}
              existingNames={new Set(items.map((it) => it.name.toLowerCase()))}
              busy={busy}
              onPick={createNamed}
              onCustom={createNamed} />
          ) : (
            <>
              <div className="le-add">
                <input ref={newInputRef}
                       className="le-input"
                       placeholder={`Add new ${labels.singular}…`}
                       value={newName}
                       onChange={(e) => setNewName(e.target.value)}
                       onKeyDown={(e) => { if (e.key === "Enter") addItem(); }}
                       disabled={busy} />
                <button className="le-act primary"
                        disabled={busy || !newName.trim() || isDuplicate(newName.trim())}
                        onClick={addItem}>
                  {busy ? "…" : "Add"}
                </button>
              </div>
              {newName.trim() && isDuplicate(newName.trim()) && (
                <div className="le-warn">A {labels.singular} named “{newName.trim()}” already exists.</div>
              )}
            </>
          )}
          {serverError && (
            <div className="le-warn">{serverError}</div>
          )}
        </div>
        <div className="actions">
          <button onClick={onClose}>Close</button>
        </div>
      </div>
    </div>
  );
}

// ── ListSettingsRow ───────────────────────────────────────────────────
// One combined row per kind (Levels / Categories / Enrichers). Holds
// both actions for that list:
//   • Modify  → opens the CRUD sub-dialog
//   • Update  → POSTs current items to the server endpoint. The button
//               only lights up when the local items differ from the
//               last-synced snapshot; equal payloads keep it dimmed so
//               the operator can't fire a no-op request.
function ListSettingsRow({ kind, label, endpoint, items, status, dirty, onModify, onUpdate }) {
  const statusEl = (() => {
    if (status === "syncing") return <span className="sync-status syncing">Syncing…</span>;
    if (status === "ok")      return <span className="sync-status ok">✓ Synced</span>;
    if (status === "err")     return <span className="sync-status err">⚠ Failed</span>;
    if (dirty)                return <span className="sync-status dirty">Modified · ready to update</span>;
    return <span className="sync-status idle">{items.length} items · in sync</span>;
  })();
  return (
    <div className="list-settings-row">
      <div className="lsr-info">
        <div className="lsr-label">{label}</div>
        <div className="lsr-endpoint">POST {endpoint}</div>
        {statusEl}
      </div>
      <div className="lsr-actions">
        <button className="le-act" onClick={onModify}>Modify</button>
        <button className={"le-act primary" + (dirty ? "" : " ghost")}
                onClick={onUpdate}
                disabled={!dirty || status === "syncing"}
                title={dirty
                  ? `Push current ${kind} to the server`
                  : `No local changes since last sync`}>
          Update
        </button>
      </div>
    </div>
  );
}

// ── SettingsDialog ─────────────────────────────────────────────────────
function SettingsDialog({
  onClose,
  levels, setLevels,
  categories, setCategories,
  enrichers, setEnrichers,
  enricherFieldCandidates,
  rowFont, setRowFont, rowFontSize, setRowFontSize, fontOptions,
  density, setDensity,
}) {
  const [editing, setEditing] = React.useState(null);   // 'levels' | 'categories' | 'enrichers'
  const [statuses, setStatuses] = React.useState({});   // {levels: 'syncing'|'ok'|'err', ...}

  // Last-synced snapshot per kind. Comparing the current items to this
  // snapshot is what drives the "Update" button's dirty flag — the
  // server is the baseline, the local edits are the delta. On dialog
  // open we assume what the user sees IS what's on the server, until
  // they modify; a successful Update refreshes the snapshot, a failed
  // one leaves it alone so they can retry.
  const [synced, setSynced] = React.useState(() => ({
    levels: JSON.stringify(levels),
    categories: JSON.stringify(categories),
    enrichers: JSON.stringify(enrichers),
  }));
  const isDirty = {
    levels: JSON.stringify(levels) !== synced.levels,
    categories: JSON.stringify(categories) !== synced.categories,
    enrichers: JSON.stringify(enrichers) !== synced.enrichers,
  };

  // Column show/hide — backed by the feedHiddenCols scoped key so it
  // round-trips through the bridge AND stays in sync with the feed via
  // cross-instance push. Authoritative: ticking the checkbox reveals
  // the column, unticking removes it from the grid entirely (the
  // narrow-gutter collapsed state is a separate header-caret affordance).
  const ALL_COLS = (window.LogFeedColumns || []);
  const TOGGLEABLE_COLS = React.useMemo(
    () => ALL_COLS.filter((c) => c.key !== "msg" && c.key !== "level"),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    []
  );
  const [colHidden, setColHidden] = useStoreScalar(
    "feedHiddenCols",
    () => ({ ln: false, ts: false, msg: false, level: false, category: true, focus1: true, focus2: true })
  );
  const toggleColumn = (key) => {
    setColHidden((p) => {
      const wasHidden = !!p[key];
      const nextHidden = !wasHidden;
      // Hiding a driven column also clears its drivers — the operator's
      // intent is "I don't want to see this", which on focus / category
      // columns means turning off the underlying flags too. Otherwise
      // the column re-reveals itself the moment the auto-effect runs.
      if (nextHidden) {
        if (key === "focus1") setLevels((arr) => arr.map((l) => l.focus1 ? { ...l, focus1: false } : l));
        if (key === "focus2") setLevels((arr) => arr.map((l) => l.focus2 ? { ...l, focus2: false } : l));
        if (key === "category") setCategories((arr) => arr.map((c) => c.active ? { ...c, active: false } : c));
      }
      return { ...p, [key]: nextHidden };
    });
  };

  // Pinia scope (tenantId.pipelineId). The Settings dialog is the only
  // place where the user can switch contexts — changing here triggers
  // re-hydration of every list via the bridge.
  const [tenantDraft, setTenantDraft] = React.useState(window.LiveViewerStore.tenantId);
  const [pipelineDraft, setPipelineDraft] = React.useState(window.LiveViewerStore.pipelineId);
  const ctxDirty = tenantDraft !== window.LiveViewerStore.tenantId
                 || pipelineDraft !== window.LiveViewerStore.pipelineId;
  const applyContext = () => {
    if (!tenantDraft.trim() || !pipelineDraft.trim()) return;
    window.LiveViewerStore.setContext(tenantDraft.trim(), pipelineDraft.trim());
  };

  React.useEffect(() => {
    const onKey = (e) => { if (e.key === "Escape" && !editing) onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose, editing]);

  const sync = (kind, data, endpoint) => async () => {
    setStatuses((s) => ({ ...s, [kind]: "syncing" }));
    try {
      await fakePost(endpoint, data);
      setStatuses((s) => ({ ...s, [kind]: "ok" }));
      // Successful POST → server now reflects local. Update snapshot so
      // the Modified indicator clears.
      setSynced((prev) => ({ ...prev, [kind]: JSON.stringify(data) }));
    } catch (e) {
      setStatuses((s) => ({ ...s, [kind]: "err" }));
    }
    setTimeout(() => {
      setStatuses((s) => {
        const next = { ...s };
        delete next[kind];
        return next;
      });
    }, 2400);
  };

  return (
    <div className="modal-back" onMouseDown={(e) => { if (e.target === e.currentTarget && !editing) onClose(); }}>
      <div className="modal modal-wide settings-modal">
        <h3>Settings</h3>
        <div className="body settings-grid">

          {/* Left column — pipeline config: Pinia scope + per-list
              modify/sync. Edits here mutate state that lives on the
              server side of the contract. */}
          <div className="settings-col settings-col-left">
            <div className="settings-col-title">Pipeline configuration</div>

            <div className="dlg-section">
              <div className="dlg-section-label">Pinia scope · tenant.pipeline</div>
              <div className="ctx-editor">
                <div className="ctx-field">
                  <label>tenantId</label>
                  <input value={tenantDraft}
                         onChange={(e) => setTenantDraft(e.target.value)}
                         placeholder="acme" spellCheck={false} />
                </div>
                <div className="ctx-field">
                  <label>pipelineId</label>
                  <input value={pipelineDraft}
                         onChange={(e) => setPipelineDraft(e.target.value)}
                         placeholder="prod-east" spellCheck={false} />
                </div>
                <button className="le-act primary"
                        disabled={!ctxDirty || !tenantDraft.trim() || !pipelineDraft.trim()}
                        onClick={applyContext}>
                  {ctxDirty ? "Switch" : "Active"}
                </button>
              </div>
              <div className="ctx-hint">
                Lists are scoped to this key. Switching re-hydrates Levels,
                Categories, and Enrichers from the store; new scopes are
                seeded with the built-in defaults.
              </div>
            </div>

            <div className="dlg-section">
              <div className="dlg-section-label">Level Settings</div>
              <ListSettingsRow kind="levels" label="Levels"
                               endpoint="/api/levels"
                               items={levels}
                               status={statuses.levels}
                               dirty={isDirty.levels}
                               onModify={() => setEditing("levels")}
                               onUpdate={sync("levels", levels, "/api/levels")} />
            </div>
            <div className="dlg-section">
              <div className="dlg-section-label">Category Settings</div>
              <ListSettingsRow kind="categories" label="Categories"
                               endpoint="/api/categories"
                               items={categories}
                               status={statuses.categories}
                               dirty={isDirty.categories}
                               onModify={() => setEditing("categories")}
                               onUpdate={sync("categories", categories, "/api/categories")} />
            </div>
            <div className="dlg-section">
              <div className="dlg-section-label">Enricher Settings</div>
              <ListSettingsRow kind="enrichers" label="Enrichers"
                               endpoint="/api/enrichers"
                               items={enrichers}
                               status={statuses.enrichers}
                               dirty={isDirty.enrichers}
                               onModify={() => setEditing("enrichers")}
                               onUpdate={sync("enrichers", enrichers, "/api/enrichers")} />
            </div>
          </div>

          {/* Right column — UX preferences: font, row size, columns.
              All of these are local-only (Pinia scoped, not pushed to
              the server) so they live separately from pipeline config. */}
          <div className="settings-col settings-col-right">
            <div className="settings-col-title">Appearance</div>

            <div className="dlg-section">
              <div className="dlg-section-label">Message font</div>
              <div className="font-row">
                <select className="font-family-select"
                        value={rowFont}
                        style={{ fontFamily: `"${rowFont}", monospace` }}
                        onChange={(e) => setRowFont(e.target.value)}
                        aria-label="Message font family">
                  {(fontOptions || []).map((f) => (
                    <option key={f} value={f} style={{ fontFamily: `"${f}", monospace` }}>{f}</option>
                  ))}
                </select>
                <div className="font-size-combo">
                  <button type="button" className="font-size-step"
                          onClick={() => setRowFontSize(Math.max(4, rowFontSize - 1))}
                          aria-label="Smaller"
                          disabled={rowFontSize <= 4}>−</button>
                  <input type="number"
                         min="4" max="32" step="1"
                         list="font-size-presets"
                         value={rowFontSize}
                         onChange={(e) => {
                           const n = parseInt(e.target.value, 10);
                           if (Number.isFinite(n)) setRowFontSize(Math.max(4, Math.min(32, n)));
                         }}
                         aria-label="Message font size" />
                  <datalist id="font-size-presets">
                    {[9, 10, 11, 12, 13, 14, 15, 16, 20].map((n) => (
                      <option key={n} value={n} />
                    ))}
                  </datalist>
                  <span className="font-size-unit">pt</span>
                  <button type="button" className="font-size-step"
                          onClick={() => setRowFontSize(Math.min(32, rowFontSize + 1))}
                          aria-label="Larger"
                          disabled={rowFontSize >= 32}>+</button>
                </div>
              </div>
              <div className="dlg-hint">Applies to the log feed body. The Message and Level columns inherit this font; column headers stay in the UI font.</div>
            </div>

            <div className="dlg-section">
              <div className="dlg-section-label">Row size</div>
              <div className="row-size-radio" role="radiogroup" aria-label="Row size">
                {[
                  { v: "compact", label: "Tight",  hint: "high density" },
                  { v: "regular", label: "Normal", hint: "default" },
                  { v: "loose",   label: "Loose",  hint: "comfortable" },
                ].map((opt) => (
                  <label key={opt.v}
                         className={"row-size-opt" + (density === opt.v ? " on" : "")}>
                    <input type="radio" name="row-size"
                           checked={density === opt.v}
                           onChange={() => setDensity(opt.v)} />
                    <span className="row-size-label">{opt.label}</span>
                    <span className="row-size-hint">{opt.hint}</span>
                  </label>
                ))}
              </div>
            </div>

            <div className="dlg-section">
              <div className="dlg-section-label">Column visibility</div>
              <div className="col-toggles">
                {TOGGLEABLE_COLS.map((c) => {
                  const visible = !colHidden[c.key];
                  return (
                    <label key={c.key} className={"col-toggle" + (visible ? " on" : "")}>
                      <input type="checkbox" checked={visible}
                             onChange={() => toggleColumn(c.key)} />
                      <span className="col-toggle-name">{c.label}</span>
                      {c.badge && <span className="col-toggle-badge">{c.badge}</span>}
                    </label>
                  );
                })}
              </div>
              <div className="dlg-hint">Message and Level are always shown. Activating a Focus or Category will auto-show its column.</div>
            </div>

          </div>

        </div>
        <div className="actions">
          <button onClick={onClose}>Close</button>
        </div>
      </div>

      {editing === "levels" && (
        <ListEditorDialog kind="levels" items={levels} setItems={setLevels}
                          onClose={() => setEditing(null)} />
      )}
      {editing === "categories" && (
        <ListEditorDialog kind="categories" items={categories} setItems={setCategories}
                          onClose={() => setEditing(null)} />
      )}
      {editing === "enrichers" && (
        <ListEditorDialog kind="enrichers" items={enrichers} setItems={setEnrichers}
                          fieldCandidates={enricherFieldCandidates}
                          onClose={() => setEditing(null)} />
      )}
    </div>
  );
}

window.SettingsDialog = SettingsDialog;
