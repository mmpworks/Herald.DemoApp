// store-bridge.jsx — Pinia-shaped persistence + hydration bridge.
//
// This prototype is React; in production this connects to Pinia. The bridge
// exposes a small API the React app calls on every user action, and lets
// the host swap the `adapter` for a real Pinia store action set without
// touching the rest of the code.
//
// ── Scoped keys (full surface) ──────────────────────────────────────
// Every key is namespaced `<tenantId>.<pipelineId>.<kind>` so different
// tenants/pipelines see their own layouts. Anything the operator can
// change in the UI is captured here — drag-reorder, collapse toggles,
// resize gutters, search strings, filter selections.
//
//   ITEM COLLECTIONS (via useStoreState — fed through `notify(kind, items)`)
//     levels       Level[]      level rows with colour/visible/focus1/focus2/decoration
//     categories   Category[]   category chips with active flag, search-pinned order
//     enrichers    Enricher[]   enricher rules with colour + active flag
//
//   LAYOUT SCALARS (via useStoreScalar — fed through `adapter.set(kind, value)`)
//     // Side-pane lane stack (PanelStack)
//     lanesOrder          string[]              ["levels","categories","enrichers"]
//     lanesFlex           { [id]: number }      flex-grow per lane
//     lanesCollapsed      Set<string>           ids of currently-collapsed lanes
//     // Feed table columns
//     feedColumnOrder     string[]              drag-reorderable column order
//     feedCollapsedCols   { [key]: boolean }    per-column collapse flag
//     // Misc operator state
//     simSpeedCount       number                logs/sec or logs/min target
//     simSpeedMode        "min" | "sec"
//     simulating          boolean               live feed on/off
//
// All Set values are serialised as `{ __set: true, values: [...] }` so they
// round-trip through JSON. The Pinia adapter does not need to know about
// that — useStoreScalar wraps + unwraps for it.
//
// Wiring guide for a Vue/Pinia host:
//
//   import { useLevelsStore, useCategoriesStore, useEnrichersStore,
//            useLayoutStore } from '@/stores';
//
//   window.LiveViewerStore.adapter = {
//     get(scopedKey) {
//       const [tenantId, pipelineId, kind] = scopedKey.split('.');
//       // Item kinds round-trip through their own stores …
//       if (kind === "levels" || kind === "categories" || kind === "enrichers") {
//         const store = { levels: useLevelsStore, categories: useCategoriesStore,
//                         enrichers: useEnrichersStore }[kind]();
//         return store.itemsFor(tenantId, pipelineId);   // [] | null
//       }
//       // … layout scalars live on a single layout store keyed by scope+kind.
//       return useLayoutStore().valueFor(tenantId, pipelineId, kind);
//     },
//     set(scopedKey, value) {
//       const [tenantId, pipelineId, kind] = scopedKey.split('.');
//       if (kind === "levels" || kind === "categories" || kind === "enrichers") {
//         const store = …[kind]();
//         store.replaceItemsFor(tenantId, pipelineId, value);
//       } else {
//         useLayoutStore().setValueFor(tenantId, pipelineId, kind, value);
//       }
//     },
//   };
//
// Set the context once the live feed opens — typically from a route param:
//
//   LiveViewerStore.setContext(route.params.tenantId, route.params.pipelineId);
//
// After that, all React-side edits round-trip through the adapter.

const _STORAGE_PREFIX = "lv:";

const LiveViewerStore = {
  // ── Context ─────────────────────────────────────────────────────────
  // OSS Dashboard rule: tenant = "default", pipeline = "default" (see
  // project_oss_dashboard_scope_rules). The FakeServer's DemoSeeder
  // mirrors its seed onto the "default" tenant exactly so the JSX's
  // hydration GET resolves out of the box. The original "demo" tenant
  // here was a UI-only placeholder; the wire only knows "default".
  tenantId: "default",
  pipelineId: "default",

  // ── Persistence adapter ────────────────────────────────────────────
  // Default impl uses localStorage so the prototype actually persists
  // across reloads. Swap the two methods to talk to Pinia in production.
  adapter: {
    get(scopedKey) {
      try {
        const raw = localStorage.getItem(_STORAGE_PREFIX + scopedKey);
        return raw ? JSON.parse(raw) : null;
      } catch (e) { return null; }
    },
    set(scopedKey, value) {
      try {
        localStorage.setItem(_STORAGE_PREFIX + scopedKey, JSON.stringify(value));
      } catch (e) { /* quota etc. — silently swallow in prototype */ }
    },
  },

  // Internal: scoped key for the active tenant/pipeline.
  _scope(kind) {
    return `${this.tenantId}.${this.pipelineId}.${kind}`;
  },

  // ── Public API ─────────────────────────────────────────────────────

  // Sets the active tenant.pipeline. Fires a `lv:context-changed` event so
  // mounted React components can re-hydrate.
  setContext(tenantId, pipelineId) {
    if (this.tenantId === tenantId && this.pipelineId === pipelineId) return;
    this.tenantId = tenantId;
    this.pipelineId = pipelineId;
    window.dispatchEvent(new CustomEvent("lv:context-changed", {
      detail: { tenantId, pipelineId },
    }));
  },

  // hydrate(kind, defaults):
  //   1. Looks for stored items at the current tenant.pipeline scope.
  //   2. If found, merges them OVER the defaults (per-id), so the user's
  //      stored colors / decorations / active flags win.
  //   3. If NOT found, seeds the store with the defaults so the next open
  //      finds them — this is the "only populate if not already set" rule.
  //
  // Returns the items the React app should initialize state with.
  hydrate(kind, defaults) {
    const key = this._scope(kind);
    const stored = this.adapter.get(key);
    if (Array.isArray(stored) && stored.length > 0) {
      // Merge by id so any new fields added to the defaults still propagate
      // (e.g. a future "active" field on legacy stored items).
      const byId = new Map(stored.map((it) => [it.id, it]));
      // Build a merged array preserving the stored order so user-reordering
      // (drag-to-reorder in the Levels panel) round-trips correctly.
      const seen = new Set();
      const out = [];
      for (const s of stored) {
        const d = defaults.find((x) => x.id === s.id);
        out.push(d ? { ...d, ...s } : s);
        seen.add(s.id);
      }
      // Defaults that exist locally but aren't yet in storage (e.g. a new
      // enricher added to the codebase since last save) get appended.
      for (const d of defaults) if (!seen.has(d.id)) out.push(d);
      return out;
    }
    // Empty store — seed with the full defaults and return them.
    this.adapter.set(key, defaults);
    return defaults;
  },

  // Push the current state up to the store. Called from React effects so
  // every add / remove / rename / colour edit / decoration toggle round-trips.
  notify(kind, items) {
    const key = this._scope(kind);
    this.adapter.set(key, items);
    window.dispatchEvent(new CustomEvent("lv:change", {
      detail: { tenantId: this.tenantId, pipelineId: this.pipelineId, kind, items, scoped: key },
    }));
  },

  // Convenience: clear stored state for the current scope. Useful when
  // testing the "first open" path or when the user wants a reset.
  clearScope() {
    for (const kind of ["levels", "categories", "enrichers"]) {
      try { localStorage.removeItem(_STORAGE_PREFIX + this._scope(kind)); }
      catch (e) {}
    }
    window.dispatchEvent(new CustomEvent("lv:context-changed", {
      detail: { tenantId: this.tenantId, pipelineId: this.pipelineId, reset: true },
    }));
  },
};

// Bootstrap tenant.pipeline from URL params so a real host can pass them in:
//   ?tenant=acme&pipeline=prod-east
try {
  const params = new URLSearchParams(window.location.search);
  const t = params.get("tenant");
  const p = params.get("pipeline");
  if (t) LiveViewerStore.tenantId = t;
  if (p) LiveViewerStore.pipelineId = p;
} catch (e) {}

// ── React hook helpers ───────────────────────────────────────────────
// Pair a piece of React state with the store: hydrates on mount AND on
// every context change, and notifies on every state change.
//
// Usage:
//   const [panelOrder, setPanelOrder] = useStoreState("lanesOrder", DEFAULT_ORDER);
//
// The state is *owned by React* (so all existing components work). The
// store sees both the initial defaults (if empty) and every subsequent
// update — exactly the contract the user described.
//
// NOTE: this is for operator-UX state only (panel order, flex, search).
// Pipeline truth — levels, categories, enrichers, minLevel — does NOT use
// this hook. It hydrates from the server JSON on boot and REPLACES local
// state (see project_pinia_scope_rules.md). Seeding levels from a client
// default here is exactly the pattern that rule forbids.
function useStoreState(kind, defaults) {
  const [items, setItems] = React.useState(() => LiveViewerStore.hydrate(kind, defaults));

  // Re-hydrate when the tenant.pipeline context changes.
  React.useEffect(() => {
    const onCtx = () => setItems(LiveViewerStore.hydrate(kind, defaults));
    window.addEventListener("lv:context-changed", onCtx);
    return () => window.removeEventListener("lv:context-changed", onCtx);
    // `defaults` is captured by hydrate; we intentionally don't rebind on
    // every render so defaults don't churn — caller should pass a stable ref.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [kind]);

  // Push every change to the store. We skip the very first run because the
  // initial state already came from the store (or seeded it).
  const isInitial = React.useRef(true);
  React.useEffect(() => {
    if (isInitial.current) { isInitial.current = false; return; }
    LiveViewerStore.notify(kind, items);
  }, [kind, items]);

  return [items, setItems];
}

window.LiveViewerStore = LiveViewerStore;
window.useStoreState = useStoreState;

// ── useStoreScalar ──────────────────────────────────────────────────
// Pair an arbitrary JSON-serialisable value with the store. Same
// contract as useStoreState but for objects/strings/numbers/Sets.
//
// `defaultFactory` is called only on first load when the store has no
// value yet. Sets serialise as arrays under the hood.
//
//   const [collapsedCols, setCollapsedCols] = useStoreScalar(
//     "feedCollapsedCols",
//     () => ({ ln: false, ts: false, ... })
//   );
//
function useStoreScalar(kind, defaultFactory) {
  const _isSet = React.useRef(false);
  const read = React.useCallback(() => {
    const key = LiveViewerStore._scope(kind);
    const stored = LiveViewerStore.adapter.get(key);
    if (stored != null) {
      if (stored.__set === true && Array.isArray(stored.values)) {
        _isSet.current = true;
        return new Set(stored.values);
      }
      return stored;
    }
    const initial = typeof defaultFactory === "function" ? defaultFactory() : defaultFactory;
    if (initial instanceof Set) _isSet.current = true;
    return initial;
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [kind]);

  const [value, setValue] = React.useState(read);

  React.useEffect(() => {
    const onCtx = () => setValue(read());
    window.addEventListener("lv:context-changed", onCtx);
    return () => window.removeEventListener("lv:context-changed", onCtx);
  }, [read]);

  // Cross-instance sync — when ANY other useStoreScalar bound to the same
  // `kind` writes a new value, we pick it up via the bridge's `lv:change`
  // event. Without this, two components reading the same key
  // (e.g. LogFeed AND SettingsDialog both editing `feedCollapsedCols`)
  // would only see each other's writes after a reload.
  //
  // We deliberately compare by JSON before triggering setState — equal
  // payloads bail, which keeps the natural write-back loop bounded to a
  // single round-trip.
  React.useEffect(() => {
    const onChange = (e) => {
      if (!e.detail || e.detail.kind !== kind) return;
      const next = read();
      setValue((cur) => {
        try {
          const cs = JSON.stringify(cur instanceof Set ? [...cur].sort() : cur);
          const ns = JSON.stringify(next instanceof Set ? [...next].sort() : next);
          if (cs === ns) return cur;
        } catch (e) { /* fall through to setValue */ }
        return next;
      });
    };
    window.addEventListener("lv:change", onChange);
    return () => window.removeEventListener("lv:change", onChange);
  }, [kind, read]);

  const initial = React.useRef(true);
  React.useEffect(() => {
    if (initial.current) { initial.current = false; return; }
    const key = LiveViewerStore._scope(kind);
    const payload = value instanceof Set
      ? { __set: true, values: [...value] }
      : value;
    LiveViewerStore.adapter.set(key, payload);
    window.dispatchEvent(new CustomEvent("lv:change", {
      detail: { tenantId: LiveViewerStore.tenantId, pipelineId: LiveViewerStore.pipelineId, kind, value, scoped: key },
    }));
  }, [kind, value]);

  return [value, setValue];
}

window.useStoreScalar = useStoreScalar;
