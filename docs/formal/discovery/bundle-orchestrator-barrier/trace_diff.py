#!/usr/bin/env python3
"""Condense a TLC counterexample in a log file to the action name and changed variables per step."""
import re
import sys


def parse(path):
    text = open(path, encoding="utf-8", errors="replace").read()
    states = []
    for m in re.finditer(r"^State (\d+): (<[^\n]*>|[^\n]*)\n(.*?)(?=^State \d+:|^\d+ states generated|^Back to state|^The behavior up to|\Z)",
                         text, re.S | re.M):
        header = m.group(2)
        body = m.group(3)
        vars_ = {}
        cur = None
        for line in body.splitlines():
            mm = re.match(r"^/\\ (\w+) = (.*)$", line)
            if mm:
                cur = mm.group(1)
                vars_[cur] = mm.group(2).strip()
            elif cur and line.strip():
                vars_[cur] += " " + line.strip()
        act = re.match(r"<(\w+)", header)
        states.append((m.group(1), act.group(1) if act else header.strip(), vars_))
    return text, states


def main():
    text, states = parse(sys.argv[1])
    prev = {}
    for num, act, vs in states:
        if not prev:
            print(f"S{num} Init: " + "; ".join(f"{k}={v}" for k, v in vs.items()))
        else:
            diff = {k: v for k, v in vs.items() if prev.get(k) != v}
            print(f"S{num} {act}: " + "; ".join(f"{k}={v}" for k, v in diff.items()))
        prev = vs
    for tail in ("Back to state", "Stuttering"):
        m = re.search(rf"^.*{tail}.*$", text, re.M)
        if m:
            print(m.group(0))


if __name__ == "__main__":
    main()
