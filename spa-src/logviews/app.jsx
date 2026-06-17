// app.jsx — composition root.
//
// State machine:
//   - No files       → EmptyState (drop zone + recent sessions)
//   - 1 file loaded  → SingleView (just renders file A)
//   - 2 files loaded → CompareView (dual pane + center gutter)

const TWEAK_DEFAULTS = /*EDITMODE-BEGIN*/{
  "density": "regular",
  "syncScroll": true,
  "showOnlyDiffs": false,
  "ignoreWhitespace": false,
  "ignoreCase": false,
  "ignoreTimestamps": false,
  "diffUnit": "event",
  "rowFont": "IBM Plex Mono",
  "rowFontSize": 12,
  "accentHue": 220,
  "theme": "dark"
}/*EDITMODE-END*/;

const FONT_OPTIONS = [
  "IBM Plex Mono", "JetBrains Mono", "Fira Code", "Geist Mono", "ui-monospace",
];

function App() {
  // All tweaks round-trip through the Pinia bridge under the "tweaks" kind
  // (scoped by tenantId.pipelineId). See store-bridge.jsx / HANDOFF.md.
  const [t, setTweak] = useStoreTweaks(TWEAK_DEFAULTS);

  // Recent sessions are persisted too — opening one bumps it to the top of
  // the list, so the empty state stays useful across reloads.
  const [recent, setRecent] = useStoreState("recent", window.LogData.RECENT_SESSIONS);

  // Tenant.pipeline scope, surfaced in the toolbar.
  const [ctx, setCtx] = React.useState(() => ({
    tenantId: window.ComparerStore.tenantId,
    pipelineId: window.ComparerStore.pipelineId,
  }));
  React.useEffect(() => {
    const onCtx = () => setCtx({
      tenantId: window.ComparerStore.tenantId,
      pipelineId: window.ComparerStore.pipelineId,
    });
    window.addEventListener("lfc:context-changed", onCtx);
    return () => window.removeEventListener("lfc:context-changed", onCtx);
  }, []);

  // Loaded files. Each is { name, lines: [...] } or null. Files themselves
  // aren't persisted — they're transient session state.
  const [a, setA] = React.useState(null);
  const [b, setB] = React.useState(null);

  // Captured runs from the Live Viewer (shared capture store, localStorage).
  // This is the compare half of the flight-recorder demo: the operator
  // captures a "perfect run" and a "bad run" over in the Live Viewer, then
  // loads BOTH here. The diff's b-only (+) rows are the recorder's recovered
  // tail. We refresh the list when a capture happens in another tab
  // (herald:capture-changed) and whenever this tab regains focus, so a run
  // captured while the Comparer is open shows up without a reload.
  const [capturedRuns, setCapturedRuns] = React.useState(
    () => (window.HeraldCaptureStore ? window.HeraldCaptureStore.listRuns() : [])
  );
  React.useEffect(() => {
    if (!window.HeraldCaptureStore) return;
    const refresh = () => setCapturedRuns(window.HeraldCaptureStore.listRuns());
    window.addEventListener("herald:capture-changed", refresh);
    window.addEventListener("focus", refresh);
    return () => {
      window.removeEventListener("herald:capture-changed", refresh);
      window.removeEventListener("focus", refresh);
    };
  }, []);

  const hasA = !!a, hasB = !!b;
  const compareMode = hasA && hasB;

  // Diff is recomputed when files or any diff-relevant tweak changes.
  const ignore = {
    whitespace: t.ignoreWhitespace,
    case: t.ignoreCase,
    timestamps: t.ignoreTimestamps,
  };
  const pairs = React.useMemo(() => {
    if (!compareMode) return null;
    return window.DiffEngine.diffStreams(a.lines, b.lines, t.diffUnit, ignore);
  }, [a, b, t.diffUnit, t.ignoreWhitespace, t.ignoreCase, t.ignoreTimestamps]);
  const summary = React.useMemo(
    () => pairs ? window.DiffEngine.summarize(pairs) : null,
    [pairs]
  );

  // ── Loaders ──────────────────────────────────────────────────────
  // Demo data is generated per-name seed so different "files" look distinct
  // on reload. In a real app this becomes File API → parsed array.
  //
  // Every load also bumps the session to the head of the persisted recent
  // list (capped at 8 entries).
  const bumpRecent = React.useCallback((entry) => {
    setRecent((prev) => {
      const filtered = prev.filter((s) => !(s.a === entry.a && (s.b || null) === (entry.b || null)));
      return [{ id: `s-${Date.now()}`, ...entry }, ...filtered].slice(0, 8);
    });
  }, [setRecent]);

  const loadDemo = (nameA, nameB) => {
    const { fileA, fileB } = window.LogData.makeData(hashString(nameA + (nameB || "")));
    setA({ name: nameA || "file-a.log", lines: fileA });
    if (nameB) setB({ name: nameB, lines: fileB });
    bumpRecent({
      a: nameA, b: nameB || null,
      when: "just now",
      lines: fileA.length + (nameB ? fileB.length : 0),
      diffs: nameB ? "—" : 0,
    });
  };
  const loadRecent = (s) => {
    const seed = hashString(s.a + (s.b || ""));
    const { fileA, fileB } = window.LogData.makeData(seed);
    setA({ name: s.a, lines: fileA });
    if (s.b) setB({ name: s.b, lines: fileB });
    else setB(null);
    bumpRecent({ ...s, when: "just now" });
  };

  // Load a captured run (by id) into a slot. Default behaviour fills the
  // first empty slot — A, then B — so picking two runs in sequence lands the
  // operator straight in compare mode (the demo's payoff). The run's lines
  // are already in compare shape (capture-store normalized them on capture),
  // so they drop into the diff engine with no transform here.
  const loadCapturedRun = React.useCallback((id, slot) => {
    const store = window.HeraldCaptureStore;
    if (!store) return;
    const lines = store.getRun(id);
    if (!lines) return;
    const meta = store.listRuns().find((m) => m.id === id);
    const file = { name: (meta && meta.name) || "captured run", lines, capturedId: id };
    // Explicit slot wins; otherwise fill A first, then B.
    const target = slot || (!a ? "a" : "b");
    if (target === "a") setA(file);
    else setB(file);
  }, [a]);

  const onPickA = () => loadDemo("prod-east-2026-05-18.log");
  const onPickB = () => {
    if (!hasB && a) {
      const { fileB } = window.LogData.makeData(hashString(a.name + "-paired"));
      setB({ name: "prod-east-2026-05-17.log", lines: fileB });
      bumpRecent({
        a: a.name, b: "prod-east-2026-05-17.log",
        when: "just now",
        lines: a.lines.length + fileB.length,
        diffs: "—",
      });
    }
  };
  // Closing A "promotes" B → A so the user keeps the single-file view
  // instead of being kicked back to the empty state. Closing B just
  // collapses to single mode.
  const onCloseA = () => {
    if (b) { setA(b); setB(null); }
    else   { setA(null); }
  };
  const onCloseB = () => setB(null);
  const onSwap = () => { const tmp = a; setA(b); setB(tmp); };
  const onHome = () => { setA(null); setB(null); };

  // ── Theming (subset of Live Viewer's) ──────────────────────────────
  const isLight = t.theme === "light";
  const cool = isLight
    ? { bg0: "oklch(0.985 0.005 250)", bg1: "oklch(0.96 0.006 250)",  bg2: "oklch(0.93 0.006 250)",  bg3: "oklch(0.89 0.008 250)",  band: "oklch(0.955 0.006 250)", hl: "oklch(0.82 0.008 250)", hls: "oklch(0.9 0.006 250)",
        fg0: "oklch(0.18 0.012 250)",  fg1: "oklch(0.30 0.01 250)",   fg2: "oklch(0.48 0.01 250)",   fg3: "oklch(0.62 0.008 250)" }
    : { bg0: "oklch(0.17 0.008 250)", bg1: "oklch(0.205 0.008 250)", bg2: "oklch(0.235 0.008 250)", bg3: "oklch(0.27 0.008 250)", band: "oklch(0.215 0.008 250)", hl: "oklch(0.32 0.008 250)", hls: "oklch(0.27 0.008 250)",
        fg0: "oklch(0.94 0.005 250)", fg1: "oklch(0.82 0.005 250)", fg2: "oklch(0.62 0.008 250)", fg3: "oklch(0.48 0.008 250)" };
  const rowH = { compact: 18, regular: 22, loose: 28 }[t.density] || 22;

  const appStyle = {
    "--row-h": rowH + "px",
    "--row-fs": (t.rowFontSize || 12) + "px",
    "--bg-0": cool.bg0, "--bg-1": cool.bg1, "--bg-2": cool.bg2, "--bg-3": cool.bg3,
    "--band": cool.band, "--hairline": cool.hl, "--hairline-soft": cool.hls,
    "--fg-0": cool.fg0, "--fg-1": cool.fg1, "--fg-2": cool.fg2, "--fg-3": cool.fg3,
    "--acc":   isLight ? `oklch(0.55 0.16 ${t.accentHue})` : `oklch(0.78 0.12 ${t.accentHue})`,
    "--acc-2": isLight ? `oklch(0.42 0.18 ${t.accentHue})` : `oklch(0.62 0.14 ${t.accentHue})`,
    "--sel":   isLight ? `oklch(0.55 0.16 ${t.accentHue} / 0.22)` : `oklch(0.55 0.15 ${t.accentHue} / 0.32)`,
    "--mono": `"${t.rowFont}", ui-monospace, SFMono-Regular, Menlo, Consolas, monospace`,
    colorScheme: isLight ? "light" : "dark",
  };

  // Prev / Next diff — find a diff row from the current vertical position.
  const onPrevDiff = () => { /* hook for future scroll-to-diff */ };
  const onNextDiff = () => { };

  return (
    <div className="cmp-app" style={appStyle}>
      <Toolbar
        nameA={a?.name} nameB={b?.name}
        fileA={a?.lines} fileB={b?.lines}
        onPickA={onPickA} onPickB={onPickB}
        onCloseA={onCloseA} onCloseB={onCloseB}
        onSwap={onSwap} onHome={onHome}
        summary={compareMode ? summary : null}
        diffUnit={t.diffUnit}
        setDiffUnit={(v) => setTweak("diffUnit", v)}
        onPrevDiff={onPrevDiff}
        onNextDiff={onNextDiff}
        hasAny={hasA || hasB}
        tenantId={ctx.tenantId}
        pipelineId={ctx.pipelineId}
        rowFont={t.rowFont} setRowFont={(v) => setTweak("rowFont", v)}
        rowFontSize={t.rowFontSize} setRowFontSize={(v) => setTweak("rowFontSize", v)}
        density={t.density} setDensity={(v) => setTweak("density", v)}
        theme={t.theme} setTheme={(v) => setTweak("theme", v)}
      />

      {!hasA && !hasB && (
        <EmptyState recent={recent} onPickDemo={loadDemo} onLoadRecent={loadRecent}
                    capturedRuns={capturedRuns} onLoadCaptured={loadCapturedRun} />
      )}
      {hasA && !hasB && (
        <SingleView fileA={a.lines} nameA={a.name} />
      )}
      {compareMode && (
        <CompareView
          fileA={a.lines} fileB={b.lines}
          nameA={a.name} nameB={b.name}
          pairs={pairs}
          syncScroll={t.syncScroll}
          showOnlyDiffs={t.showOnlyDiffs}
          t={t}
        />
      )}

      <TweaksPanel title="Tweaks">
        <TweakSection label="Comparison" />
        <TweakRadio label="Diff unit" value={t.diffUnit}
                    options={["line","event","tag"]}
                    onChange={(v) => setTweak("diffUnit", v)} />
        <TweakToggle label="Sync scroll" value={t.syncScroll}
                     onChange={(v) => setTweak("syncScroll", v)} />
        <TweakToggle label="Show only diffs" value={t.showOnlyDiffs}
                     onChange={(v) => setTweak("showOnlyDiffs", v)} />

        <TweakSection label="Normalize" />
        <TweakToggle label="Ignore whitespace" value={t.ignoreWhitespace}
                     onChange={(v) => setTweak("ignoreWhitespace", v)} />
        <TweakToggle label="Ignore case" value={t.ignoreCase}
                     onChange={(v) => setTweak("ignoreCase", v)} />
        <TweakToggle label="Ignore timestamps" value={t.ignoreTimestamps}
                     onChange={(v) => setTweak("ignoreTimestamps", v)} />

        <TweakSection label="Display" />
        <TweakSlider label="Accent hue" value={t.accentHue} min={0} max={360} step={5} unit="°"
                     onChange={(v) => setTweak("accentHue", v)} />
      </TweaksPanel>
    </div>
  );
}

function hashString(s) {
  let h = 0x9e3779b1;
  for (let i = 0; i < s.length; i++) {
    h ^= s.charCodeAt(i);
    h = Math.imul(h, 0x85ebca6b);
    h ^= h >>> 13;
  }
  return h >>> 0;
}

ReactDOM.createRoot(document.getElementById("root")).render(<App />);
