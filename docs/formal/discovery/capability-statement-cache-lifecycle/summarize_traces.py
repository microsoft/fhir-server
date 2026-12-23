#!/usr/bin/env python3
"""Condense TLC counterexample traces in logs/*.log into per-step action + changed-variable summaries."""
import glob, re, sys

VARS = ['listed', 'bgStmt', 'metadata', 'curB', 'bstate', 'updates', 'regOk', 'memo', 'env', 'g', 'defSem', 'metaSem']

def norm(s):
    return ' '.join(s.split())

def summarize(path):
    txt = open(path).read()
    if 'is violated' not in txt:
        return None
    out = [f'===== {path}', re.search(r'Invariant \w+ is violated', txt).group(0)]
    prev = {}
    for i, st in enumerate(re.split(r'^State \d+: ', txt, flags=re.M)[1:], 1):
        hdr = st.split('\n', 1)[0]
        m = re.match(r'<(\w+)', hdr)
        name = m.group(1) if m else hdr[:30]
        pcm = re.search(r'/\\ pc = \[(.*?)\]', st, re.S)
        pc = norm(pcm.group(1)).replace(' |-> ', '=').replace('"', '') if pcm else ''
        keys = {}
        for v in VARS:
            mm = re.search(r'/\\ ' + v + r' = (.*?)(?=\n/\\ |\n\n|\Z)', st, re.S)
            if mm:
                keys[v] = norm(mm.group(1))
        out.append(f'{i:2d} {name:14s} pc[{pc}]')
        for k, v in keys.items():
            if prev.get(k) != v and i > 1:
                out.append(f'      {k} := {v}')
        prev = keys
    return '\n'.join(out)

for f in sorted(glob.glob('logs/*.log')):
    s = summarize(f)
    if s:
        print(s)
        print()
