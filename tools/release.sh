#!/bin/sh
# Makes the folder Mod ready for the workshop: built without debug files, so that no folder names of this PC are in it, and looked through.
# Not while the game runs. Uploading is done in the game: mod list, RimCoop, More actions.
cd "$(dirname "$0")/.." || exit 1
rm -f Mod/Assemblies/RimCoop.pdb
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 "/c/Program Files/dotnet/dotnet.exe" build Source/RimCoop/RimCoop.csproj -c Release -v quiet --no-incremental -p:DebugType=none > /dev/null || { echo "the build failed, see: sh tools/build.sh"; exit 1; }
python - "$(whoami)" <<'PY'
import os, sys, xml.etree.ElementTree as xml
wrong = []; here = os.getcwd(); files = [os.path.join(d, f).replace('\\', '/') for d, _, names in os.walk('Mod') for f in names]
wanted = {'Mod/About/About.xml', 'Mod/About/Preview.png', 'Mod/LICENSE.txt', 'Mod/Assemblies/RimCoop.dll', 'Mod/Assemblies/LiteNetLib.dll'}
wrong += [f + ' is missing' for f in wanted - set(files)]
wrong += [f + ' does not belong there' for f in files if f not in wanted and f != 'Mod/About/PublishedFileId.txt' and not f.startswith(('Mod/Languages/', 'Mod/Textures/'))]
marks = {here, here.replace('\\', '/'), '\\Users\\', '/Users/', sys.argv[1].split('\\')[-1].split('+')[-1]}
for f in files:
    data = open(f, 'rb').read().lower()
    wrong += [f'{f} names a folder or user of this PC: {m}' for m in marks if m.lower().encode() in data or m.lower().encode('utf-16-le') in data]
if os.path.exists('Mod/About/Preview.png') and os.path.getsize('Mod/About/Preview.png') >= 1000000: wrong.append('the picture has more than 1 MB')
about = xml.parse('Mod/About/About.xml').getroot()
if len(about.find('description').text.encode()) > 8000: wrong.append('the description is too long for Steam')
if '(dev)' in about.find('name').text: wrong.append('the name still says (dev)')
print(f"{about.find('name').text} {about.find('modVersion').text}: {len(files)} files, {sum(map(os.path.getsize, files)) / 1e6:.1f} MB"); [print(' ', f) for f in sorted(files)]
print('ready' if not wrong else 'NOT READY'); [print('  ' + w) for w in wrong]; sys.exit(bool(wrong))
PY
