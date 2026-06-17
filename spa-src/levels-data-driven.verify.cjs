// levels-data-driven.verify.cjs — regression guard for the level palette.
//
// Run:  node "levels-data-driven.verify.cjs"
//
// Background (Steve, 2026-06-03): the Live Viewer SPA must take its log
// levels FROM the server's JSON. It must NOT carry a hardcoded level
// palette. The established rule is "levels/categories/enrichers hydrate
// from the server JSON on boot, REPLACE not merge" (Pinia scope rule).
// A stale client-side constant is the failure mode: it lets a rogue,
// non-seeded level (the now-removed "Charles") sneak into a surface even
// when the server seeds only the Serilog 6.
//
// This script pins three things, all green or it exits non-zero:
//
//   1. The shipped SPA source (wwwroot/) is data-driven: the hydration
//      helper starts from an EMPTY array and the panel carries no
//      hardcoded multi-level palette. No "Charles"/"charles" appears as a
//      level anywhere in the shipped JSX (panel, app, synthetic data,
//      api-client narration).
//
//   2. The synthetic Log-Views compare generator (log-data.jsx) — which
//      DOES feed a live, shipped tab — emits ONLY the Serilog 6. We load
//      it in a sandbox and exercise makeData() across many seeds, then
//      assert every emitted level is one of the seeded six.
//
//   3. The data-driven contract itself: a re-implementation of
//      buildLevelsFromServer (mirrored from app.jsx, pinned by a
//      source-text check) renders EXACTLY what the server payload carries
//      — six when the server seeds six, but a DIFFERENT set when the
//      server seeds a different set. That is the proof it is truly
//      data-driven and not coincidentally-six.

const fs = require("fs");
const path = require("path");
const vm = require("vm");

const HERE = __dirname;
// The shipped, served SPA lives under wwwroot/. The design source lives
// next to this script. We guard the SHIPPED copy (that is what the DemoApp
// packages); the design source is reconciled to match by hand.
const WWWROOT = path.resolve(HERE, "../../wwwroot");

const SERILOG_SIX = ["Fatal", "Error", "Warning", "Information", "Debug", "Verbose"];

let failures = 0;
function check(label, cond) {
  if (cond) {
    console.log("  ok   " + label);
  } else {
    failures++;
    console.log("  FAIL " + label);
  }
}
function eq(label, actual, expected) {
  check(label + "  (got " + JSON.stringify(actual) + ")", actual === expected);
}

function read(rel) {
  return fs.readFileSync(path.join(WWWROOT, rel), "utf8");
}

// ── 1. Shipped SPA carries no hardcoded palette / no rogue level ────────────
function runSourceChecks() {
  console.log("\nSHIPPED SOURCE (wwwroot/) — no hardcoded palette, no rogue level");

  // No "Charles"/"charles" anywhere in the shipped JSX. The level is not
  // seeded by Herald.OSS, so it must never appear as a client constant,
  // synthetic value, or narration comment.
  const jsxFiles = [];
  (function walk(dir) {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) {
        if (entry.name === "node_modules" || entry.name === ".git") continue;
        walk(full);
      } else if (entry.name.endsWith(".jsx")) {
        jsxFiles.push(full);
      }
    }
  })(WWWROOT);

  const charlesHits = [];
  for (const f of jsxFiles) {
    const text = fs.readFileSync(f, "utf8");
    if (/\bcharles\b/i.test(text)) charlesHits.push(path.relative(WWWROOT, f));
  }
  check('no "Charles"/"charles" in any shipped .jsx'
        + (charlesHits.length ? "  (hits: " + charlesHits.join(", ") + ")" : ""),
        charlesHits.length === 0);

  // app.jsx: the hydration helper starts from an EMPTY array (REPLACE-not-
  // merge), and hydration calls setLevels(buildLevelsFromServer(...)).
  const appText = read("app.jsx");
  check("app.jsx buildLevelsFromServer returns [] on non-array input",
        /function buildLevelsFromServer\(serverLevels\)\s*\{\s*\n\s*if \(!Array\.isArray\(serverLevels\)\) return \[\];/.test(appText));
  check("app.jsx seeds levels state EMPTY (React.useState([]))",
        /const \[levels, setLevels\] = React\.useState\(\[\]\);/.test(appText));
  check("app.jsx hydration REPLACES levels from the server payload",
        /setLevels\(buildLevelsFromServer\(state\.levels\)\)/.test(appText));

  // levels-panel.jsx: no hardcoded multi-level palette. The panel renders
  // whatever `levels` prop it is handed. A neutral EMPTY fallback is fine;
  // a seeded multi-row list is the violation.
  const panelText = read("levels-panel.jsx");
  check("levels-panel.jsx defines no hardcoded DEFAULT_LEVELS constant",
        !/const DEFAULT_LEVELS\s*=\s*\[/.test(panelText));
  check("levels-panel.jsx exports no window.DEFAULT_LEVELS palette",
        !/window\.DEFAULT_LEVELS\s*=/.test(panelText));
  // Belt-and-braces: no Serilog level NAME appears as a quoted literal in
  // the panel (the panel must read names from the `levels` prop only).
  const panelLiteralLevel = SERILOG_SIX.some((n) =>
    new RegExp('name:\\s*"' + n + '"').test(panelText));
  check("levels-panel.jsx has no inline level-name literals (name: \"...\")",
        !panelLiteralLevel);
}

// ── 2. Synthetic Log-Views generator emits ONLY the Serilog 6 ───────────────
// log-data.jsx feeds the SHIPPED "Log Views" tab. It is plain JS (no JSX,
// no React), so it loads in a vm once `window` exists.
function loadLogData() {
  const src = fs.readFileSync(path.join(WWWROOT, "logviews", "log-data.jsx"), "utf8");
  const sandbox = { window: {}, console: console };
  vm.createContext(sandbox);
  vm.runInContext(src, sandbox, { filename: "logviews/log-data.jsx" });
  if (!sandbox.window.LogData) throw new Error("log-data.jsx did not expose window.LogData");
  return sandbox.window.LogData;
}

function runSyntheticChecks() {
  console.log("\nSYNTHETIC LOG-VIEWS (log-data.jsx) — only the Serilog 6");
  const LogData = loadLogData();

  // The generator's own LEVELS table must hold exactly the Serilog 6.
  const tableNames = LogData.LEVELS.map((l) => l.name).sort();
  const expectedSorted = [...SERILOG_SIX].sort();
  eq("LEVELS table holds exactly the Serilog 6", tableNames.join(","), expectedSorted.join(","));

  // Exercise makeData across many seeds; every emitted line's level must
  // be one of the six. This catches a rogue weight in pickLevel even if
  // the LEVELS table looks clean.
  const allowed = new Set(SERILOG_SIX);
  const offenders = new Set();
  for (let seed = 1; seed <= 400; seed++) {
    const { fileA, fileB } = LogData.makeData(seed);
    for (const line of fileA.concat(fileB)) {
      if (!allowed.has(line.level)) offenders.add(line.level);
    }
  }
  check("makeData() over 400 seeds emits only Serilog-6 levels"
        + (offenders.size ? "  (saw: " + [...offenders].join(", ") + ")" : ""),
        offenders.size === 0);
}

// ── 3. Data-driven contract: follows the server, not a fixed palette ────────
// buildLevelsFromServer is pure and lives inside app.jsx (which has JSX and
// can't run raw in a vm). We mirror it here and pin the mirror against the
// app.jsx source so the two can't drift. Then we prove it FOLLOWS the
// server payload — six in, six out; a different set in, that set out.
function buildLevelsFromServerMirror(serverLevels, styleFields) {
  if (!Array.isArray(serverLevels)) return [];
  return serverLevels.map((s, i) => ({
    id: s.id,
    name: s.name,
    priority: typeof s.priority === "number" ? s.priority : i + 1,
    ...styleFields(s.style),
    visible: true,
    focus1: false,
    focus2: false,
  }));
}

function runContractChecks() {
  console.log("\nDATA-DRIVEN CONTRACT — palette follows the server payload");
  const noStyle = () => ({});

  // Empty / bad payload → empty palette (no fixed fallback).
  eq("non-array payload → []", buildLevelsFromServerMirror(null, noStyle).length, 0);
  eq("empty array payload → []", buildLevelsFromServerMirror([], noStyle).length, 0);

  // Server seeds the Serilog 6 → SPA renders exactly those six, in order.
  const sixPayload = SERILOG_SIX.map((name, i) =>
    ({ id: name.toLowerCase(), name, priority: i + 1 }));
  const six = buildLevelsFromServerMirror(sixPayload, noStyle);
  eq("server seeds 6 → SPA renders 6", six.length, 6);
  eq("rendered names match the server set", six.map((l) => l.name).join(","), SERILOG_SIX.join(","));

  // Server seeds a DIFFERENT set → SPA follows it. This is the proof the
  // palette is data-driven and not coincidentally-six. A rogue "Charles"
  // can ONLY appear if the server seeds it.
  const customPayload = [
    { id: "alpha", name: "Alpha", priority: 1 },
    { id: "beta", name: "Beta", priority: 2 },
    { id: "gamma", name: "Gamma", priority: 3 },
  ];
  const custom = buildLevelsFromServerMirror(customPayload, noStyle);
  eq("server seeds 3 custom → SPA renders 3", custom.length, 3);
  eq("rendered custom names match the server set", custom.map((l) => l.name).join(","), "Alpha,Beta,Gamma");

  // Pin the mirror against the real app.jsx so they cannot drift: the live
  // helper must still map id/name/priority and seed visible/focus flags.
  const appText = read("app.jsx");
  check("app.jsx buildLevelsFromServer maps id from the server payload", /id: s\.id,/.test(appText));
  check("app.jsx buildLevelsFromServer maps name from the server payload", /name: s\.name,/.test(appText));
  check("app.jsx buildLevelsFromServer seeds visible:true (session UX flag)", /visible: true,/.test(appText));
}

// ── Run ─────────────────────────────────────────────────────────────────────
runSourceChecks();
runSyntheticChecks();
runContractChecks();

console.log("");
if (failures > 0) {
  console.log(failures + " check(s) FAILED.");
  process.exit(1);
}
console.log("All level palette checks passed.");
