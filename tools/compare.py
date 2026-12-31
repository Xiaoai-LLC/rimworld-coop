"""Compares every object of the host with the guest's copy, field by field: compare.py RUNFOLDER [GUEST]"""
import collections, os, re, sys
import xml.etree.ElementTree as ET

def flat(node, path='', out=None):
    out = {} if out is None else out
    seen = collections.Counter()
    for child in node:
        key = f'{path}/{child.tag}' + (f'[{seen[child.tag]}]' if seen[child.tag] else '')
        seen[child.tag] += 1
        if len(child): flat(child, key, out)
        # "No list" and "an empty list" mean the same to the game.
        elif child.get('IsNull') != 'True' and (child.text or '').strip(): out[key] = child.text
    return out

def load(path): return {n.findtext('id'): n for n in ET.parse(path).getroot()}

folder, who = sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else 'guest'
host, guest = load(f'{folder}/host/end.xml'), load(f'{folder}/{who}/end.xml')
kinds, examples, bad, filled, gaps, growth = collections.Counter(), {}, set(), 0, 0, 0.0
for name in host.keys() & guest.keys():
    a, b = flat(host[name]), flat(guest[name])
    if a == b: continue
    plant = '/growth' in a or '/age' in a and name.startswith('Plant_')
    for key in a.keys() | b.keys():
        x, y = a.get(key), b.get(key)
        if x == y: continue
        # Made on demand with standard values when something asks for it.
        if '/inventoryStock/' in key and x is None: filled += 1; continue
        if plant and key == '/growth': growth = max(growth, abs(float(x or 0) - float(y or 0))); continue
        if plant and key in ('/age', '/unlitTicks'): continue
        # Not sent yet: what groups of visitors and raiders plan, and the combat log.
        if key.split('/')[-1] in ('lord', 'battleActive', 'combatLogEntry'): gaps += 1; continue
        field = ''.join(c for c in key if not c.isdigit()).replace('[]', '')
        kinds[field] += 1; bad.add(name)
        examples.setdefault(field, f'{name}: host {x!r:.60}, guest {y!r:.60}')
print(f'compared {len(host)} objects field by field: {len(bad)} differ, {len(host.keys() - guest.keys())} missing, {len(guest.keys() - host.keys())} extra; '
      f'plant growth off by at most {growth:.3f}; standard values filled in {filled}; references to groups or the combat log missing {gaps}')
if host.keys() ^ guest.keys(): print('  only at the host:', ', '.join(sorted(host.keys() - guest.keys())[:12]), ' only at the guest:', ', '.join(sorted(guest.keys() - host.keys())[:12]))
for field, count in kinds.most_common(14): print(f'  {count:5} {field}  {examples[field]}')

def parts(path):
    out = {}
    try:
        for line in open(path, encoding='utf-8'):
            name, where, key, text = line.rstrip('\n').split('\t', 3); out[name, where, key] = text
    except FileNotFoundError: pass
    return out

a, b = parts(f'{folder}/host/parts.xml'), parts(f'{folder}/{who}/parts.xml')
unlike = [k for k in a.keys() | b.keys() if a.get(k) != b.get(k)]
print(f'compared {len(a)} parts of the world: {len(unlike)} differ')
def leaves(text):
    try: return flat(ET.fromstring(text))
    except ET.ParseError: return {'': text}
# When a message was shown counts from the start of the program, and the other numbers only count time, so both sides count for themselves (PartSync.clocks).
source = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'Source', 'RimCoop', 'PartSync.cs'), encoding='utf-8').read()
clocks = '|'.join(re.findall(r'"(\w+)"', re.search(r'> clocks = new\(\) \{(.*?)\}', source, re.S)[1]))
def timeless(text):
    # The game shuffles the cells of a plan or zone whenever something reads them.
    text = re.sub(r'<cells>(.*?)</cells>', lambda m: '<cells>' + ''.join(sorted(re.findall(r'<li>[^<]*</li>', m[1]))) + '</cells>', text or '', flags=re.S)
    return re.sub(rf'<({clocks})>[^<]*</\1>', '', text)
shown = [key for key in unlike if key not in a or key not in b or timeless(a[key]) != timeless(b[key])]
print(f'  of these, {len(unlike) - len(shown)} only in numbers that count time or in the order of cells; others {len(shown)}: ' + ', '.join(f'{n} {c}' for n, c in collections.Counter(k[0] for k in shown).most_common()))
for key in sorted(shown)[:25]:
    if key not in a or key not in b: print('  ', *key, 'only at the', 'host' if key in a else 'guest', (a.get(key) or b.get(key))[:160]); continue
    x, y = leaves(a[key]), leaves(b[key]); differ = [k for k in x.keys() | y.keys() if x.get(k) != y.get(k)]
    print('  ', *key, f'{len(differ)} values:', '; '.join(f'{k} host {x.get(k)!r:.40} guest {y.get(k)!r:.40}' for k in sorted(differ)[:3]))
