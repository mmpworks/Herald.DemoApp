// pipeline-api.jsx — server-driven catalog + CRUD for the Pipeline page.
//
// The SPA has ZERO knowledge of loggers or filter templates.
// It discovers them by requesting the pipeline-scoped components catalog
// from Herald.OSS (via the FakeServer). The server computes `linked` state
// from the pipeline's current chain. The SPA renders unlinked items in the
// left panel and re-fetches after every drag-to-add or delete-from-chain.

var _pipelineApiBase = (function() {
  if (typeof window === "undefined") return "http://localhost:5210";
  try {
    var params = new URLSearchParams(window.location.search);
    var fromQuery = params.get("apiBase");
    if (fromQuery) return fromQuery.replace(/\/+$/, "");
  } catch (e) { /* ignore */ }
  // Same-origin default: the SPA is served by the API host, so track whatever
  // port served the page (the demo auto-ports 5210–5230) instead of a hardcoded
  // literal. At :5210 the origin IS http://localhost:5210, so no regression.
  if (window.location && window.location.origin) {
    return window.location.origin.replace(/\/+$/, "");
  }
  return "http://localhost:5210";
})();

// Default tenant + pipeline for the OSS DemoApp.
var _defaultTenant = "acme";
var _defaultPipeline = "default";

// Resolve the active (tenant, pipeline) scope. The shell passes it via
// ?tenant=/?pipeline= query params (see the dashboard shell's withScope);
// fall back to the DemoApp defaults when they're absent. Exposed on
// PipelineApi so step-config persistence (the Level Filtering Save) can
// address the same scope the rest of the page reads.
function getScope() {
  var t = _defaultTenant;
  var p = _defaultPipeline;
  try {
    var params = new URLSearchParams(window.location.search);
    t = params.get("tenant") || _defaultTenant;
    p = params.get("pipeline") || _defaultPipeline;
  } catch (e) { /* non-browser / no search — keep defaults */ }
  return { tenantId: t, pipelineId: p };
}

// ── JSON fetch helper ────────────────────────────────────────────────

function fetchJson(url) {
  return fetch(url, { method: "GET" }).then(function(res) {
    if (!res.ok) return null;
    return res.text().then(function(text) {
      if (!text) return null;
      try { return JSON.parse(text); } catch (e) { return null; }
    });
  });
}

// ── Components catalog (loggers + filter templates with linked state) ─

/**
 * Fetch the pipeline-scoped components catalog.
 *
 * GET /api/tenants/{t}/pipelines/{p}/components/catalog
 *
 * Returns { loggers: [...] }
 * Each entry carries `linked: true|false` computed server-side from
 * the pipeline's current chain. The SPA renders `linked === false`
 * items in the left panel. (The operator-filter seam was removed
 * server-side, so the catalog no longer carries filterTemplates.)
 */
function fetchComponentsCatalog(tenantId, pipelineId) {
  var t = encodeURIComponent(tenantId || _defaultTenant);
  var p = encodeURIComponent(pipelineId || _defaultPipeline);
  var url = _pipelineApiBase + "/api/tenants/" + t + "/pipelines/" + p + "/components/catalog";
  return fetchJson(url).then(function(data) {
    if (!data) return null;
    return {
      loggers: (data.loggers || []).map(function(e) {
        return {
          id: e.kindKey,
          name: e.displayName || e.kindKey,
          sub: e.description || "",
          icon: resolveIconForKind(e.kindKey),
          tier: e.minimumEdition || "Community",
          linked: !!e.linked,
          description: e.description || "",
          help: e.help || "",
          configSchema: e.configSchema || [],
        };
      }),
    };
  });
}

/**
 * Fetch the sink catalog from GET /api/pipeline/catalog.
 * Sinks don't use the linked model (they're 1..n, no uniqueness rule).
 */
function fetchSinkCatalog() {
  return fetchJson(_pipelineApiBase + "/api/pipeline/catalog").then(function(data) {
    if (!data || !Array.isArray(data.entries)) return null;
    return data.entries.map(function(e) {
      return {
        id: e.kindKey,
        name: e.displayName,
        sub: e.packageId || "",
        icon: resolveIconForKind(e.kindKey),
        tier: e.minimumEdition || "Community",
        domain: e.category || "uncategorised",
        installed: e.loaded !== false,
        packageId: e.packageId || null,
        installHint: e.installHint || null,
      };
    });
  });
}

// ── Icon resolution ──────────────────────────────────────────────────

function resolveIconForKind(kindKey) {
  var lower = (kindKey || "").toLowerCase();
  if (lower.includes("console")) return "console";
  if (lower.includes("file") || lower.includes("writer")) return "file";
  if (lower.includes("http") || lower.includes("otlp")) return "http";
  if (lower.includes("elastic") || lower.includes("opensearch")) return "elastic";
  if (lower.includes("loki")) return "loki";
  if (lower.includes("kafka") || lower.includes("rabbit") || lower.includes("sqs") || lower.includes("nats") || lower.includes("pulsar")) return "kafka";
  if (lower.includes("flight")) return "flight";
  if (lower.includes("filter")) return "filter";
  if (lower.includes("batch")) return "batch";
  if (lower.includes("async")) return "async";
  if (lower.includes("swap")) return "swap";
  if (lower.includes("hotpath") || lower.includes("hot")) return "bolt";
  if (lower.includes("metric")) return "info";
  if (lower.includes("render")) return "render";
  if (lower.includes("fanout") || lower.includes("fan")) return "fanout";
  if (lower.includes("event")) return "render";
  if (lower.includes("windowed") || lower.includes("mean")) return "batch";
  if (lower.includes("frame") || lower.includes("budget")) return "bolt";
  return "plug";
}

// ── Sink CRUD (scoped to tenant.pipeline) ─────────────────────────────

function addSinkInstance(tenantId, pipelineId, kindKey, name, config) {
  var url = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(tenantId) + "/pipelines/" + encodeURIComponent(pipelineId) + "/sinks";
  var body = { kindKey: kindKey };
  if (name) body.name = name;
  if (config && Object.keys(config).length > 0) body.config = config;
  return fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error(res.status + ": " + (text || "(empty)"));
      return text ? JSON.parse(text) : null;
    });
  });
}

function removeSinkInstance(tenantId, pipelineId, sinkId) {
  var url = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(tenantId) + "/pipelines/" + encodeURIComponent(pipelineId) + "/sinks/" + encodeURIComponent(sinkId);
  return fetch(url, { method: "DELETE" }).then(function(res) {
    if (!res.ok && res.status !== 204) {
      return res.text().then(function(text) {
        throw new Error(res.status + ": " + (text || "(empty)"));
      });
    }
    return true;
  });
}

/**
 * Install (load/download) an advertised sink package so its kind becomes
 * available in the running host. This is DOWNLOAD, not USE: it only moves the
 * sink from advertised → loaded in the catalog. It does NOT add the sink to
 * the pipeline — adding + configuring + set-live are separate actions (see
 * project_sink_catalog_model). The catalog is host-wide, so there is no
 * tenant/pipeline scope on this call.
 * POST /api/sinks/{kindKey}/install
 * Returns the updated catalog entry ({ kindKey, displayName, packageId, status }).
 */
function installSink(kindKey) {
  var url = _pipelineApiBase + "/api/sinks/" + encodeURIComponent(kindKey) + "/install";
  return fetch(url, { method: "POST" }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error(res.status + ": " + (text || "(empty)"));
      return text ? JSON.parse(text) : null;
    });
  });
}

/**
 * Set a sink's run state. A newly-added sink starts at "test" (configurable,
 * not emitting); the operator explicitly sets it "live", which triggers the
 * host's hot-swap so the sink starts emitting with no restart. "disabled" is
 * the third state (also not emitting). The server applies the change live and
 * returns the updated sink.
 * PUT /api/tenants/{t}/pipelines/{p}/sinks/{sinkId}  Body: { runState }
 *
 * runState is one of "test" | "live" | "disabled".
 */
function setSinkRunState(tenantId, pipelineId, sinkId, runState) {
  var url = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(tenantId) + "/pipelines/" + encodeURIComponent(pipelineId) + "/sinks/" + encodeURIComponent(sinkId);
  return fetch(url, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ runState: runState }),
  }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error(res.status + ": " + (text || "(empty)"));
      return text ? JSON.parse(text) : null;
    });
  });
}


// ── Logger CRUD (scoped to tenant.pipeline) ──────────────────────────

/**
 * Add a logger to the pipeline's bootstrap.loggers[] array.
 * POST /api/tenants/{t}/pipelines/{p}/loggers
 * Body: { kind: "kindKey" }
 *
 * The server enforces the uniqueness rule (one instance per kind).
 * Returns the created entry on success; rejects on duplicate (409).
 */
function addLoggerInstance(tenantId, pipelineId, kindKey) {
  var url = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(tenantId) + "/pipelines/" + encodeURIComponent(pipelineId) + "/loggers";
  return fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ kind: kindKey }),
  }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error(res.status + ": " + (text || "(empty)"));
      return text ? JSON.parse(text) : null;
    });
  });
}

/**
 * Remove a logger from the pipeline's bootstrap.loggers[] array by kind.
 * DELETE /api/tenants/{t}/pipelines/{p}/loggers/{kind}
 *
 * Idempotent: returns 204 whether the kind existed or not.
 */
function removeLoggerInstance(tenantId, pipelineId, kind) {
  var url = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(tenantId) + "/pipelines/" + encodeURIComponent(pipelineId) + "/loggers/" + encodeURIComponent(kind);
  return fetch(url, { method: "DELETE" }).then(function(res) {
    if (!res.ok && res.status !== 204) {
      return res.text().then(function(text) {
        throw new Error(res.status + ": " + (text || "(empty)"));
      });
    }
    return true;
  });
}

/**
 * Persist a logger's config to the pipeline's bootstrap.
 * PUT /api/tenants/{t}/pipelines/{p}/loggers/{kind}/config
 *
 * Body is the config object for that logger kind. For the Level Filtering
 * step the server accepts { enableSampling, sampleRate } and the catalog
 * GET returns the saved values so the panel shows current config on load.
 *
 * @param {string} tenantId
 * @param {string} pipelineId
 * @param {string} kind - logger kindKey (e.g. "filtering")
 * @param {object} config - config body for that kind
 * @returns {Promise<object|null>} the server response on success
 */
function setLoggerConfig(tenantId, pipelineId, kind, config) {
  var url = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(tenantId) + "/pipelines/" + encodeURIComponent(pipelineId) + "/loggers/" + encodeURIComponent(kind) + "/config";
  return fetch(url, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(config || {}),
  }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error(res.status + ": " + (text || "(empty)"));
      return text ? JSON.parse(text) : null;
    });
  });
}

// ── Pipeline content fetch (chain STEPS from bootstrap JSON) ─────────

/**
 * Fetch the pipeline's bootstrap JSON and construct the STEPS array
 * from its actual content (loggers + sinks). The chain view renders
 * ONLY what's in the JSON — no fictional strategy steps.
 */
function fetchPipelineContent(tenantId, pipelineId) {
  var t = encodeURIComponent(tenantId || _defaultTenant);
  var p = encodeURIComponent(pipelineId || _defaultPipeline);
  var bootstrapUrl = _pipelineApiBase + "/api/tenants/" + t + "/pipelines/" + p;
  // GET /sinks returns the RICH sink instances — each with its config
  // `fields[]` (e.g. live-feed's Endpoint URL), runState, and testMode.
  // The bootstrap's sinks[] only carries {kind,name,enabled,config}, so
  // the detail panel needs the instance fields to render a config form.
  var sinksUrl = bootstrapUrl + "/sinks";
  return Promise.all([fetchJson(bootstrapUrl), fetchJson(sinksUrl)]).then(function(results) {
    var data = results[0];
    var sinkInstances = results[1];
    if (!data || !data.configJson) return null;
    var bootstrap;
    try { bootstrap = JSON.parse(data.configJson); } catch (e) { return null; }
    if (!bootstrap) return null;

    // Stash the raw bootstrap so Publish can preserve the fields the
    // operator isn't editing on this page (levels, minimumLevel,
    // categories, enrichers, buffer, name). buildBootstrapJson merges
    // the operator's logger/filter/sink edits back onto this object,
    // so Publish never loses the non-editable set.
    window.PIPELINE_BOOTSTRAP = bootstrap;

    var steps = [];
    var position = 1;

    // Loggers from bootstrap.loggers[] — the operator-placed loggers.
    var loggers = bootstrap.loggers || [];
    for (var i = 0; i < loggers.length; i++) {
      var lg = loggers[i];
      var summary = [];
      if (lg.minimumLevel) summary.push({ k: "minimumLevel", v: lg.minimumLevel });
      if (lg.bufferSize) summary.push({ k: "bufferSize", v: String(lg.bufferSize) });
      if (lg.triggerLevel) summary.push({ k: "triggerLevel", v: lg.triggerLevel });
      if (lg.enabled !== undefined) summary.push({ k: "enabled", v: String(lg.enabled) });
      steps.push({
        id: lg.kind,
        name: lg.name || lg.kind,
        kind: "step",
        icon: resolveIconForKind(lg.kind),
        tier: "Community",
        customised: true,
        purpose: "",
        summary: summary,
        fields: [],
        // No `filters: []` — the operator-filter seam was removed server-side.
        // StepCard keys its filter-list UI off Array.isArray(step.filters),
        // so omitting it keeps that dead UI from rendering.
      });
    }

    // Sinks are NOT in STEPS. Separate concern, separate section.
    // The pipeline's sinks ARE bootstrap.sinks[] — that's the single
    // source of truth for WHICH sinks fan out. GET /sinks returns the
    // full instance store (which can hold extra instances not wired into
    // THIS pipeline), so we use it only to ENRICH each pipeline sink with
    // its config fields[], runState, and testMode — keyed by name. We do
    // NOT show every instance, or unrelated sinks "creep in".
    var instanceByName = {};
    var richSinks = Array.isArray(sinkInstances)
      ? sinkInstances
      : (sinkInstances && Array.isArray(sinkInstances.items) ? sinkInstances.items : null);
    if (richSinks) {
      richSinks.forEach(function(s) { if (s && s.name) instanceByName[s.name] = s; });
    }
    var pipelineSinks = (bootstrap.sinks || []).map(function(sk, idx) {
      var inst = instanceByName[sk.name] || {};
      return {
        id: inst.id || ("sink-" + (sk.name || sk.kind || idx)),
        name: sk.name || sk.kind,
        sinkKind: sk.kind,
        kind: "sink",
        icon: inst.icon || resolveIconForKind(sk.kind),
        tier: inst.tier || "Community",
        customised: !!inst.customised,
        summary: inst.summary || sk.name || sk.kind,
        perSecond: inst.perSecond || 0,
        // Run state is three-state: test | live | disabled. The instance store
        // is authoritative for "test" (a newly-added sink awaiting set-live) —
        // the bootstrap's enabled bool can't express it. So when the instance
        // says "test", that wins. Otherwise bootstrap.enabled is the source of
        // truth (true→live, false→disabled), falling back to the instance's
        // runState only when enabled is absent.
        runState: inst.runState === "test" ? "test"
                 : sk.enabled === false ? "disabled"
                 : sk.enabled === true ? "live"
                 : (inst.runState || "live"),
        status: inst.status || "loaded",
        scope: inst.scope || "tenant",
        testMode: !!inst.testMode,
        registered: inst.registered !== false,
        packageId: inst.packageId || null,
        // Config form fields (Endpoint URL, etc.) the detail panel renders,
        // pulled from the matching instance.
        fields: Array.isArray(inst.fields) ? inst.fields : [],
      };
    });

    return {
      steps: steps,
      sinks: pipelineSinks,
      meta: {
        name: bootstrap.name || "default",
        minimumLevel: bootstrap.minimumLevel,
        levelsCount: (bootstrap.levels || []).length,
        categoriesCount: (bootstrap.categories || []).length,
        enrichersCount: (bootstrap.enrichers || []).length,
      },
    };
  });
}

// ── Publish: assemble bootstrap JSON + draft→publish two-step ─────────

/**
 * Coerce a summary value (always a string after fetchPipelineContent
 * stringifies it) back to the type the server's bootstrap JSON expects.
 *
 * The chain step's summary carries k/v pairs as strings for display.
 * On publish we must restore JSON-honest types so the server doesn't
 * see "false" (a truthy string) where it expects false (a boolean),
 * or "1024" where it expects 1024.
 */
function coerceSummaryValue(value) {
  if (typeof value !== "string") return value;
  if (value === "true") return true;
  if (value === "false") return false;
  // Whole-number strings → numbers (bufferSize, capacity, etc.).
  // Leave level names ("Debug") and everything else as strings.
  if (/^-?\d+$/.test(value)) return parseInt(value, 10);
  return value;
}

/**
 * Fold a chain step's summary k/v pairs into a config object.
 * Returns a plain object suitable for spreading into the logger/filter
 * bootstrap entry. Keys are taken verbatim from summary[].k.
 */
function configFromSummary(summary) {
  var config = {};
  if (!Array.isArray(summary)) return config;
  for (var i = 0; i < summary.length; i++) {
    var pair = summary[i];
    if (pair && pair.k !== undefined) {
      config[pair.k] = coerceSummaryValue(pair.v);
    }
  }
  return config;
}

/**
 * Map one chain step to a bootstrap loggers[] entry.
 *   { kind: step.id, name: step.name, ...configFromSummary(step.summary) }
 * The step.id IS the kindKey (timestamps were removed), so it maps
 * straight to `kind`.
 */
function loggerEntryFromStep(step) {
  var entry = { kind: step.id, name: step.name || step.id };
  var config = configFromSummary(step.summary);
  for (var key in config) {
    if (Object.prototype.hasOwnProperty.call(config, key)) {
      entry[key] = config[key];
    }
  }
  return entry;
}

/**
 * Map one sink to a bootstrap sinks[] entry:
 *   { kind: sink.sinkKind, name: sink.name, ...config }
 * Sink field edits (from the detail panel) ride along as config when
 * the operator has customised them.
 */
function sinkEntryFromSink(sink) {
  var entry = { kind: sink.sinkKind, name: sink.name || sink.sinkKind };
  if (Array.isArray(sink.fields)) {
    for (var i = 0; i < sink.fields.length; i++) {
      var field = sink.fields[i];
      // The "label" field is the sink name surrogate, not real config.
      if (field && field.id && field.id !== "label" && field.value !== undefined && field.value !== "") {
        entry[field.id] = field.value;
      }
    }
  }
  return entry;
}

/**
 * Assemble the bootstrap JSON the server stores in configJson.
 *
 * The operator edits loggers (chainSteps) and sinks on this page.
 * Everything else (levels, minimumLevel, categories, enrichers, buffer,
 * name) is preserved verbatim from the bootstrap stashed on boot. That
 * keeps Publish from wiping fields the operator can't see. The
 * operator-filter seam was removed server-side, so the bootstrap no longer
 * carries a filters[] array.
 *
 * @param {{ chainSteps: Array, sinks: Array }} draft
 * @returns {object} the bootstrap object (caller stringifies for the wire)
 */
function buildBootstrapJson(draft) {
  // Preserved (non-editable on this page). Fall back to a minimal
  // bootstrap only when boot never stashed one (offline / fetch failure).
  var preserved = window.PIPELINE_BOOTSTRAP || {};
  var chainSteps = (draft && draft.chainSteps) || [];
  var sinks = (draft && draft.sinks) || [];

  // loggers[] ← chainSteps.
  var loggers = [];
  for (var i = 0; i < chainSteps.length; i++) {
    loggers.push(loggerEntryFromStep(chainSteps[i]));
  }

  var sinkEntries = [];
  for (var k = 0; k < sinks.length; k++) {
    sinkEntries.push(sinkEntryFromSink(sinks[k]));
  }

  return {
    name: preserved.name || _defaultPipeline,
    buffer: preserved.buffer || { kind: "memory", capacity: 1024 },
    sinks: sinkEntries,
    levels: preserved.levels || [],
    minimumLevel: preserved.minimumLevel,
    categories: preserved.categories || [],
    enrichers: preserved.enrichers || [],
    loggers: loggers,
  };
}

/**
 * Publish a draft bootstrap to Herald.OSS via the server's two-step
 * staging model:
 *   1. PUT  /api/tenants/{t}/pipelines/{p}/draft   body { configJson }
 *   2. POST /api/pipeline/{p}/publish              body { tenantId }
 *
 * The server merges the staged draft into the live pipeline, rebuilds
 * (hot-reload), clears the draft, and returns the updated pipeline.
 *
 * tenantId wire shape: the server's TenantId record serialises as a
 * bare string, so the publish body is { tenantId: "acme" } (verified
 * against the live server — the nested { value: ... } form returns 400).
 *
 * @returns {Promise<object>} the updated pipeline record on success.
 */
function publishPipeline(tenantId, pipelineId, bootstrapJson) {
  var t = tenantId || _defaultTenant;
  var p = pipelineId || _defaultPipeline;
  var draftUrl = _pipelineApiBase + "/api/tenants/" + encodeURIComponent(t) +
    "/pipelines/" + encodeURIComponent(p) + "/draft";
  var publishUrl = _pipelineApiBase + "/api/pipeline/" + encodeURIComponent(p) + "/publish";

  // Step 1: stage the draft (idempotent replace).
  return fetch(draftUrl, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ configJson: JSON.stringify(bootstrapJson) }),
  }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error("draft " + res.status + ": " + (text || "(empty)"));
      return text;
    });
  // Step 2: apply the staged draft.
  }).then(function() {
    return fetch(publishUrl, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ tenantId: t }),
    });
  }).then(function(res) {
    return res.text().then(function(text) {
      if (!res.ok) throw new Error("publish " + res.status + ": " + (text || "(empty)"));
      // On success the stashed bootstrap rolls forward to what we shipped
      // so a later Publish keeps preserving the now-current non-editable set.
      window.PIPELINE_BOOTSTRAP = bootstrapJson;
      return text ? JSON.parse(text) : null;
    });
  });
}

// ── Boot: fetch everything from the server ───────────────────────────

/**
 * On boot: fetch the pipeline-scoped catalog (loggers + filters with
 * linked state), the sink catalog, AND the pipeline's bootstrap content
 * (chain STEPS). Populate window globals. The SPA starts empty —
 * NO seed data for loggers, filter templates, or chain steps.
 */
function bootCatalogs() {
  return Promise.all([
    fetchComponentsCatalog(_defaultTenant, _defaultPipeline),
    fetchSinkCatalog(),
    fetchPipelineContent(_defaultTenant, _defaultPipeline),
  ]).then(function(results) {
    var components = results[0];
    var sinks = results[1];
    var pipelineContent = results[2];

    if (components) {
      window.LOGGERS = components.loggers;
    }

    if (sinks) {
      window.SINK_KINDS = sinks;
    }

    if (pipelineContent) {
      window.STEPS = pipelineContent.steps;
      window.SINKS = pipelineContent.sinks;
    }

    window.dispatchEvent(new CustomEvent("pipeline:catalogs-loaded", {
      detail: {
        loggers: !!(components && components.loggers),
        sinks: !!sinks,
        steps: !!(pipelineContent && pipelineContent.steps),
      },
    }));
  }).catch(function(err) {
    console.warn("pipeline-api: catalog boot failed", err);
  });
}

/**
 * Re-fetch the components catalog after a chain mutation (drag-to-add
 * or delete-from-chain). The server recomputes linked state and the
 * SPA re-renders the left panel accordingly.
 */
function refreshCatalog() {
  return fetchComponentsCatalog(_defaultTenant, _defaultPipeline).then(function(components) {
    if (components) {
      window.LOGGERS = components.loggers;
      window.dispatchEvent(new CustomEvent("pipeline:catalogs-loaded", {
        detail: { loggers: true, sinks: false },
      }));
    }
  }).catch(function(err) {
    console.warn("pipeline-api: catalog refresh failed", err);
  });
}


/**
 * Re-fetch BOTH the components catalog AND the pipeline content after
 * a logger add or remove. This is the full refresh cycle:
 *   1. GET components/catalog   -> updates window.LOGGERS (linked state)
 *   2. GET pipeline             -> updates window.STEPS + SINKS (chain content)
 *   3. Fire pipeline:catalogs-loaded -> App re-renders both panels
 *
 * Used after addLoggerInstance / removeLoggerInstance so the left panel
 * and the chain pipeline both reflect the server's new state immediately.
 */
function refreshAll() {
  return Promise.all([
    fetchComponentsCatalog(_defaultTenant, _defaultPipeline),
    fetchPipelineContent(_defaultTenant, _defaultPipeline),
  ]).then(function(results) {
    var components = results[0];
    var pipelineContent = results[1];

    if (components) {
      window.LOGGERS = components.loggers;
    }

    if (pipelineContent) {
      window.STEPS = pipelineContent.steps;
      window.SINKS = pipelineContent.sinks;
    }

    window.dispatchEvent(new CustomEvent("pipeline:catalogs-loaded", {
      detail: {
        loggers: !!(components && components.loggers),
        sinks: false,
        steps: !!(pipelineContent && pipelineContent.steps),
      },
    }));
  }).catch(function(err) {
    console.warn("pipeline-api: full refresh failed", err);
  });
}

// Fire on load.
bootCatalogs();

// ── Expose to other pipeline modules ─────────────────────────────────

Object.assign(window, {
  PipelineApi: {
    getScope: getScope,
    fetchComponentsCatalog: fetchComponentsCatalog,
    fetchSinkCatalog: fetchSinkCatalog,
    fetchPipelineContent: fetchPipelineContent,
    addSinkInstance: addSinkInstance,
    removeSinkInstance: removeSinkInstance,
    installSink: installSink,
    setSinkRunState: setSinkRunState,
    addLoggerInstance: addLoggerInstance,
    removeLoggerInstance: removeLoggerInstance,
    setLoggerConfig: setLoggerConfig,
    buildBootstrapJson: buildBootstrapJson,
    publishPipeline: publishPipeline,
    resolveIconForKind: resolveIconForKind,
    bootCatalogs: bootCatalogs,
    refreshCatalog: refreshCatalog,
    refreshAll: refreshAll,
  },
});
