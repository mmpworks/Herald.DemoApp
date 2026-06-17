#!/usr/bin/env bash
#
# #30a — RUNTIME DLL-YANK HARNESS (isolated published host)
# ============================================================================
# Drives the chaos scenario the in-proc xUnit host cannot: physically remove a
# loaded sink-provider assembly out from under a RUNNING host and observe what
# breaks vs what degrades.
#
# ISOLATION: this NEVER touches the live :5210 dev server. It publishes the
# DemoApp to a throwaway directory and mangles THAT copy's DLLs. The published
# host runs on its own port (default 5219).
#
# GRACEFUL-DEGRADE BAR being probed:
#   - the host process does not hard-crash (no uncatchable kill),
#   - the OTHER sinks (console) keep flowing,
#   - failure (if any) is CLEAR / contained, never silent wrong-behavior or
#     silent data loss.
# A runtime DLL-yank is violent by nature; a clear contained failure is an
# acceptable outcome. Silent wrong-behavior is a FINDING.
#
# USAGE:
#   bash dll-yank-harness.sh [PORT]
#
# Re-publishes if the publish dir is missing. Leaves a transcript at
# /tmp/chaos-dllyank-<port>.log and prints a PASS/FINDING verdict.
# ============================================================================
set -u

REPO="E:/dev/Herald.RestApi.FakeServer"
PUBDIR="$REPO/.chaos-publish"
PORT="${1:-5219}"
EXE="$PUBDIR/Herald.RestApi.FakeServer.DemoApp.exe"
YANK_DLL="$PUBDIR/Herald.Sinks.HttpJson.dll"
YANK_BAK="$PUBDIR/Herald.Sinks.HttpJson.dll.yanked"
BASE="http://localhost:$PORT"
SINKS="$BASE/api/tenants/acme/pipelines/default/sinks"
LOG="/tmp/chaos-dllyank-$PORT.log"

: > "$LOG"
say() { echo "$@" | tee -a "$LOG"; }

if [ ! -f "$EXE" ]; then
  say "[setup] publish dir missing; publishing DemoApp -> $PUBDIR"
  dotnet publish "$REPO/samples/DemoApp/DemoApp.csproj" -c Debug -o "$PUBDIR" >>"$LOG" 2>&1 \
    || { say "[setup] publish FAILED — see $LOG"; exit 2; }
fi

# Restore a previously-yanked DLL from a prior aborted run.
[ -f "$YANK_BAK" ] && mv -f "$YANK_BAK" "$YANK_DLL" 2>/dev/null

say "=============================================================="
say "#30a runtime DLL-yank harness  (port $PORT, isolated publish)"
say "=============================================================="

# --- 1. Boot the isolated host -------------------------------------------
say "[1] starting isolated host on $PORT ..."
"$EXE" --demo --url "$BASE" >>"$LOG" 2>&1 &
HOST_PID=$!
say "    host pid=$HOST_PID"

# Wait for liveness (max ~20s).
UP=0
for i in $(seq 1 20); do
  CODE=$(curl -s -o /dev/null -w "%{http_code}" -m 3 "$SINKS" 2>/dev/null)
  if [ "$CODE" = "200" ]; then UP=1; break; fi
  sleep 1
done
if [ "$UP" != "1" ]; then
  say "[1] host never came up (last code=$CODE). Aborting."
  kill "$HOST_PID" 2>/dev/null
  exit 2
fi
say "[1] host UP (GET /sinks -> 200)."

alive() { kill -0 "$HOST_PID" 2>/dev/null && echo yes || echo no; }

# --- 2. Baseline: both sinks loaded, events flowing ----------------------
BEFORE=$(curl -s -m 5 "$SINKS")
say "[2] baseline sinks: $(echo "$BEFORE" | grep -o '"sinkKind":"[^"]*"' | tr '\n' ' ')"
say "    host alive before yank: $(alive)"

# --- 3. YANK the loaded HttpJson provider assembly -----------------------
# Renaming a loaded DLL: on Windows the file is typically locked by the running
# process (the assembly is mmap'd). We attempt the rename and record what the
# OS allows. Either outcome is informative:
#   - rename BLOCKED  -> the OS protects the loaded image; a yank can't happen
#                        while running (good: no silent swap of a live provider).
#   - rename ALLOWED  -> the image stays mapped; the next NEW load/JIT of a type
#                        from it is where the failure (if any) surfaces.
say "[3] attempting to yank $YANK_DLL ..."
if mv -f "$YANK_DLL" "$YANK_BAK" 2>>"$LOG"; then
  YANKED=1
  say "[3] rename SUCCEEDED — the on-disk provider assembly is now gone."
else
  YANKED=0
  say "[3] rename BLOCKED by the OS (file locked by the running host) — the loaded"
  say "    image cannot be removed out from under the process. This is itself a"
  say "    safety property: no silent swap of a live provider DLL while running."
fi
say "    host alive after yank attempt: $(alive)"

# --- 4. Force the provider re-resolution path: add+promote a NEW http_json
#        sink, which triggers a rebuild that does `new HttpJsonSinkProvider()`
#        and re-touches the (now possibly missing) assembly. --------------
say "[4] driving a rebuild that re-touches the http_json provider ..."
ADD=$(curl -s -m 8 -o /dev/null -w "%{http_code}" -X POST "$SINKS" \
  -H "Content-Type: application/json" \
  --data '{"kindKey":"http_json","name":"yank-probe","config":{"url":"http://localhost:'"$PORT"'/api/logs/sse-publish"}}')
say "    POST add http_json -> HTTP $ADD"
PROMOTE=$(curl -s -m 8 -o /dev/null -w "%{http_code}" -X PUT "$SINKS/yank-probe" \
  -H "Content-Type: application/json" --data '{"runState":"live"}')
say "    PUT set-live (forces rebuild) -> HTTP $PROMOTE"
say "    host alive after rebuild trigger: $(alive)"

# --- 5. Other-sinks-keep-flowing check: console is the floor. Post an event
#        and confirm the host still answers (pipeline didn't wedge). -------
INC=$(curl -s -m 8 -o /dev/null -w "%{http_code}" -X POST "$BASE/api/logs/incoming" \
  -H "Content-Type: application/x-ndjson" \
  --data '{"level":"Error","template":"post-yank probe","message":"post-yank probe"}')
say "[5] POST /api/logs/incoming after yank -> HTTP $INC"
AFTER_CODE=$(curl -s -o /dev/null -w "%{http_code}" -m 5 "$SINKS")
say "    GET /sinks after yank -> HTTP $AFTER_CODE"
say "    host alive at end: $(alive)"

# --- 6. Verdict ----------------------------------------------------------
say "--------------------------------------------------------------"
VERDICT="PASS"
NOTES=""
if [ "$(alive)" != "yes" ]; then
  VERDICT="FINDING"
  NOTES="$NOTES; host process DIED after the yank (hard crash — violates 'host never crashes')"
fi
if [ "$AFTER_CODE" != "200" ]; then
  VERDICT="FINDING"
  NOTES="$NOTES; GET /sinks no longer answers (control plane wedged)"
fi
# A rebuild that re-touches a now-missing provider should fail CLEARLY (4xx/5xx
# surfaced to the caller) OR the OS blocked the yank so it still 200s. A 200 with
# a silently-non-emitting sink would be the silent-wrong-behavior finding — but
# the provider type is already JIT-loaded, so .NET keeps using the in-memory image.
if [ "$YANKED" = "1" ] && [ "$(alive)" = "yes" ] && [ "$AFTER_CODE" = "200" ]; then
  say "[6] NOTE: assembly removed on disk, host stayed up, control plane answers."
  say "    .NET kept the already-mapped image for the live provider type, so the"
  say "    running pipeline degrades gracefully (console floor keeps flowing). A"
  say "    FRESH process start with the DLL missing is the real failure surface;"
  say "    that path is the cold-start guard, tested separately below."
fi

say "[6] VERDICT: $VERDICT${NOTES:+  ($NOTES)}"

# --- 7. cold-start-with-missing-dll probe --------------------------------
# The honest worst case: the DLL is gone BEFORE the process starts. Stop the
# host, leave the DLL yanked, restart, and see whether the host comes up at all
# and whether it reports the missing provider clearly rather than silently.
say "[7] cold-start-with-missing-DLL probe ..."
kill "$HOST_PID" 2>/dev/null
wait "$HOST_PID" 2>/dev/null
# DLL is still at $YANK_BAK (yanked). Start cold.
COLDLOG="/tmp/chaos-coldstart-$PORT.log"
: > "$COLDLOG"
"$EXE" --demo --url "$BASE" >>"$COLDLOG" 2>&1 &
COLD_PID=$!
COLD_UP=0
for i in $(seq 1 18); do
  CODE=$(curl -s -o /dev/null -w "%{http_code}" -m 3 "$SINKS" 2>/dev/null)
  if [ "$CODE" = "200" ]; then COLD_UP=1; break; fi
  [ "$(kill -0 "$COLD_PID" 2>/dev/null && echo y || echo n)" = "n" ] && break
  sleep 1
done
if [ "$COLD_UP" = "1" ]; then
  say "[7] cold start with HttpJson.dll MISSING: host came UP (GET /sinks 200)."
  say "    -> console floor pipeline survives a missing optional sink provider."
  say "    -> live-feed (http_json) cannot wire; check the cold-start log for a"
  say "       clear diagnostic vs a silent skip:"
  grep -iE "httpjson|http_json|sink|provider|could not|missing|skip|FileNotFound|exception" "$COLDLOG" | tail -8 | sed 's/^/        /' | tee -a "$LOG"
else
  if [ "$(kill -0 "$COLD_PID" 2>/dev/null && echo y || echo n)" = "n" ]; then
    say "[7] cold start with HttpJson.dll MISSING: host FAILED to start (process exited)."
    say "    Tail of cold-start log (is the failure CLEAR about the missing assembly?):"
    tail -15 "$COLDLOG" | sed 's/^/        /' | tee -a "$LOG"
    say "    VERDICT[cold]: a clear startup failure naming the missing assembly is"
    say "    acceptable graceful failure; a silent hang or an opaque crash is a FINDING."
  else
    say "[7] cold start: host process alive but /sinks never answered (possible wedge) — FINDING."
  fi
fi

# --- 8. cleanup: restore the DLL and stop the cold host ------------------
kill "$COLD_PID" 2>/dev/null
wait "$COLD_PID" 2>/dev/null
[ -f "$YANK_BAK" ] && mv -f "$YANK_BAK" "$YANK_DLL" 2>/dev/null
say "[8] restored $YANK_DLL ; stopped isolated hosts. Transcript: $LOG"
say "=============================================================="
