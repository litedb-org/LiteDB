#!/bin/bash
# usage: run.sh <built FaultLabProbe.dll> <work dir>; the known bugs, one process each with a time limit.
P="$1"; W="$2"; F="$(cd "$(dirname "$0")/files" && pwd)"; mkdir -p "$W"
export DOTNET_GCHeapHardLimit=0x60000000 DOTNET_DbgEnableMiniDump=0
go() { # label args...
  local label="$1"; shift; echo "PROBE|$label"
  dotnet "$P" "$@" > "$W/out.txt" 2>&1 & local pid=$! n=0
  while kill -0 $pid 2>/dev/null && [ $n -lt 240 ]; do sleep 0.5; n=$((n+1)); done
  if kill -0 $pid 2>/dev/null; then kill -9 $pid; echo "   TIMEOUT"; fi
  wait $pid; local rc=$?; cut -c1-260 "$W/out.txt" | head -14; echo "   exit $rc"
}
cp_file() { rm -f "$W"/work*; cp "$F/$1" "$W/work.db"; [ -f "$F/${1%.db}-log.db" ] && cp "$F/${1%.db}-log.db" "$W/work-log.db"; return 0; }
for i in 2981 3195 3195b 3198 3193 3190 3191 "3192o" 2803 3047 2785b 3205 3218 3093 3101 3073 2922 3010 3095 2450 2549 nest; do go $i $i; done
cp_file deep.db;    go "deep.db open" open "$W/work.db"
cp_file deep.db;    go "deep.db autorebuild" open "$W/work.db" auto
cp_file cyc.db;     go "cyc.db drop (2854)" open "$W/work.db" drop
cp_file v4past.db;  go "v4past upgrade (2826)" open "$W/work.db" upgrade
cp_file v4self.db;  go "v4self upgrade (2826)" open "$W/work.db" upgrade
cp_file v4.db;      go "v4 upgrade (2823)" open "$W/work.db" upgrade
cp_file foreign-headerless.db; go "foreign headerless log (3043)" who "$W/work.db"
go "corrupt (2953)" corrupt "$F/a.db" 1 120
