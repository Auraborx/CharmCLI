"""CharmCLI cli29 check (2026-11-16, user: 'I want a fixed order, names should not be changing').
    python check_list_fixed.py maps_one.json maps_all.json maps_all2.json [maps_before.json]
1. the three lists of this CharmCLI must be the SAME FILE (order, names, everything) - one read one by one, two side by side;
2. the names that changed against the list read before (cli28) - for a look (which name is right for that place)."""
import json, sys
files = sys.argv[1:4]; before = sys.argv[4] if len(sys.argv) > 4 else None
raw = [open(f, 'rb').read() for f in files]
J = [json.loads(r.decode('utf-8-sig')) for r in raw]
print(f'CharmCLI version in the files: {", ".join(str(j.get("cli")) for j in J)}')
same = all(r == raw[0] for r in raw[1:])
print('1. the three map lists are ' + ('THE SAME FILE - fixed order and names.' if same else 'NOT the same - tell Claude.'))
if not same:
    for k in (1, 2):
        A, B = J[0]['activities'], J[k]['activities']
        if [x['hash'] for x in A] != [x['hash'] for x in B]: print(f'   {files[k]}: the activities come in another order'); continue
        for x, y in zip(A, B):
            if x != y: print(f'   {files[k]}: first difference in {x["hash"]} {x["name"]}: {[f for f in x if x[f] != y.get(f)]}'); break
if before:
    try: Bf = {x['hash']: x for x in json.load(open(before, encoding='utf-8-sig'))['activities']}
    except Exception as e: print(f'2. (no earlier list to compare names with: {e})'); sys.exit(0 if same else 1)
    print('2. names that are different from the list read before (cli28 - its names changed from run to run):')
    n = 0
    for x in J[1]['activities']:
        y = Bf.get(x['hash'])
        if not y: continue
        if x.get('destination') != y.get('destination'): print(f'   {x["name"]}: destination "{y.get("destination")}" -> "{x.get("destination")}"'); n += 1
        old = {b['hash']: b['name'] for b in y.get('bubbles') or []}
        for b in x.get('bubbles') or []:
            if b['hash'] in old and old[b['hash']] != b['name']: print(f'   {x["name"]}: bubble {b["hash"]} "{old[b["hash"]]}" -> "{b["name"]}"'); n += 1
    print(f'   {n} name(s) different' if n else '   none')
sys.exit(0 if same else 1)
