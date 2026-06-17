// pipeline-store.jsx — minimal Pinia-shaped bridge for the Pipeline tab.
//
// Mirrors the Live View's store-bridge.jsx contract: localStorage by
// default, but the host swaps `adapter` to talk to a real Pinia store.
// All state changes round-trip through `notify` and fire a
// `pipelineconfig.*` window event so devtools / replay surfaces stay
// observable.
//
// Wiring guide (Vue/Pinia host):
//
//   import { usePipelineLayoutStore } from '@/stores/pipelineLayout';
//
//   window.PipelineStore.adapter = {
//     get(scopedKey)  { return usePipelineLayoutStore().valueFor(scopedKey); },
//     set(scopedKey, v) { usePipelineLayoutStore().setValueFor(scopedKey, v); },
//   };
//
//   PipelineStore.setContext(route.params.tenantId, route.params.pipelineId);
//
// Default scope is `demo.default` so the prototype works without
// host wiring. Reads `?tenant=&pipeline=` query params on bootstrap.

const _PIPELINE_STORAGE_PREFIX = "pipe:";

const PipelineStore = {
  tenantId: "demo",
  pipelineId: "default",

  adapter: {
    get(scopedKey) {
      try {
        const raw = localStorage.getItem(_PIPELINE_STORAGE_PREFIX + scopedKey);
        return raw ? JSON.parse(raw) : null;
      } catch (e) { return null; }
    },
    set(scopedKey, value) {
      try { localStorage.setItem(_PIPELINE_STORAGE_PREFIX + scopedKey, JSON.stringify(value)); }
      catch (e) { /* quota etc. — silently swallow */ }
    },
  },

  _scope(kind) { return `${this.tenantId}.${this.pipelineId}.${kind}`; },

  setContext(tenantId, pipelineId) {
    if (this.tenantId === tenantId && this.pipelineId === pipelineId) return;
    this.tenantId = tenantId; this.pipelineId = pipelineId;
    window.dispatchEvent(new CustomEvent("pipelineconfig.context-changed", {
      detail: { tenantId, pipelineId },
    }));
  },

  notify(kind, value) {
    const key = this._scope(kind);
    const payload = value instanceof Set ? { __set: true, values: [...value] } : value;
    this.adapter.set(key, payload);
    window.dispatchEvent(new CustomEvent("pipelineconfig.change", {
      detail: { tenantId: this.tenantId, pipelineId: this.pipelineId, kind, value, scoped: key },
    }));
  },

  clearScope() {
    const prefix = _PIPELINE_STORAGE_PREFIX + `${this.tenantId}.${this.pipelineId}.`;
    try {
      const keys = [];
      for (let i = 0; i < localStorage.length; i++) {
        const k = localStorage.key(i);
        if (k && k.startsWith(prefix)) keys.push(k);
      }
      for (const k of keys) localStorage.removeItem(k);
    } catch (e) {}
    window.dispatchEvent(new CustomEvent("pipelineconfig.context-changed", {
      detail: { tenantId: this.tenantId, pipelineId: this.pipelineId, reset: true },
    }));
  },
};

// Bootstrap from URL params so a real host can pass tenant.pipeline in:
try {
  const params = new URLSearchParams(window.location.search);
  const t = params.get("tenant");
  const p = params.get("pipeline");
  if (t) PipelineStore.tenantId = t;
  if (p) PipelineStore.pipelineId = p;
} catch (e) {}

// usePipelineStore — Pair React state with the store. Handles plain
// values AND Sets (serialised as { __set, values }). The factory runs
// only on first load when nothing is stored.
function usePipelineStore(kind, defaultFactory) {
  const read = React.useCallback(() => {
    const key = PipelineStore._scope(kind);
    const stored = PipelineStore.adapter.get(key);
    if (stored != null) {
      if (stored.__set === true && Array.isArray(stored.values)) return new Set(stored.values);
      return stored;
    }
    return typeof defaultFactory === "function" ? defaultFactory() : defaultFactory;
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [kind]);

  const [value, setValue] = React.useState(read);

  React.useEffect(() => {
    const onCtx = () => setValue(read());
    window.addEventListener("pipelineconfig.context-changed", onCtx);
    return () => window.removeEventListener("pipelineconfig.context-changed", onCtx);
  }, [read]);

  const initial = React.useRef(true);
  React.useEffect(() => {
    if (initial.current) { initial.current = false; return; }
    PipelineStore.notify(kind, value);
  }, [kind, value]);

  return [value, setValue];
}

window.PipelineStore = PipelineStore;
window.usePipelineStore = usePipelineStore;
