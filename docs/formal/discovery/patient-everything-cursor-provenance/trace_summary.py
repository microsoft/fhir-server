#!/usr/bin/env python3
"""Condense a TLC counterexample in tlc-logs/<cfg>.log to one line per step."""
import re, sys

def main(path):
    text = open(path).read()
    m = re.search(r'^Error: .*?$', text, re.M)
    print(m.group(0) if m else 'no error')
    states = re.split(r'\n(?=State \d+: )', text)
    for st in states[1:]:
        head = st.split('\n', 1)[0]
        num = re.match(r'State (\d+): <?(\w+)?', head)
        action = num.group(2) or 'Initial'
        def var(name):
            mm = re.search(r'/\\ ' + name + r' = (.*?)(?=\n/\\ |\n\n|\Z)', st, re.S)
            return re.sub(r'\s+', ' ', mm.group(1)) if mm else '?'
        line = f"{num.group(1):>3} {action:<14} pc={var('pc'):<8} phase={var('phase')} enc={var('enc')} sr={var('sr')} clientTok={var('clientTok')}"
        if action in ('Initial', 'EnvDelete', 'EnvInsert', 'EnvPhase0Flip'):
            line += f" | data={var('data')} inc={var('inc')} hasRange={var('hasRange')} isR5={var('isR5')} numLinks={var('numLinks')}"
        if action in ('Post',) or 'Back to state' in st:
            rt = var('returned')
            nz = re.findall(r'<<"(\w+)", (\d+)>> :> ([12])', rt)
            line += f" | returned>0={nz}"
        print(line)
    if 'Back to state' in text:
        print(re.search(r'Back to state.*', text).group(0))

if __name__ == '__main__':
    main(sys.argv[1])
