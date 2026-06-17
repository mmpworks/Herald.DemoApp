// store-bridge.jsx — Pinia-shaped persistence + hydration bridge.
//
// Same contract as the Live Viewer's bridge so a Vue/Pinia host can plug
// both apps into the same `useXxxStore` actions. Storage is scoped by
// `<tenantId>.<pipelineId>.<kind>` and survives reload via localStorage.
//
// Wiring guide for a Vue/Pinia host:
//
//   import { useTweaksStore, useRecentSessionsStore } from '@/stores';
//
//   window.ComparerStore.adapter = {
//     get(scopedKey) {
//       const [tenantId, pipelineId, kind] = scopedKey.split('.');
//       const store = ({
//         tweaks: useTweaksStore,
//         recent: useRecentSessionsStore,
//       })[kind]();
//       return store.itemsFor(tenantId, pipelineId);    // shape-faithful copy or null
//     },
//     set(scopedKey, value) {
//       const [tenantId, pipelineId, kind] = scopedKey.split('.');
//       const store = …[kind]();
//       store.replaceItemsFor(tenantId, pipelineId, value);
//     },
//   };
//
//   ComparerStore.setContext(route.params.tenantId, route.params.pipelineId);
//
// After that, every tweak change and every session load round-trips
// through the adapter — Pinia DevTools sees it; persistence plugins handle it.

const _STORAGE_PREFIX = "lfc:";

const ComparerStore = {
  // ── Context ─────────────────────────────────────────────────────────
  tenantId: "demo",
  pipelineId: "default",

  // ── Persistence adapter ────────────────────────────────────────────
  // Default impl uses localStorage so the prototype actually persists. In
  // production swap these two methods to call Pinia store actions.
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

  _scope(kind) {
    return `${this.tenantId}.${this.pipelineId}.${kind}`;
  },

  setContext(tenantId, pipelineId) {
    if (this.tenantId === tenantId && this.pipelineId === pipelineId) return;
    this.tenantId = tenantId;
    this.pipelineId = pipelineId;
    window.dispatchEvent(new CustomEvent("lfc:context-changed", {
      detail: { tenantId, pipelineId },
    }));
  },

  // hydrate(kind, defaults):
  //   1. Read stored value at the current scope.
  //   2. If present, merge over defaults (shape-aware):
  //        - Array: merge by `id` and preserve stored order.
  //        - Object: shallow merge — stored keys win.
  //   3. If absent, seed the store with defaults and return them.
  //
  // The "stored values win" rule is what keeps user edits stable across
  // reloads — a freshly-added default field still propagates because new
  // fields on the defaults pass through the merge.
  hydrate(kind, defaults) {
    const key = this._scope(kind);
    const stored = this.adapter.get(key);

    if (Array.isArray(defaults)) {
      if (Array.isArray(stored) && stored.length > 0) {
        const seen = new Set();
        const out = [];
        for (const s of stored) {
          const d = defaults.find((x) => x.id === s.id);
          out.push(d ? { ...d, ...s } : s);
          seen.add(s.id);
        }
        for (const d of defaults) if (!seen.has(d.id)) out.push(d);
        return out;
      }
      this.adapter.set(key, defaults);
      return defaults;
    }

    if (defaults && typeof defaults === "object") {
      if (stored && typeof stored === "object" && !Array.isArray(stored)) {
        return { ...defaults, ...stored };
      }
      this.adapter.set(key, defaults);
      return defaults;
    }

    if (stored != null) return stored;
    this.adapter.set(key, defaults);
    return defaults;
  },

  // Push the current state up to the store. Fires `lfc:change` so other
  // mounted components / Pinia DevTools can react.
  notify(kind, value) {
    const key = this._scope(kind);
    this.adapter.set(key, value);
    window.dispatchEvent(new CustomEvent("lfc:change", {
      detail: { tenantId: this.tenantId, pipelineId: this.pipelineId, kind, value, scoped: key },
    }));
  },

  clearScope() {
    for (const kind of ["tweaks", "recent"]) {
      try { localStorage.removeItem(_STORAGE_PREFIX + this._scope(kind)); }
      catch (e) {}
    }
    window.dispatchEvent(new CustomEvent("lfc:context-changed", {
      detail: { tenantId: this.tenantId, pipelineId: this.pipelineId, reset: true },
    }));
  },
};

// Bootstrap tenant.pipeline from URL params so a real host can pass them in:
//   Logfile Comparer.html?tenant=acme&pipeline=prod-east
try {
  const params = new URLSearchParams(window.location.search);
  const t = params.get("tenant");
  const p = params.get("pipeline");
  if (t) ComparerStore.tenantId = t;
  if (p) ComparerStore.pipelineId = p;
} catch (e) {}

// ── React hook helpers ───────────────────────────────────────────────
// Pair a piece of React state with the store: hydrates on mount AND on
// every context change, and notifies on every state change.
//
//   const [tweaks, setTweaks]   = useStoreState("tweaks", TWEAK_DEFAULTS);
//   const [recent, setRecent]   = useStoreState("recent", []);
//
// The state is *owned by React* so the existing components work unchanged.
// The store sees both the initial defaults (if empty) and every subsequent
// update.
function useStoreState(kind, defaults) {
  const [value, setValue] = React.useState(() => ComparerStore.hydrate(kind, defaults));

  React.useEffect(() => {
    const onCtx = () => setValue(ComparerStore.hydrate(kind, defaults));
    window.addEventListener("lfc:context-changed", onCtx);
    return () => window.removeEventListener("lfc:context-changed", onCtx);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [kind]);

  const isInitial = React.useRef(true);
  React.useEffect(() => {
    if (isInitial.current) { isInitial.current = false; return; }
    ComparerStore.notify(kind, value);
  }, [kind, value]);

  return [value, setValue];
}

// useStoreTweaks — drop-in replacement for the starter's useTweaks that
// adds Pinia round-tripping. Returns `[t, setTweak]` with the same
// signature, so all the existing <Tweak*> controls keep working.
//
// On every change it:
//   1. Updates local React state.
//   2. Pushes the merged object to the Pinia bridge under "tweaks".
//   3. Posts __edit_mode_set_keys to the host so the source EDITMODE block
//      stays in sync — that's what makes a shared prototype reproduce
//      another user's settings, separate from Pinia's per-scope storage.
function useStoreTweaks(defaults) {
  const [values, setValues] = useStoreState("tweaks", defaults);
  const setTweak = React.useCallback((keyOrEdits, val) => {
    const edits = (keyOrEdits && typeof keyOrEdits === "object")
      ? keyOrEdits : { [keyOrEdits]: val };
    setValues((prev) => ({ ...prev, ...edits }));
    try {
      window.parent.postMessage({ type: "__edit_mode_set_keys", edits }, "*");
    } catch (e) {}
    try {
      window.dispatchEvent(new CustomEvent("lfc:tweak-changed", { detail: { edits } }));
    } catch (e) {}
  }, [setValues]);
  return [values, setTweak];
}

window.ComparerStore = ComparerStore;
window.useStoreState = useStoreState;
window.useStoreTweaks = useStoreTweaks;
