// log-data.jsx — synthetic log generator that emits TWO related streams.
// File A and File B share most events (so the diff is interesting). About:
//   ~70% lines have a matched twin in the other file (identical or near-identical)
//   ~10% are A-only (removed in B)
//   ~10% are B-only (added in B)
//   ~5%  are "changed" — same logical event, different value or level
//   ~5%  share timestamp + msg shape but differ in tags
//
// Each log entry has: id, t (ms), level, category, parts, msg, signature.
// `signature` is a stable hash used by the diff engine to pair across files.

// Serilog's six levels — the set Herald.OSS actually seeds. The synthetic
// compare generator must not emit anything outside this set, or the Log
// Views tab would render a level no real pipeline produces.
const LEVELS = [
  { name: "Verbose",     priority: 6, color: "#7B8CF4" },
  { name: "Debug",       priority: 5, color: "#5BB6F4" },
  { name: "Information", priority: 4, color: "#7CD992" },
  { name: "Warning",     priority: 3, color: "#E8C547" },
  { name: "Error",       priority: 2, color: "#E84C5C" },
  { name: "Fatal",       priority: 1, color: "#F08A4B" },
];

const CATEGORIES = [
  { name: "request",  color: "#5BB6F4" },
  { name: "database", color: "#7CD992" },
  { name: "system",   color: "#B58CE8" },
];

const SERVICES = [
  "api-gateway", "auth-svc", "billing-svc", "queue-worker", "ledger",
  "search-idx", "cdn-edge", "scheduler", "pubsub", "etl-runner",
];
const REGIONS = ["us-east-1", "us-west-2", "eu-central-1"];
const HOSTS = ["host-01", "host-02", "host-03", "host-04"];
const METHODS = ["GET", "POST", "PUT", "DELETE", "PATCH"];
const STATUSES_OK = ["200", "201", "204", "301"];
const STATUSES_ERR = ["400", "404", "409", "429", "500", "503"];
const PATHS = [
  "/v1/users/u_9d11", "/v1/orders/o_4823", "/internal/health",
  "/v2/search", "/v1/billing/invoices", "/v1/teams/t_4421/members",
  "/v1/webhooks/dispatch", "/v2/feature/dark_mode", "/v1/auth/refresh",
  "/v1/files/upload", "/v2/reports/daily",
];

// Deterministic seedable PRNG.
function mkRng(seed) {
  let s = seed | 0;
  return () => {
    s = (s ^ (s << 13)) | 0;
    s = (s ^ (s >>> 17)) | 0;
    s = (s ^ (s << 5)) | 0;
    return ((s >>> 0) / 0xffffffff);
  };
}

function makeData(seed = 0xa1b2c3, opts = {}) {
  const rng = mkRng(seed);
  const rand = (a, b) => Math.floor(rng() * (b - a + 1)) + a;
  const pick = (a) => a[Math.floor(rng() * a.length)];

  // Build a "shared event pool" — events that BOTH files will see (with
  // small per-file variations). Then layer in A-only and B-only events.
  const TOTAL_SHARED = opts.totalShared ?? 220;
  const A_ONLY      = opts.aOnly       ?? 32;
  const B_ONLY      = opts.bOnly       ?? 28;
  const CHANGED     = opts.changed     ?? 18;  // shared events whose B-version differs
  const TAG_DIFF    = opts.tagDiff     ?? 14;  // shared events with different tags

  const baseTime = Date.now() - TOTAL_SHARED * 420;

  // ── Shared pool ──────────────────────────────────────────────────
  const sharedEvents = [];
  for (let i = 0; i < TOTAL_SHARED; i++) {
    const t = baseTime + i * 420 + rand(-60, 60);
    sharedEvents.push(mkEvent(rng, t, i));
  }

  // ── A-only events ────────────────────────────────────────────────
  const aOnly = [];
  for (let i = 0; i < A_ONLY; i++) {
    const t = baseTime + rand(0, TOTAL_SHARED * 420);
    aOnly.push({ ...mkEvent(rng, t, 1000 + i), onlyIn: "A" });
  }

  // ── B-only events ────────────────────────────────────────────────
  const bOnly = [];
  for (let i = 0; i < B_ONLY; i++) {
    const t = baseTime + rand(0, TOTAL_SHARED * 420);
    bOnly.push({ ...mkEvent(rng, t, 2000 + i), onlyIn: "B" });
  }

  // Indices of shared events that diverge in B
  const changedIdx = new Set();
  while (changedIdx.size < CHANGED) {
    changedIdx.add(rand(0, TOTAL_SHARED - 1));
  }
  const tagDiffIdx = new Set();
  while (tagDiffIdx.size < TAG_DIFF) {
    const k = rand(0, TOTAL_SHARED - 1);
    if (!changedIdx.has(k)) tagDiffIdx.add(k);
  }

  // ── Assemble file A ──────────────────────────────────────────────
  let lnA = 0;
  const fileA = [];
  for (let i = 0; i < TOTAL_SHARED; i++) fileA.push(cloneAs(sharedEvents[i], ++lnA, "A"));
  for (const e of aOnly) fileA.push(cloneAs(e, ++lnA, "A"));
  fileA.sort((x, y) => x.t - y.t);
  fileA.forEach((e, i) => { e.id = i + 1; });

  // ── Assemble file B ──────────────────────────────────────────────
  let lnB = 0;
  const fileB = [];
  for (let i = 0; i < TOTAL_SHARED; i++) {
    let ev = sharedEvents[i];
    if (changedIdx.has(i)) ev = mutateEvent(rng, ev);
    else if (tagDiffIdx.has(i)) ev = mutateTags(rng, ev);
    fileB.push(cloneAs(ev, ++lnB, "B"));
  }
  for (const e of bOnly) fileB.push(cloneAs(e, ++lnB, "B"));
  fileB.sort((x, y) => x.t - y.t);
  fileB.forEach((e, i) => { e.id = i + 1; });

  return { fileA, fileB };
}

function pickLevel(rng) {
  const weights = [
    { name: "Verbose",     w: 22 },
    { name: "Debug",       w: 22 },
    { name: "Information", w: 30 },
    { name: "Warning",     w: 14 },
    { name: "Error",       w: 8 },
    { name: "Fatal",       w: 2 },
  ];
  const total = weights.reduce((a, b) => a + b.w, 0);
  let r = rng() * total;
  for (const l of weights) { r -= l.w; if (r <= 0) return l.name; }
  return "Information";
}

function pickCat(rng) {
  const r = rng();
  if (r < 0.5) return "request";
  if (r < 0.8) return "database";
  return "system";
}

// Build the message parts (mix of strings + tagged tokens). The "signature"
// is the template id + category — diff pairing uses this to match logs
// across files even when the values inside the tokens drift.
function mkEvent(rng, t, sig) {
  const rand = (a, b) => Math.floor(rng() * (b - a + 1)) + a;
  const pick = (a) => a[Math.floor(rng() * a.length)];

  const level = pickLevel(rng);
  const category = pickCat(rng);

  const isErr = (level === "Error" || level === "Fatal" || level === "Warning");
  const tmpls = {
    request: [
      (r) => ([
        { kind: "category", name: category, text: "Request" }, " ",
        { kind: "enricher", name: "http_method", text: pick(METHODS) }, " ",
        { kind: "enricher", name: "path",        text: pick(PATHS) }, " → ",
        { kind: "enricher", name: "http_status", text: pick(isErr ? STATUSES_ERR : STATUSES_OK) }, " in ",
        { kind: "enricher", name: "duration_ms", text: `${rand(2, 480)}ms` },
      ]),
      (r) => ([
        { kind: "category", name: category, text: "Routed" }, " ",
        { kind: "enricher", name: "request_id", text: `req_${Math.random().toString(36).slice(2, 10)}` }, " via ",
        { kind: "enricher", name: "service",    text: pick(SERVICES) }, "@",
        { kind: "enricher", name: "region",     text: pick(REGIONS) },
      ]),
      (r) => ([
        { kind: "category", name: category, text: "Accepted" }, " upload of ",
        { kind: "enricher", name: "bytes",   text: `${rand(64, 9999)}B` }, " from ",
        { kind: "enricher", name: "ip_address", text: `${rand(10,254)}.${rand(0,254)}.${rand(0,254)}.${rand(1,254)}` },
      ]),
    ],
    database: [
      (r) => ([
        { kind: "category", name: category, text: "Query" }, " executed on shard ",
        { kind: "enricher", name: "shard",      text: `${rand(0, 63)}/64` }, " in ",
        { kind: "enricher", name: "duration_ms", text: `${rand(2, 800)}ms` },
      ]),
      (r) => ([
        { kind: "category", name: category, text: "Transaction" }, " rolled back: ",
        { kind: "enricher", name: "error_code", text: `E${rand(1000, 9999)}` },
      ]),
      (r) => ([
        { kind: "category", name: category, text: "Compaction" }, " finished on ",
        { kind: "enricher", name: "hostname", text: pick(HOSTS) }, " (",
        { kind: "enricher", name: "duration_ms", text: `${rand(80, 4800)}ms` }, ")",
      ]),
    ],
    system: [
      (r) => ([
        { kind: "category", name: category, text: "Heartbeat" }, " from ",
        { kind: "enricher", name: "hostname", text: pick(HOSTS) }, " in ",
        { kind: "enricher", name: "region",   text: pick(REGIONS) },
      ]),
      (r) => ([
        { kind: "category", name: category, text: "GC" }, " cycle on ",
        { kind: "enricher", name: "hostname", text: pick(HOSTS) }, " freed ",
        { kind: "enricher", name: "bytes",    text: `${rand(64, 9999)}KB` },
      ]),
      (r) => ([
        { kind: "category", name: category, text: "Restart" }, " ",
        { kind: "enricher", name: "service", text: pick(SERVICES) }, " on ",
        { kind: "enricher", name: "hostname", text: pick(HOSTS) },
      ]),
    ],
  };

  const opts = tmpls[category];
  const ti = sig % opts.length;
  const parts = opts[ti](rng);
  const msg = parts.map((p) => typeof p === "string" ? p : p.text).join("");
  const sigKey = `${category}#${ti}`;
  return { t, level, category, parts, msg, signature: sigKey };
}

// "Changed" — same shape but different value or level. Used to seed file B
// with intentional drift from file A.
function mutateEvent(rng, ev) {
  const rand = (a, b) => Math.floor(rng() * (b - a + 1)) + a;
  const pick = (a) => a[Math.floor(rng() * a.length)];
  // Half the time bump the level (e.g. Info → Warning). Other half, change
  // an enricher value inside the parts array.
  if (rng() < 0.45) {
    const ladder = ["Verbose","Debug","Information","Warning","Error"];
    const idx = ladder.indexOf(ev.level);
    const newLvl = idx < 0 ? "Warning" : ladder[Math.min(ladder.length-1, idx + rand(1, 2))];
    return { ...ev, level: newLvl, _changeKind: "level" };
  }
  // Mutate one enricher token
  const parts = ev.parts.map((p) => {
    if (typeof p === "string") return p;
    if (p.kind !== "enricher") return p;
    return p;
  });
  // Pick a token to change
  const candidates = parts.map((p, i) => (typeof p !== "string" && p.kind === "enricher" ? i : -1)).filter((i) => i >= 0);
  if (candidates.length === 0) return ev;
  const i = pick(candidates);
  const tok = parts[i];
  const fresh = freshValue(rng, tok.name);
  parts[i] = { ...tok, text: fresh };
  const msg = parts.map((p) => typeof p === "string" ? p : p.text).join("");
  return { ...ev, parts, msg, _changeKind: "value" };
}

// Tag-only diff — same template, same level, but a different category. The
// tag-diff bucket lets the "tagged events" diff mode have something to find.
function mutateTags(rng, ev) {
  const cats = ["request","database","system"].filter((c) => c !== ev.category);
  const newCat = cats[Math.floor(rng() * cats.length)];
  // Swap category tagged segment in parts
  const parts = ev.parts.map((p) => {
    if (typeof p !== "string" && p.kind === "category") return { ...p, name: newCat };
    return p;
  });
  return { ...ev, category: newCat, parts, _changeKind: "tag" };
}

function freshValue(rng, name) {
  const rand = (a, b) => Math.floor(rng() * (b - a + 1)) + a;
  const pick = (a) => a[Math.floor(rng() * a.length)];
  switch (name) {
    case "http_method": return pick(METHODS);
    case "http_status": return pick([...STATUSES_OK, ...STATUSES_ERR]);
    case "duration_ms": return `${rand(2, 4800)}ms`;
    case "bytes": return `${rand(64, 9999)}B`;
    case "shard": return `${rand(0, 63)}/64`;
    case "service": return pick(SERVICES);
    case "region": return pick(REGIONS);
    case "hostname": return pick(HOSTS);
    case "path": return pick(PATHS);
    case "error_code": return `E${rand(1000, 9999)}`;
    case "ip_address": return `${rand(10,254)}.${rand(0,254)}.${rand(0,254)}.${rand(1,254)}`;
    case "request_id": return `req_${Math.random().toString(36).slice(2, 10)}`;
    default: return `${name}_${rand(100, 999)}`;
  }
}

function cloneAs(ev, lineNo, file) {
  return {
    ...ev,
    parts: ev.parts.map((p) => typeof p === "string" ? p : { ...p }),
    line: lineNo,
    file,
  };
}

// ── Recent-sessions mock data ────────────────────────────────────────
const RECENT_SESSIONS = [
  { id: "s1", a: "prod-east-2026-05-18.log", b: "prod-east-2026-05-17.log",
    when: "today · 14:32", lines: 4218, diffs: 92 },
  { id: "s2", a: "staging-2026-05-15.log",   b: null,
    when: "Tue · 16:55",   lines: 2104, diffs: 0 },
  { id: "s3", a: "pr-2841-canary.log",       b: "pr-2841-baseline.log",
    when: "Mon · 11:02",   lines: 8842, diffs: 318 },
  { id: "s4", a: "release-2.18.3.log",       b: "release-2.18.2.log",
    when: "May 12 · 09:18", lines: 1456, diffs: 47 },
  { id: "s5", a: "incident-i-9921.log",      b: null,
    when: "Apr 30 · 02:11", lines: 12_502, diffs: 0 },
];

window.LogData = {
  makeData, LEVELS, CATEGORIES, RECENT_SESSIONS,
};
