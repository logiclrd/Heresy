#!/usr/bin/env bash
# Owner-side Linux capture. Never builds, changes playback settings or edits songs.
set -euo pipefail
if [[ $# != 4 || ! $1 =~ ^[a-zA-Z0-9_-]+$ || ! $2 =~ ^(off|short|sustained)$ ]]; then
  echo "usage: bash tools/ui5_capture.sh LABEL off|short|sustained /absolute/apphost /absolute/private-dir" >&2
  exit 2
fi
label=$1 mode=$2 exe=$(realpath "$3") dir=$(realpath "$4")
repo=$(realpath "$(dirname "$0")/..")
[[ -x $exe && -d $dir && $dir != "$repo" && $dir != "$repo/"* ]] || exit 2
prefix=$dir/$label
for suffix in stdout rss.txt ui.csv audio.csv summary.json; do
  [[ ! -e $prefix.$suffix ]] || { echo "Capture path already exists: $prefix.$suffix" >&2; exit 2; }
done
# Keep audio *configuration* intact. Only select the requested diagnostics.
unset HERESY_UI1_CSV HERESY_UI1_SUSTAINED HERESY_SDL_PUSH_CSV HERESY_C5_AUDIO_CSV
limit=170
case $mode in
  short) export HERESY_UI1_CSV="$prefix.ui.csv" HERESY_SDL_PUSH_CSV="$prefix.audio.csv";;
  sustained) export HERESY_UI1_CSV="$prefix.ui.csv" HERESY_SDL_PUSH_CSV="$prefix.audio.csv" HERESY_UI1_SUSTAINED=1
             limit=660;;
esac
(
  date -Ins
  git -C "$repo" rev-parse HEAD
  printf 'apphost=%s mode=%s watchdog_seconds=%s\n' "$exe" "$mode" "$limit"
  for v in HERESY_SDL_PUSH HERESY_SDL_ELASTIC HERESY_SDL_PUSH_MS HERESY_SDL_FADE_MS SDL_AUDIO_DEVICE_SAMPLE_FRAMES; do
    printf '%s=%s\n' "$v" "${!v-<unset>}"
  done
  exec "$exe"
) >"$prefix.stdout" 2>&1 &
pid=$!
echo "Heresy PID $pid; Ctrl-C in this terminal if interaction becomes unsafe."
echo "Output prefix: $prefix"
terminate_app() {
  if kill -0 "$pid" 2>/dev/null; then
    kill -TERM "$pid" 2>/dev/null || true
    for ((j=0;j<5;j++)); do
      kill -0 "$pid" 2>/dev/null || return 0
      sleep 1
    done
    kill -KILL "$pid" 2>/dev/null || true
  fi
}
(
  for ((i=0;i<limit;i++)); do
    [[ -r /proc/$pid/status ]] || exit 0
    rss=$(awk '/^VmRSS:/{print $2}' "/proc/$pid/status" 2>/dev/null) || exit 0
    hwm=$(awk '/^VmHWM:/{print $2}' "/proc/$pid/status" 2>/dev/null) || exit 0
    avail=$(awk '/^MemAvailable:/{print $2}' /proc/meminfo)
    [[ -n $rss && -n $hwm && -n $avail ]] || exit 0
    printf '%s VmRSS:%s KiB VmHWM:%s KiB MemAvailable:%s KiB\n' "$(date +%s.%N)" "$rss" "$hwm" "$avail"
    if ((rss >= 2097152 || avail < 1048576)); then
      echo "CENSORED: watchdog memory cutoff (2 GiB RSS / 1 GiB available)"
      terminate_app
      exit 0
    fi
    sleep 1
  done
  echo "CENSORED: watchdog time cutoff"
  terminate_app
) >"$prefix.rss.txt" &
monitor=$!
trap 'echo "CENSORED: owner interrupted capture" >> "$prefix.rss.txt"; terminate_app' INT TERM
status=0
wait "$pid" || status=$?
kill "$monitor" 2>/dev/null || true
wait "$monitor" 2>/dev/null || true
trap - INT TERM
echo "App exit status: $status"
if [[ -f $prefix.ui.csv ]]; then
  tail -4 "$prefix.ui.csv"
  args=()
  [[ ! -f $prefix.audio.csv ]] || args=(--audio "$prefix.audio.csv")
  python3 "$repo/tools/ui5_analyze.py" "$prefix.ui.csv" "${args[@]}" >"$prefix.summary.json"
fi
exit "$status"
