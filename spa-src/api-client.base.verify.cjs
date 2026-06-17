// api-client.base.verify.cjs — pins the api-client.jsx base-URL resolution.
//
// Run:  node "api-client.base.verify.cjs"   (from this folder)
//
// Two jobs, both green or the script exits non-zero:
//   1. Pin the THREE base-resolution branches in api-client.jsx's
//      DEFAULT_BASE_URL IIFE: headless (no window) → literal; ?apiBase= override
//      → that value (trailing slashes stripped); same-origin fallback →
//      window.location.origin (trailing slashes stripped). This closes the
//      api-client half of D2: a same-origin OSS/Pro viewer served on a non-5210
//      port now targets the serving port, not a dead :5210.
//   2. Parse api-client.jsx with @babel/parser (jsx plugin) so a malformed JSX
//      transform fails here instead of silently in the browser.
//
// The IIFE runs once at module load, so we can't re-load api-client.jsx three
// times with different window.location values cheaply. Instead we mirror the
// exact branch logic as a pure function and assert it against each branch, then
// grep api-client.jsx to confirm the source still contains the same three
// branches (drift guard — if the source resolution changes, this catches it).

const fs = require("fs");
const path = require("path");

const HERE = __dirname;
// @babel/parser ships in the Dashboard's dashboard-ui node_modules (same module
// the pro-api harness loads, resolved relative to this folder).
const parser = require(path.resolve(HERE, "../../dashboard-ui/node_modules/@babel/parser"));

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

// ── The resolution logic, mirrored exactly from api-client.jsx DEFAULT_BASE_URL.
// win is the stand-in for `window`: pass undefined for the headless branch, or
// { location: { search, origin } } for the browser branches.
const LITERAL_FALLBACK = "http://localhost:5210";
function resolveBase(win) {
  if (typeof win === "undefined") return LITERAL_FALLBACK;
  try {
    const params = new URLSearchParams(win.location.search);
    const fromQuery = params.get("apiBase");
    if (fromQuery) return fromQuery.replace(/\/+$/, "");
  } catch (e) { /* ignore — fall through to same-origin */ }
  if (win.location && win.location.origin) {
    return win.location.origin.replace(/\/+$/, "");
  }
  return LITERAL_FALLBACK;
}

// ── 1. Branch assertions ────────────────────────────────────────────────────
function runLogicChecks() {
  console.log("\nBASE RESOLUTION — three branches (headless / ?apiBase= / same-origin)");

  // Headless (SSR / node): the literal is the only sane default.
  eq("headless (no window) → literal", resolveBase(undefined), LITERAL_FALLBACK);

  // ?apiBase= explicit override wins over same-origin (dev / cross-origin).
  eq(
    "?apiBase= override wins",
    resolveBase({ location: { search: "?apiBase=http://localhost:9999", origin: "http://localhost:5217" } }),
    "http://localhost:9999"
  );
  eq(
    "?apiBase= override strips trailing slashes",
    resolveBase({ location: { search: "?apiBase=http://localhost:9999///", origin: "http://localhost:5217" } }),
    "http://localhost:9999"
  );

  // Same-origin fallback — THE FIX. Served on :5217, calls target :5217.
  eq(
    "same-origin :5217 → :5217 (the fix)",
    resolveBase({ location: { search: "", origin: "http://localhost:5217" } }),
    "http://localhost:5217"
  );
  // No regression at :5210 — origin === the old literal there.
  eq(
    "same-origin :5210 → :5210 (no regression)",
    resolveBase({ location: { search: "", origin: "http://localhost:5210" } }),
    "http://localhost:5210"
  );
  // Real cross-host deploy still tracks the serving origin.
  eq(
    "same-origin remote host tracks origin",
    resolveBase({ location: { search: "", origin: "https://logs.example.com" } }),
    "https://logs.example.com"
  );
  eq(
    "same-origin strips a trailing slash on origin",
    resolveBase({ location: { search: "", origin: "http://localhost:5217/" } }),
    "http://localhost:5217"
  );

  // Degenerate browser env (window exists, no origin) → literal, no throw.
  eq(
    "window without origin → literal (no throw)",
    resolveBase({ location: { search: "", origin: "" } }),
    LITERAL_FALLBACK
  );

  console.log("\nSOURCE DRIFT GUARD — api-client.jsx still resolves via origin");
  const src = fs.readFileSync(path.join(HERE, "api-client.jsx"), "utf8");
  check("source derives fallback from window.location.origin",
    /window\.location\.origin\.replace\(\/\\\/\+\$\/, ""\)/.test(src) ||
    /window\.location\.origin\.replace\(/.test(src));
  check("source keeps ?apiBase= explicit override", /params\.get\("apiBase"\)/.test(src));
  check("source keeps headless literal fallback",
    src.indexOf('typeof window === "undefined"') !== -1 &&
    src.indexOf('"http://localhost:5210"') !== -1);
}

// ── 2. JSX-parse check ──────────────────────────────────────────────────────
function runParseChecks() {
  console.log("\nJSX TRANSFORM — parse api-client.jsx (jsx plugin)");
  const src = fs.readFileSync(path.join(HERE, "api-client.jsx"), "utf8");
  try {
    // sourceType: script matches the browser's <script type="text/babel"> load.
    parser.parse(src, { sourceType: "script", plugins: ["jsx"] });
    check("parses: api-client.jsx", true);
  } catch (e) {
    check("parses: api-client.jsx  — " + e.message, false);
  }
}

// ── Run ──────────────────────────────────────────────────────────────────────
try {
  runLogicChecks();
  runParseChecks();
} catch (e) {
  console.error("\nHARNESS ERROR: " + (e && e.stack ? e.stack : e));
  process.exit(1);
}

console.log("\n" + (failures === 0 ? "ALL CHECKS PASSED" : (failures + " CHECK(S) FAILED")));
process.exit(failures === 0 ? 0 : 1);
