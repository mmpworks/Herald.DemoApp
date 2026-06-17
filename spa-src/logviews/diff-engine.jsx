// diff-engine.jsx — pair two log streams into aligned "diff rows".
//
// Output is an array of pairs:
//   { kind: "match", a, b }          — same logical event
//   { kind: "changed", a, b, why }   — paired, but content differs
//   { kind: "tag-diff", a, b }       — paired, only tags differ
//   { kind: "a-only", a }            — present in A, absent in B
//   { kind: "b-only", b }            — present in B, absent in A
//
// Algorithm:
//   1. Bucket lines by signature (or whatever key matches the diff unit).
//   2. Within each bucket, greedy-pair by timestamp proximity.
//   3. Splice unpaired rows back into the output in timestamp order.
//   4. Walk both files in timestamp order, emitting paired rows together
//      and unpaired rows as -only entries — so the output stays roughly
//      chronological while pairs sit on the same row.

function keyFor(log, mode, ignore) {
  // mode: "line" | "event" | "tag"
  // ignore: { whitespace: bool, case: bool, timestamps: bool }
  if (mode === "line") {
    let s = log.msg || "";
    if (ignore.timestamps) s = s.replace(/\d{2}:\d{2}:\d{2}(\.\d+)?/g, "");
    if (ignore.whitespace) s = s.replace(/\s+/g, " ").trim();
    if (ignore.case) s = s.toLowerCase();
    return s;
  }
  if (mode === "event") {
    // Event mode — pair by template signature + level + a normalized msg.
    let s = log.msg || "";
    if (ignore.whitespace) s = s.replace(/\s+/g, " ").trim();
    if (ignore.case) s = s.toLowerCase();
    // Strip ids / numbers so "user u_123" matches "user u_456"
    s = s.replace(/[0-9a-fA-F]{6,}/g, "·").replace(/\d+/g, "·");
    return `${log.signature || ""}#${log.level}#${s}`;
  }
  if (mode === "tag") {
    return `${log.signature || ""}#${log.category}`;
  }
  return log.msg || "";
}

function diffStreams(fileA, fileB, mode = "event", ignore = {}) {
  // Bucket by key
  const aByKey = new Map();
  const bByKey = new Map();
  for (const a of fileA) {
    const k = keyFor(a, mode, ignore);
    if (!aByKey.has(k)) aByKey.set(k, []);
    aByKey.get(k).push(a);
  }
  for (const b of fileB) {
    const k = keyFor(b, mode, ignore);
    if (!bByKey.has(k)) bByKey.set(k, []);
    bByKey.get(k).push(b);
  }

  // For each key present in both, greedy-pair by timestamp.
  const pairsByA = new Map();   // a.line → b
  const pairsByB = new Map();   // b.line → a
  for (const [k, aRows] of aByKey.entries()) {
    const bRows = bByKey.get(k);
    if (!bRows) continue;
    const aSorted = aRows.slice().sort((x, y) => x.t - y.t);
    const bSorted = bRows.slice().sort((x, y) => x.t - y.t);
    let i = 0, j = 0;
    while (i < aSorted.length && j < bSorted.length) {
      pairsByA.set(aSorted[i].line, bSorted[j]);
      pairsByB.set(bSorted[j].line, aSorted[i]);
      i++; j++;
    }
  }

  // Build paired records by walking BOTH files merged-by-time.
  // We emit each paired event once at the earlier of its two timestamps and
  // skip the duplicate when we reach it. Unpaired rows become -only entries.
  const out = [];
  let ai = 0, bi = 0;
  const emittedPair = new Set();
  while (ai < fileA.length || bi < fileB.length) {
    const a = fileA[ai];
    const b = fileB[bi];
    const aT = a ? a.t : Infinity;
    const bT = b ? b.t : Infinity;
    if (aT <= bT) {
      const peer = pairsByA.get(a.line);
      if (peer) {
        const pairId = `${a.line}::${peer.line}`;
        if (!emittedPair.has(pairId)) {
          emittedPair.add(pairId);
          out.push(classify(a, peer));
        }
        ai++;
      } else {
        out.push({ kind: "a-only", a, t: a.t });
        ai++;
      }
    } else {
      const peer = pairsByB.get(b.line);
      if (peer) {
        const pairId = `${peer.line}::${b.line}`;
        if (!emittedPair.has(pairId)) {
          emittedPair.add(pairId);
          out.push(classify(peer, b));
        }
        bi++;
      } else {
        out.push({ kind: "b-only", b, t: b.t });
        bi++;
      }
    }
  }
  return out;
}

function classify(a, b) {
  // Even though the bucket matched, a and b may differ in non-key fields.
  // We use the original synthetic `_changeKind` flag if present, else
  // compare structurally.
  const why = b._changeKind || a._changeKind;
  if (why === "level") return { kind: "changed", a, b, why: "level", t: a.t };
  if (why === "value") return { kind: "changed", a, b, why: "value", t: a.t };
  if (why === "tag")   return { kind: "tag-diff", a, b, t: a.t };

  if (a.level !== b.level)     return { kind: "changed", a, b, why: "level", t: a.t };
  if (a.category !== b.category) return { kind: "tag-diff", a, b, t: a.t };
  if (a.msg !== b.msg)         return { kind: "changed", a, b, why: "value", t: a.t };
  return { kind: "match", a, b, t: a.t };
}

function summarize(pairs) {
  let match = 0, changed = 0, tagDiff = 0, aOnly = 0, bOnly = 0;
  for (const p of pairs) {
    if (p.kind === "match")    match++;
    else if (p.kind === "changed") changed++;
    else if (p.kind === "tag-diff") tagDiff++;
    else if (p.kind === "a-only") aOnly++;
    else if (p.kind === "b-only") bOnly++;
  }
  return { match, changed, tagDiff, aOnly, bOnly,
           total: match + changed + tagDiff + aOnly + bOnly,
           diffs: changed + tagDiff + aOnly + bOnly };
}

// Token-level diff for two strings — naive LCS-on-words. Returns an array
// of {op: "=", "+", "-", str} segments. Used to highlight intra-line
// changes when a row is in "changed" state.
function wordDiff(a, b) {
  const A = (a || "").split(/(\s+)/);
  const B = (b || "").split(/(\s+)/);
  const n = A.length, m = B.length;
  // LCS table
  const dp = Array(n + 1).fill(null).map(() => new Uint16Array(m + 1));
  for (let i = n - 1; i >= 0; i--) {
    for (let j = m - 1; j >= 0; j--) {
      if (A[i] === B[j]) dp[i][j] = dp[i+1][j+1] + 1;
      else dp[i][j] = Math.max(dp[i+1][j], dp[i][j+1]);
    }
  }
  const aOut = [], bOut = [];
  let i = 0, j = 0;
  while (i < n && j < m) {
    if (A[i] === B[j]) { aOut.push({op:"=", str:A[i]}); bOut.push({op:"=", str:B[j]}); i++; j++; }
    else if (dp[i+1][j] >= dp[i][j+1]) { aOut.push({op:"-", str:A[i]}); i++; }
    else { bOut.push({op:"+", str:B[j]}); j++; }
  }
  while (i < n) { aOut.push({op:"-", str:A[i++]}); }
  while (j < m) { bOut.push({op:"+", str:B[j++]}); }
  return { a: aOut, b: bOut };
}

window.DiffEngine = { diffStreams, summarize, wordDiff };
