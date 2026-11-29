#!/bin/sh
# Launch loop for the paint-load crash (test client only, never a real save).
#   sh tools/paintload-loop/run-loop.sh <label> <CustomTextures.dll> <atlas dir|real> <runs>
# Uses its own user data folder ($RIG). Its Mods folder loads before the Steam
# Mods and wins a name clash, so the Steam Mods folder is never touched:
#   $RIG/Mods/OcbCustomTextures  copy of the installed fork with the given DLL
#   $RIG/Mods/KitsuneWashitsu    copy of the installed Washitsu, its Atlas_*.unity3d
#                                swapped for <atlas dir> unless "real"
#   $RIG/Mods/zz_PaintLoadLoop   the driver (PaintLoop.cs)
# Each run starts a fresh Navezgane save, spawns, flies around for about a
# minute and quits. Results go to $RIG/results.txt, logs to $RIG/logs.
set -u
LABEL="$1"; DLL="$2"; ATLAS="$3"; RUNS="$4"
HERE="$(cd "$(dirname "$0")" && pwd)"
GAME="/g/SteamLibrary/steamapps/common/7 Days To Die"
RIG="/g/7d2d-paintcrash-client"
WRIG='G:\7d2d-paintcrash-client'

(cd "$HERE" && dotnet build -c Release -nologo -v q 2>&1 | tail -1)
mkdir -p "$RIG/Mods" "$RIG/logs" "$RIG/runs"
rm -rf "$RIG/Mods/zz_PaintLoadLoop" "$RIG/Mods/OcbCustomTextures" "$RIG/Mods/KitsuneWashitsu"
mkdir -p "$RIG/Mods/zz_PaintLoadLoop"
cp "$HERE/bin/Release/PaintLoadLoop.dll" "$HERE/ModInfo.xml" "$RIG/Mods/zz_PaintLoadLoop/"
cp -r "$GAME/Mods/OcbCustomTextures" "$RIG/Mods/OcbCustomTextures"
cp "$DLL" "$RIG/Mods/OcbCustomTextures/CustomTextures.dll"
cp -r "$GAME/Mods/KitsuneWashitsu" "$RIG/Mods/KitsuneWashitsu"
[ "$ATLAS" != "real" ] && cp "$ATLAS"/Atlas_*.unity3d "$RIG/Mods/KitsuneWashitsu/Resources/"

ours() {
  powershell.exe -NoProfile -Command "(Get-CimInstance Win32_Process -Filter \"Name='7DaysToDie.exe'\" | Where-Object { \$_.CommandLine -like '*7d2d-paintcrash-client*' }).ProcessId" 2>/dev/null | tr -d '\r'
}

i=1
while [ $i -le "$RUNS" ]; do
  # Never start while any game client is running (another session's test, or Ada)
  w=0
  while tasklist 2>/dev/null | grep -qi "7DaysToDie.exe"; do
    [ $w -eq 0 ] && echo "waiting: a 7DaysToDie.exe is running"
    sleep 30; w=$((w+1))
    [ $w -gt 120 ] && { echo "STOPPED: a game kept running for an hour"; exit 1; }
  done
  NAME="$LABEL-$i"
  rm -rf "$RIG/Saves/Navezgane/PaintLoop" "$RIG/runs/$NAME"; mkdir -p "$RIG/runs/$NAME"
  LOG="$RIG/logs/$NAME.txt"; rm -f "$LOG"
  START=$(date +%s)
  ( cd "$GAME" && PAINTLOOP_DIR="$WRIG\\runs\\$NAME" ./7DaysToDie.exe -logfile "$WRIG\\logs\\$NAME.txt" \
      "-UserDataFolder=$WRIG" -skipintro -SkipNewsScreen=true & )
  sleep 25
  GPID=$(ours | head -1)
  t=0
  while [ ! -f "$RIG/runs/$NAME/done.txt" ] && [ $t -lt 180 ]; do
    [ -z "$(ours)" ] && break
    sleep 5; t=$((t+1))
  done
  sleep 8
  pids=$(ours)
  if [ -n "$pids" ]; then
    for p in $pids; do taskkill //PID "$p" //F >/dev/null 2>&1 || true; done
    sleep 3
  fi
  # A crash can leave Unity's crash handler up; close only the one attached to this run
  if [ -n "$GPID" ]; then
    powershell.exe -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='UnityCrashHandler64.exe'\" | Where-Object { \$_.CommandLine -like '*--attach $GPID *' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force }" >/dev/null 2>&1 || true
  fi
  RESULT=$(cat "$RIG/runs/$NAME/done.txt" 2>/dev/null || echo "none")
  CRASH=$(grep -c "Crash!!!" "$LOG" 2>/dev/null)
  CORRUPT=$(grep -c "is corrupted" "$LOG" 2>/dev/null)
  REPAIRED=$(grep -c "Loading a repaired copy" "$LOG" 2>/dev/null)
  LOADED=$(grep -c "Loaded Mod: OcbCustomTextures" "$LOG" 2>/dev/null)
  READ=$(grep -o "diffuse textures read [0-9]*" "$LOG" 2>/dev/null | tail -1)
  echo "$NAME result=$RESULT crash=$CRASH corrupted=$CORRUPT repaired=$REPAIRED ocbloaded=$LOADED secs=$(( $(date +%s) - START )) $READ" | tee -a "$RIG/results.txt"
  i=$((i+1))
done
