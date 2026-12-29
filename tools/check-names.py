"""The checks in Specials*.cs read variables of the game's closures by name. The decompiler renames some of them, and a
wrong name is not noticed: the check just never says no. Compares each one with the game's own assembly (tools/Audit names)."""
import re, subprocess, sys, pathlib
root = pathlib.Path(__file__).resolve().parent.parent
dll = sys.argv[1] if len(sys.argv) > 1 else 'E:/SteamLibrary/steamapps/common/RimWorld/Assembly-CSharp.dll'
wanted = []
for path in sorted((root / 'Source/RimCoop').glob('Specials*.cs')):
    made = None
    for number, line in enumerate(path.read_text(encoding='utf-8').splitlines(), 1):
        types = re.findall(r'(?:made|DeclaringType) == typeof\((\w+)\)', line)
        if types: made = types
        for name in re.findall(r'Held\(self, "(\w+)"\)', line): wanted.append((path.name, number, made, name))
types = sorted({t for *_, made, _ in wanted for t in made or []})
out = subprocess.run(['dotnet', 'run', '--project', str(root / 'tools/Audit'), '--', dll, '--closures', *types], capture_output=True, text=True, encoding='utf-8')
fields = {}
for line in out.stdout.splitlines():
    if match := re.match(r'(\w+)/[^:]+: (.*)', line): fields.setdefault(match[1], set()).update(match[2].split(', '))
if not fields: sys.exit('nothing was read:\n' + out.stdout + out.stderr)
bad = [w for w in wanted if not any(w[3] in fields.get(t, ()) for t in w[2] or [])]
for file, number, made, name in bad: print(f'WRONG {file}:{number} no closure of {" or ".join(made or ["?"])} has {name}')
print(f'{len(wanted)} names, {len(bad)} wrong')
sys.exit(bool(bad))
