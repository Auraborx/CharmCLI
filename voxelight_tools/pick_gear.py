"""voxelight_tools: picks a few items from a gear-list file for the export test -> prints their API hashes, comma separated.
    python pick_gear.py gear.json [ships] [sparrows]"""
import json, sys
d = json.load(open(sys.argv[1], encoding='utf-8-sig'))
ns, nv = (int(sys.argv[2]) if len(sys.argv) > 2 else 2), (int(sys.argv[3]) if len(sys.argv) > 3 else 1)
items = [i for i in d.get('items', []) if i.get('name')]
pick = [i for i in items if i['kind'] == 'ship'][:ns] + [i for i in items if i['kind'] == 'sparrow'][:nv]
print(','.join(str(i['hash']) for i in pick))
