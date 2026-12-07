"""compares two CharmCLI map lists (maps_one.json, maps_all.json).  Things that already change between two runs of the same CharmCLI are put in
order first (2026-11-16): the activities (sorted by hash), each activity's layers (by scenario) and each layer's start / spawn points.  Bubble
names and destination names are reported apart: they differ between runs of the same CharmCLI too (bubble 8100DDF9 'The Asylum' / 'The Terminus':
the names come from strings read on several threads, LoadActivityStrings).  -> prints the result; exit code 0 = the same apart from names"""
import json, sys
a, b = (json.load(open(p, encoding='utf-8-sig')) for p in sys.argv[1:3])
print(f'CharmCLI version in the files: {a.get("cli")} / {b.get("cli")}')


def norm(x, names):
    x = json.loads(json.dumps(x))
    if not names:
        x.pop('destination', None)
        for bb in x.get('bubbles') or []: bb.pop('name', None)
    for L in x.get('layers') or []:
        if not names:
            for bb in L.get('bubbles') or []: bb.pop('name', None)
        L['spawns'] = sorted(L.get('spawns') or [], key=lambda s: json.dumps(s, sort_keys=True))
    x['layers'] = sorted(x.get('layers') or [], key=lambda L: str(L.get('scenario')))
    return x


res = {}
for names in (False, True):
    A = {x['hash']: norm(x, names) for x in a['activities']}; B = {x['hash']: norm(x, names) for x in b['activities']}
    if set(A) != set(B): print(f'THE TWO MAP LISTS DIFFER: {len(set(A) ^ set(B))} activities in only one of them - tell Claude.'); sys.exit(1)
    res[names] = [h for h in sorted(A) if A[h] != B[h]]
if res[False]:
    print(f'THE TWO MAP LISTS DIFFER in {len(res[False])} activities (not only names or order) - tell Claude.  First: {res[False][0]}'); sys.exit(1)
print(f'The two map lists are the same ({len(a["activities"])} activities)' +
      (f', apart from names in {len(res[True])} activities (they differ between runs of the same CharmCLI too).' if res[True] else '.'))
sys.exit(0)
