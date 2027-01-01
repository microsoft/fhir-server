#!/usr/bin/env bash
# Prints a compact one-line-per-state view of the counterexample in logs/<config>.log.
# Row notation: r<ResourceId>v<Version> s<SurrogateId=TransactionId> h=IsHistory d=IsDeleted i=(RawResource=0xF) htx<HistoryTransactionId>
cd "$(dirname "${BASH_SOURCE[0]}")"
for c in "$@"; do
  echo "=== $c"
  sed -n '/is violated/,/states generated/p' "logs/$c.log" | grep -v '^$' | tr -s ' ' | paste -sd' ' | sed 's/State /\nState /g' \
    | grep -o '^State [0-9]*: <[A-Za-z]*([^)]*)\|^State [0-9]*: <[A-Za-z ]*\|rows = {[^}]*}[^/]*\|lastCleaned = [0-9]*\|vis = [0-9]*\|aged = {[^}]*}\|txState = <<[^>]*>>' \
    | paste -sd' ' | sed 's/State /\nState /g' \
    | sed -E 's/\[ rid \|-> ([0-9]), +ver \|-> ([0-9]), +sid \|-> ([0-9]), +hist \|-> ([A-Z]+), +del \|-> ([A-Z]+), +inv \|-> ([A-Z]+), +htx \|-> ([0-9]) \]/r\1v\2 s\3 h=\4 d=\5 i=\6 htx\7/g; s/TRUE/T/g; s/FALSE/F/g'
  echo
done
