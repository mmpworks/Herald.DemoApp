// api-client.jsx — single REST/SSE client for the Live Viewer.
//
// 2026-05-23 (Tom): the prototype originally fabricated its own logs, fake-toasted
// every server call, and persisted state to localStorage. This file is the real
// surface against the FakeServer (http://localhost:5210). Every other JSX module
// that needs to talk to a server goes through `window.LiveViewerApi` so the
// transport details live in one place. Swapping to a different host (different
// port, different origin, real ServerOSS) is a one-line constant change here.
//
// CORS: the FakeServer wires a fully-permissive dev policy (see
// FakeServerHost.cs — `HeraldFakeServerDevCors`). That lets the JSX served via
// file:// or a local python http.server reach :5210 without preflight hassle.
//
// Endpoints exercised (all live against the FakeServer):
//   GET    /api/logs/recent?count=200                              — warm-start pre-fill
//   GET    /api/logs/stream                                        — SSE live tail
//   POST   /api/logs/incoming                                      — inject NDJSON event(s)
//   GET    /api/tenants/{t}/pipelines/{p}/live-viewer              — hydration snapshot
//   PATCH  /api/tenants/{t}/pipelines/{p}/levels/{id}/style        — level style edit
//   PATCH  /api/tenants/{t}/pipelines/{p}/categories/{id}/style    — category style edit
//   PATCH  /api/tenants/{t}/pipelines/{p}/categories/{id}/active   — category on/off
//   PATCH  /api/tenants/{t}/pipelines/{p}/enrichers/{id}/style     — enricher style edit
//   PATCH  /api/tenants/{t}/pipelines/{p}/enrichers/{id}/active    — enricher on/off
//   PATCH  /api/tenants/{t}/pipelines/{p}/levels/min               — min-level threshold
//   PATCH  /api/tenants/{t}/pipelines/{p}/levels/flight-recorder   — FR threshold + enable
//   POST   /api/tenants/{t}/pipelines/{p}/levels                   — create custom level
//   DELETE /api/tenants/{t}/pipelines/{p}/levels/{id}              — remove level (body carries ETag)
//   POST   /api/tenants/{t}/pipelines/{p}/categories               — create category
//   DELETE /api/tenants/{t}/pipelines/{p}/categories/{id}          — remove category
//   POST   /api/tenants/{t}/pipelines/{p}/enrichers                — create enricher
//   DELETE /api/tenants/{t}/pipelines/{p}/enrichers/{id}           — remove enricher
//   PUT    /api/pipeline/{name}/diagnosticMode                     — simulator toggle
//
// Pipeline catalog + CRUD (Parts 1-4, 2026-05-24):
//   GET    /api/pipeline/catalog                                    — sink kind catalog
//   GET    /api/sinks/{kindKey}/config-schema                       — per-kind config schema
//   GET    /api/pipeline/loggers/catalog                            — programmable-logger catalog
//   POST   /api/tenants/{t}/pipelines/{p}/sinks                     — add sink instance
//   DELETE /api/tenants/{t}/pipelines/{p}/sinks/{sinkId}            — remove sink instance
//   PUT    /api/tenants/{t}/pipelines/{p}/levels                    — consolidated level state

const DEFAULT_BASE_URL = (() => {
  // file:// fallback: the JSX is being opened directly. Hit localhost:5210 explicitly.
  // localhost:8765 (python http.server) likewise: cross-origin to :5210.
  // localhost:5210 (served from FakeServer's own static path, if we ever wire that):
  //   same-origin fetches default to the current location, which is fine.
  if (typeof window === "undefined") return "http://localhost:5210";
  try {
    const params = new URLSearchParams(window.location.search);
    const fromQuery = params.get("apiBase");
    if (fromQuery) return fromQuery.replace(/\/+$/, "");
  } catch (e) { /* ignore — fall through to same-origin */ }
  // Same-origin: the server that served this page also serves the API. The
  // demo auto-ports across 5210–5230, and a per-tenant Pro viewer URL carries
  // no ?apiBase=, so a hardcoded :5210 fallback sends every call to the wrong
  // port when the demo lands on, say, :5217 (silent cross-port failure).
  // Deriving from window.location.origin tracks whatever port served the page.
  if (window.location && window.location.origin) {
    return window.location.origin.replace(/\/+$/, "");
  }
  return "http://localhost:5210";
})();

function scopedUrl(base, tenantId, pipelineId, rest) {
  const t = encodeURIComponent(tenantId);
  const p = encodeURIComponent(pipelineId);
  return `${base}/api/tenants/${t}/pipelines/${p}${rest}`;
}

async function asJson(response) {
  const text = await response.text();
  if (!response.ok) {
    const err = new Error(`${response.status} ${response.statusText}: ${text || "(empty body)"}`);
    err.status = response.status;
    err.body = text;
    throw err;
  }
  if (!text) return null;
  try { return JSON.parse(text); } catch (e) { return text; }
}

// Default style block used when an item is created locally and the server
// doesn't yet know about it (or we don't have a colour). Server LevelStyle
// shape — color is required, rest default.
function defaultStyleBlock(color) {
  return {
    color: color || "#888888",
    bg: null,
    bold: false,
    italic: false,
    underline: false,
    strike: false,
  };
}

// Translate the JSX style flags (held inline on each level/category/enricher
// item) into the server's LevelStyle/CategoryStyle/EnricherStyle shape.
function styleFromItem(item) {
  return {
    color: item.color || "#888888",
    bg: item.bg ? item.bg : null,
    bold: !!item.bold,
    italic: !!item.italic,
    underline: !!item.underline,
    strike: !!item.strike,
  };
}

const LiveViewerApi = {
  baseUrl: DEFAULT_BASE_URL,

  /**
   * Pull a warm-start snapshot of recent envelopes from the buffer. Returns
   * the canonical Herald envelope shape — the caller is responsible for
   * normalizing them into FeedEvent shape (see normalizeEnvelopeToFeedEvent).
   */
  async getRecentLogs(count) {
    const url = `${this.baseUrl}/api/logs/recent?count=${count || 200}`;
    const res = await fetch(url, { method: "GET" });
    return asJson(res);
  },

  /**
   * Inject ONE synthetic log event into the running pipeline via
   * POST /api/logs/incoming. The endpoint ingests native NDJSON — one canonical
   * Herald envelope per line — so we send a single envelope followed by a
   * newline. The event flows through the real pipeline (it is NOT a UI fake):
   * it is gated on level, may trip the flight recorder, and arrives back on the
   * SSE feed like any other event.
   *
   * Defaults to an Error severity so it trips the flight recorder for the demo.
   * The caller picks the severity; everything else is filled with a sensible
   * test-affordance default. severity rides lowercased to match the wire enum
   * (see levelDisplayName) so the feed maps it to the seeded level row.
   *
   * @param {object} opts - { severity?, message?, category?, tenantId?, pipelineId? }
   * @returns {Promise<object|null>} the server response on success
   */
  async injectTestEvent(opts) {
    const o = opts || {};
    const severity = (o.severity || "error").toLowerCase();
    const envelope = {
      kind: "log",
      severity,
      message: o.message || "Injected test event — tripped from the Live Viewer",
      template: o.message || "Injected test event — tripped from the Live Viewer",
      category: o.category || "system",
      properties: {},
      eventId: `inject-${Date.now()}`,
      schemaVersion: 1,
      timestamp: new Date().toISOString(),
    };
    if (o.tenantId) envelope.tenantId = o.tenantId;
    if (o.pipelineId) envelope.pipelineId = o.pipelineId;
    const url = `${this.baseUrl}/api/logs/incoming`;
    // NDJSON: one JSON object per line, terminated by a newline.
    const res = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/x-ndjson" },
      body: JSON.stringify(envelope) + "\n",
    });
    return asJson(res);
  },

  /**
   * Build (but do not open) an EventSource against /api/logs/stream. The caller
   * owns lifecycle (open, addEventListener, close). Used by app.jsx to attach
   * onmessage/onerror handlers and push parsed events into React state.
   *
   * Pass a `kind` to filter the stream server-side (the stream endpoint
   * supports `?kind=`). The feed passes `"log"` so the server drops
   * config-change frames before they reach the wire — belt-and-suspenders
   * alongside the client-side kind guard in normalizeEnvelopeToFeedEvent.
   */
  openLogStream(kind) {
    const url = kind
      ? `${this.baseUrl}/api/logs/stream?kind=${encodeURIComponent(kind)}`
      : `${this.baseUrl}/api/logs/stream`;
    return new EventSource(url);
  },

  /**
   * Hydrate the Live Viewer state (levels + categories + enrichers + min +
   * flight-recorder priorities) for the named scope. Returns the server's
   * LiveViewerState payload exactly as wired in
   * Herald.RestApi.Contracts/LiveViewer/LiveViewerState.cs.
   */
  async hydrateLiveViewer(tenantId, pipelineId) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/live-viewer");
    const res = await fetch(url, { method: "GET" });
    return asJson(res);
  },

  /** PATCH /levels/{levelId}/style — body is { style: LevelStyle } */
  async setLevelStyle(tenantId, pipelineId, levelId, style) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/levels/${encodeURIComponent(levelId)}/style`);
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ style }),
    });
    return asJson(res);
  },

  /** PATCH /categories/{categoryId}/style — body is { style: CategoryStyle } */
  async setCategoryStyle(tenantId, pipelineId, categoryId, style) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/categories/${encodeURIComponent(categoryId)}/style`);
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ style }),
    });
    return asJson(res);
  },

  /** PATCH /categories/{categoryId}/active — body is { active: bool } */
  async setCategoryActive(tenantId, pipelineId, categoryId, active) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/categories/${encodeURIComponent(categoryId)}/active`);
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ active }),
    });
    return asJson(res);
  },

  /** PATCH /enrichers/{enricherId}/style — body is { style: EnricherStyle } */
  async setEnricherStyle(tenantId, pipelineId, enricherId, style) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/enrichers/${encodeURIComponent(enricherId)}/style`);
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ style }),
    });
    return asJson(res);
  },

  /** PATCH /enrichers/{enricherId}/active — body is { active: bool } */
  async setEnricherActive(tenantId, pipelineId, enricherId, active) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/enrichers/${encodeURIComponent(enricherId)}/active`);
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ active }),
    });
    return asJson(res);
  },

  /** PATCH /levels/min — body is { priority: int|null } */
  async setMinLevel(tenantId, pipelineId, priority) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/levels/min");
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ priority }),
    });
    return asJson(res);
  },

  /** PATCH /levels/flight-recorder — body is { priority: int, enabled: bool } */
  async setFlightRecorder(tenantId, pipelineId, priority, enabled) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/levels/flight-recorder");
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ priority, enabled }),
    });
    return asJson(res);
  },

  /**
   * PATCH /levels/order — push the post-reorder level NAME sequence to the
   * server so the bootstrap JSON on disk reflects the new arrangement.
   *
   * Body shape: { orderedLevelIds: [name, name, ...], expectedETag: "*" }
   *
   *   • `orderedLevelIds` carries the level NAMES (the server's LevelId is
   *     name-bound per project_pipeline_json_bootstrap_chrome_split). The
   *     server renumbers priorities 1..N from this order and rewrites the
   *     bootstrap config's `levels` array on disk.
   *   • `expectedETag` rides as a BARE STRING — both `ETag` and `LevelId`
   *     in the .NET contract have JSON converters that serialize as raw
   *     strings (see StringIdJsonConverters.cs). Wrapping in
   *     `{ value: "..." }` here would 400 against the converter's
   *     reader.GetString() call.
   *   • `'*'` is the canonical match-any placeholder until the SPA wires
   *     real ETag tracking out of the hydrate response (same pattern the
   *     Vue port uses in PanelStack.vue). The FakeServer accepts any
   *     non-empty value through the ETag converter; its constructor
   *     rejects null/empty/whitespace, which is the only real constraint.
   */
  async reorderLevels(tenantId, pipelineId, orderedNames, etag) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/levels/order");
    const res = await fetch(url, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        orderedLevelIds: orderedNames,
        expectedETag: etag || "*",
      }),
    });
    return asJson(res);
  },

  /** PUT /api/pipeline/{name}/diagnosticMode — body is { enabled, speed?, jitter?, customLevelWeight? } */
  async setDiagnosticMode(pipelineName, body) {
    const url = `${this.baseUrl}/api/pipeline/${encodeURIComponent(pipelineName)}/diagnosticMode`;
    const res = await fetch(url, {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
    return asJson(res);
  },

  // ── CRUD: Levels / Categories / Enrichers ────────────────────────────
  // POST a new item or DELETE one. The server persists every successful
  // mutation to disk (per JSON-authority CRUD design, 2026-05-23) and
  // broadcasts an SSE config-change envelope so peer tabs re-hydrate.
  // DELETE carries the list ETag in the body — pull it from the most
  // recent hydrateLiveViewer() result (state.levelsETag.value, etc.) so
  // the optimistic-concurrency check passes.

  /** POST /levels — body is { name, style, insertAtPriority? } */
  async createLevel(tenantId, pipelineId, name, style, insertAtPriority) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/levels");
    const res = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        name,
        style: style || defaultStyleBlock(),
        insertAtPriority: insertAtPriority == null ? null : insertAtPriority,
      }),
    });
    return asJson(res);
  },

  /**
   * DELETE /levels/{levelId} — body is { expectedETag: "..." }.
   *
   * `expectedETag` rides as a BARE STRING. The .NET `ETag` type has a JSON
   * converter (StringIdJsonConverters.cs:37-42) that reads via
   * `reader.GetString()`; wrapping in `{ value: "..." }` here 400s at the
   * deserializer. Matches the wire shape `reorderLevels` already uses.
   *
   * Pass the raw ETag value from the most-recent hydrateLiveViewer()
   * result — `state.levelsETag.value` unwrapped at the call site (see
   * settings-dialog.jsx's rehydrateFromServer).
   */
  async deleteLevel(tenantId, pipelineId, levelId, levelsETagValue) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/levels/${encodeURIComponent(levelId)}`);
    const res = await fetch(url, {
      method: "DELETE",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ expectedETag: levelsETagValue }),
    });
    return asJson(res);
  },

  /** POST /categories — body is { name, style, active } */
  async createCategory(tenantId, pipelineId, name, style, active) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/categories");
    const res = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        name,
        style: style || defaultStyleBlock(),
        active: active == null ? true : !!active,
      }),
    });
    return asJson(res);
  },

  /**
   * DELETE /categories/{categoryId} — body is { expectedETag: "..." }.
   * Bare-string ETag, same reason as deleteLevel above.
   */
  async deleteCategory(tenantId, pipelineId, categoryId, categoriesETagValue) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/categories/${encodeURIComponent(categoryId)}`);
    const res = await fetch(url, {
      method: "DELETE",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ expectedETag: categoriesETagValue }),
    });
    return asJson(res);
  },

  /** POST /enrichers — body is { name, style, active } */
  async createEnricher(tenantId, pipelineId, name, style, active) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/enrichers");
    const res = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        name,
        style: style || defaultStyleBlock(),
        active: active == null ? true : !!active,
      }),
    });
    return asJson(res);
  },

  /**
   * DELETE /enrichers/{enricherId} — body is { expectedETag: "..." }.
   * Bare-string ETag, same reason as deleteLevel above.
   */
  async deleteEnricher(tenantId, pipelineId, enricherId, enrichersETagValue) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/enrichers/${encodeURIComponent(enricherId)}`);
    const res = await fetch(url, {
      method: "DELETE",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ expectedETag: enrichersETagValue }),
    });
    return asJson(res);
  },

  // ── Pipeline catalog + CRUD (Parts 1-4, 2026-05-24) ─────────────────

  /**
   * GET /api/pipeline/catalog — flat list of available sink kinds.
   * Response: { entries: [{ kindKey, displayName, category, packageId,
   *   minimumEdition, loaded, installHint? }] }
   */
  async getSinkCatalog() {
    const url = `${this.baseUrl}/api/pipeline/catalog`;
    const res = await fetch(url, { method: "GET" });
    return asJson(res);
  },

  /**
   * GET /api/sinks/{kindKey}/config-schema — lazy-load config schema for
   * a specific sink kind. Response: { kindKey, displayName, capabilityYaml?,
   * formSchema? }
   */
  async getSinkConfigSchema(kindKey) {
    const url = `${this.baseUrl}/api/sinks/${encodeURIComponent(kindKey)}/config-schema`;
    const res = await fetch(url, { method: "GET" });
    return asJson(res);
  },

  /**
   * POST /sinks — add a sink instance to the pipeline.
   * Body: { kindKey, name?, config? }
   * Response: 201 + SinkInstance
   */
  async addSink(tenantId, pipelineId, kindKey, name, config) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/sinks");
    const body = { kindKey };
    if (name) body.name = name;
    if (config && Object.keys(config).length > 0) body.config = config;
    const res = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
    return asJson(res);
  },

  /**
   * DELETE /sinks/{sinkId} — remove a sink instance.
   * Response: 204
   */
  async removeSink(tenantId, pipelineId, sinkId) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId,
      `/sinks/${encodeURIComponent(sinkId)}`);
    const res = await fetch(url, { method: "DELETE" });
    if (!res.ok) {
      const text = await res.text();
      const err = new Error(`${res.status} ${res.statusText}: ${text || "(empty body)"}`);
      err.status = res.status;
      throw err;
    }
    return null;
  },

  /**
   * GET /api/pipeline/loggers/catalog — programmable-logger catalog.
   * Response: [{ kindKey, displayName, description, help,
   *   minimumEdition, loaded, configSchema: [{ name, fieldType,
   *   defaultValue, description, required, options?, help }] }]
   */
  async getLoggerCatalog() {
    const url = `${this.baseUrl}/api/pipeline/loggers/catalog`;
    const res = await fetch(url, { method: "GET" });
    return asJson(res);
  },

  /**
   * PUT /levels — consolidated level state. Replaces the per-verb
   * endpoints (POST create, DELETE remove, PATCH order, PATCH min) with
   * one atomic "here's the desired state" call.
   *
   * Request:  { levels: [...names], minimumLevel: "name", expectedETag?: "..." }
   * Response: { levels: [...names], minimumLevel: "resolvedName", eTag: "..." }
   *
   * Auto-rebind: if minimumLevel isn't in the levels array, the server
   * resolves to the last entry and returns the resolved name.
   */
  async putLevelState(tenantId, pipelineId, levels, minimumLevel, etag) {
    const url = scopedUrl(this.baseUrl, tenantId, pipelineId, "/levels");
    const body = { levels, minimumLevel };
    if (etag) body.expectedETag = etag;
    const res = await fetch(url, {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
    return asJson(res);
  },
};

// ── Envelope normalization ────────────────────────────────────────────
// The server emits the canonical Herald envelope shape:
//   { kind, severity, message, template, category, properties,
//     eventId, schemaVersion, timestamp, tenantId, pipelineId }
//
// The JSX feed renders against the prototype's FeedEvent shape:
//   { id (number, monotonic), t (ms-since-epoch), level (display name),
//     category, parts ([string|{kind,name,text}]), msg }
//
// `parts` is the renderer's structured colourised message. We rebuild it
// from `template` + `properties`: every `{Name}` token becomes an enricher
// segment with that property's value, and the leading category phrase
// becomes a category segment. When no template is available we fall back
// to a single plain string of `message`.

// Positional capture group (group 1) instead of named (?<name>\w+).
// The user's coding rule prefers named groups, but Babel-in-browser's
// transformation can leave `m.groups` undefined in some host engines —
// and a missing `m.groups.name` reads as "Cannot read properties of
// undefined (reading 'name')". Phase 2 (Vite + real build) will be free
// to switch back to named groups; the prototype stays on positional
// so it can't trip on a transformer/runtime edge case.
const TEMPLATE_TOKEN_RE = /\{(\w+)\}/g;

// Sentinel for a log event that arrived with no severity. Per Steve's gating
// contract a real log always has a level (level-less input is rejected at
// ingest), so this should never appear in practice — but if it does, we
// render it as an explicit muted anomaly instead of silently relabeling it
// "Information." That silent relabel is exactly what masked the reject-worthy
// config-change frame before the kind guard above.
const NO_LEVEL_DISPLAY = "(no level)";

function levelDisplayName(severity) {
  if (typeof severity !== "string" || severity.length === 0) return NO_LEVEL_DISPLAY;
  // The wire uses lowercased enum names — "information", "debug", etc.
  // Capitalise the first letter so the levels store lookup (which matches
  // on the seeded display name, e.g. "Information") works.
  return severity[0].toUpperCase() + severity.slice(1);
}

function snakeFromPascal(name) {
  // `OrderId` → `order_id`, `IpAddress` → `ip_address`. Used to match
  // template enricher tokens (PascalCase on the wire) against the JSX
  // enrichers panel ids/names (snake_case in DEFAULT_ENRICHERS).
  return name
    .replace(/([A-Z]+)([A-Z][a-z])/g, "$1_$2")
    .replace(/([a-z\d])([A-Z])/g, "$1_$2")
    .toLowerCase();
}

function lookupPropertyCaseInsensitive(props, name) {
  if (!props || typeof props !== "object") return undefined;
  if (Object.prototype.hasOwnProperty.call(props, name)) return props[name];
  // Server may camelCase the property bag while the template uses PascalCase
  // (Order{OrderId} → properties.orderId). Try lowercase + first-letter-lower.
  const lower = name[0].toLowerCase() + name.slice(1);
  if (Object.prototype.hasOwnProperty.call(props, lower)) return props[lower];
  const snake = snakeFromPascal(name);
  if (Object.prototype.hasOwnProperty.call(props, snake)) return props[snake];
  return undefined;
}

let _idSeq = 0;
function nextNumericId(eventId) {
  // Prefer the trailing digits of the eventId so band-key math stays
  // monotonic with the server's published sequence (events arrive
  // `demo-1`, `demo-2`, …). Fall back to a local counter for events
  // that don't follow that pattern.
  const m = /(\d+)$/.exec(eventId || "");
  if (m) return Number(m[1]);
  _idSeq += 1;
  return _idSeq;
}

function buildPartsFromTemplate(template, properties, category) {
  // Plain runs become strings; {Name} tokens become enricher segments
  // valued from `properties[Name]`. If a template is missing we return
  // [string-of-rendered-message] so the feed still renders something.
  const out = [];
  if (typeof template !== "string" || template.length === 0) {
    return null;
  }
  let last = 0;
  const re = new RegExp(TEMPLATE_TOKEN_RE.source, "g");
  let m;
  while ((m = re.exec(template))) {
    if (m.index > last) out.push(template.slice(last, m.index));
    const name = m[1];
    const value = lookupPropertyCaseInsensitive(properties, name);
    out.push({
      kind: "enricher",
      name: snakeFromPascal(name),
      text: value == null ? name : String(value),
    });
    last = m.index + m[0].length;
  }
  if (last < template.length) out.push(template.slice(last));
  // Prepend a category segment so the renderer can colourize the topic.
  if (category) {
    out.unshift({ kind: "category", name: category, text: `[${category}] ` });
  }
  return out;
}

// Read whether the wire envelope carries the Demo license watermark. The Pro
// LicenseModeEnricher stamps `LicenseTier: "Demo"` into `properties{}`; the
// server camelCases the key to `licenseTier`. Case-insensitive on both the key
// and the value, and guard-safe on an odd properties bag (never throws — per
// the defensive-programming direction). Pure. Mirrors pro/demo-badge.jsx's
// readLicenseTier/isDemoEvent so the feed and the Pro admin agree.
function readDemoTier(properties) {
  if (!properties || typeof properties !== "object") return false;
  let tier = null;
  if (typeof properties.licenseTier === "string") tier = properties.licenseTier;
  else if (typeof properties.LicenseTier === "string") tier = properties.LicenseTier;
  else {
    for (const key in properties) {
      if (Object.prototype.hasOwnProperty.call(properties, key)
          && key.toLowerCase() === "licensetier"
          && typeof properties[key] === "string") {
        tier = properties[key];
        break;
      }
    }
  }
  return tier != null && tier.toLowerCase() === "demo";
}

function normalizeEnvelopeToFeedEvent(env) {
  if (!env || typeof env !== "object") return null;
  // Only `kind:"log"` becomes a feed row. The live SSE stream also carries
  // `config-change` frames — a legit cross-tab re-hydration signal of a
  // DIFFERENT kind (no level/template/message). Without this guard a
  // config-change frame normalized into a blank row and levelDisplayName("")
  // mislabeled it "Information." The warm-start GET is already kind=log
  // filtered server-side; this guard covers the live stream. We accept a
  // missing kind defensively (older envelopes / fixtures had none) but
  // reject any explicit non-log kind.
  if (env.kind && env.kind !== "log") return null;
  // Skip anything missing eventId/timestamp.
  if (typeof env.eventId !== "string") return null;
  if (typeof env.timestamp !== "string") return null;
  const ts = Date.parse(env.timestamp);
  if (Number.isNaN(ts)) return null;
  const level = levelDisplayName(env.severity);
  const category = typeof env.category === "string" ? env.category : null;
  const parts = buildPartsFromTemplate(env.template, env.properties, category)
    || [typeof env.message === "string" ? env.message : ""];
  const msg = parts.map((p) => (typeof p === "string" ? p : p.text)).join("");
  // enricher-contributed fields ride in a distinct `enrichers{}` object on the
  // wire (separate from `properties{}`). Keys arrive PRE-SNAKED
  // (machine_name, correlation_id, ...) — they are the enricher panel id/name
  // AND the chrome key, so we carry them through verbatim. NO snakeFromPascal
  // transform here: that helper is only for inline template tokens (PascalCase
  // on the wire). The feed renders these in a per-row TAIL region (log-feed),
  // not inline — they are tail data, not message-template tokens.
  const enricherFields = (env.enrichers && typeof env.enrichers === "object")
    ? env.enrichers
    : {};
  return {
    id: nextNumericId(env.eventId),
    t: ts,
    level,
    category,
    parts,
    msg,
    enricherFields,
    // Demo watermark flag (Wave-3 piece 3, Nancy 2026-05-26). In demo mode the
    // Pro LicenseModeEnricher stamps a `LicenseTier: "Demo"` property; the
    // server camelCases it to `licenseTier`. It rides in `properties{}` (NOT
    // `enrichers{}`). We read it inline here so api-client.jsx stays
    // self-contained — the Live Viewer page does not load the pro/ modules.
    // The richer DemoBadge reader (pro/demo-badge.jsx) mirrors this logic for
    // the Pro admin surface.
    demo: readDemoTier(env.properties),
    // Keep the originals on the catch-all for any downstream UI.
    eventId: env.eventId,
    timestamp: env.timestamp,
  };
}

// ── Enricher field-name discovery ─────────────────────────────────────
// The Enrichers panel highlights a field by EXACT snake field-name. Free
// text that matches no field tints nothing — a silent trap. To make adding
// an enricher a pick, not a spelling test, we derive the field-names that
// are actually flowing in the current feed buffer. Two sources, both already
// on each normalized feed event:
//
//   • Inline template fields — `parts` segments with kind "enricher". Their
//     `.name` is the snake field-name (order_id, invoice_id, …) and `.text`
//     is the rendered value, which makes a perfect sample to show the
//     operator ("invoice_id — inv-968779").
//   • Tail enricher fields — the `enricherFields` keys wired for the tail
//     region (machine_name, process_id, …), already snake-cased on the wire.
//
// Pure + buffer-scoped so it stays honest: it reflects exactly what's been
// seen. The most-RECENT sample wins (we walk newest-first), so the value
// beside each field-name is fresh. Returns a sorted array of
// { name, sampleValue } — sorting keeps the pick-list stable as the buffer
// churns rather than reshuffling on every new event.
function collectEnricherFieldCandidates(logs) {
  if (!Array.isArray(logs) || logs.length === 0) return [];
  const samples = new Map(); // name → most-recent sample value (string)
  // Walk newest-first so the first value we record for a name is the freshest.
  for (let i = logs.length - 1; i >= 0; i--) {
    const log = logs[i];
    if (!log) continue;
    if (Array.isArray(log.parts)) {
      for (const p of log.parts) {
        if (p && p.kind === "enricher" && typeof p.name === "string"
            && !samples.has(p.name)) {
          samples.set(p.name, p.text == null ? "" : String(p.text));
        }
      }
    }
    const fields = log.enricherFields;
    if (fields && typeof fields === "object") {
      for (const key in fields) {
        if (Object.prototype.hasOwnProperty.call(fields, key) && !samples.has(key)) {
          samples.set(key, fields[key] == null ? "" : String(fields[key]));
        }
      }
    }
  }
  return Array.from(samples.entries())
    .map(([name, sampleValue]) => ({ name, sampleValue }))
    .sort((a, b) => a.name.localeCompare(b.name));
}

window.LiveViewerApi = LiveViewerApi;
window.normalizeEnvelopeToFeedEvent = normalizeEnvelopeToFeedEvent;
window.collectEnricherFieldCandidates = collectEnricherFieldCandidates;
window.styleFromItemToServer = styleFromItem;
window.defaultStyleBlock = defaultStyleBlock;
// Shared so the feed can recognise + style the no-severity anomaly row
// (the JSX modules load as separate scripts onto window — no imports).
window.NO_LEVEL_DISPLAY = NO_LEVEL_DISPLAY;
