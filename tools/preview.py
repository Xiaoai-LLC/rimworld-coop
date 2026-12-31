"""Draws the first picture of the mod, which was About/Preview.png until 2027-01-01. Everything in it is drawn here, nothing is taken from the game.
python tools/preview.py PAGE.html, and then a browser without a window makes the picture of it:
msedge --headless=new --hide-scrollbars --window-size=1280,720 --screenshot=FULL\\PATH\\Preview.png file:///FULL/PATH/PAGE.html"""
import io, random, sys
random.seed(17); C = 40; W, H = 1280, 720; out = []
def rect(x, y, w, h, fill, extra=''): out.append(f'<rect x="{x}" y="{y}" width="{w}" height="{h}" fill="{fill}" {extra}/>')
def cells(x, y, w, h, paint):
    for i in range(w):
        for j in range(h): paint((x + i) * C, (y + j) * C, i, j)

# Soil, with patches of grass and a river.
rect(0, 0, W, H, '#4a4233')
for _ in range(900):
    x, y, s = random.randrange(W), random.randrange(H), random.choice((6, 9, 14)); rect(x, y, s, s, random.choice(('#544b3a', '#413a2d', '#50573a', '#46502f')), 'opacity=".55"')
out.append('<path d="M1010 -20 C 1080 150 1180 210 1170 360 S 1090 600 1190 740 L 1300 740 L 1300 -20 Z" fill="#6b603f"/><path d="M1050 -20 C 1115 150 1212 220 1202 360 S 1125 600 1225 740 L 1300 740 L 1300 -20 Z" fill="#2f5f73"/>')
for y in range(20, H, 46): out.append(f'<path d="M{1225 + (y * 7) % 40} {y} q 12 -7 24 0" stroke="#4d8299" stroke-width="3" fill="none"/>')

def floor_wood(x, y, i, j):
    rect(x, y, C, C, '#8a6540' if (i + j) % 2 else '#835f3c')
    for k in (13, 26): rect(x, y + k, C, 2, '#6f5033')
    rect(x + (12 if j % 2 else 27), y, 2, C, '#6f5033', 'opacity=".5"')
def floor_stone(x, y, i, j): rect(x + 1, y + 1, C - 2, C - 2, ('#7d8288', '#767b81', '#858a90')[(i * 2 + j) % 3], 'rx="3"')
def field(x, y, i, j):
    rect(x, y, C, C, '#5b4327'); rect(x, y + 17, C, 5, '#4b361f')
    out.append(f'<path d="M{x+20} {y+32} q -13 -7 -11 -19 q 10 3 11 12 q 1 -12 12 -15 q 1 14 -12 22 Z" fill="{random.choice(("#6fae45", "#7dbb4c", "#5f9c3c"))}"/>')
def wall(x, y): rect(x * C, y * C, C, C, '#c9c3b4'); rect(x * C + 4, y * C + 4, C - 8, C - 8, '#b3ac9b', 'rx="3"')
def room(x, y, w, h, floor, doors):
    rect(x * C + 8, y * C + 10, w * C, h * C, '#000', 'opacity=".28"')
    rect(x * C, y * C, w * C, h * C, '#5d6166'); cells(x + 1, y + 1, w - 2, h - 2, floor)
    for i in range(w):
        for j in range(h):
            if i in (0, w - 1) or j in (0, h - 1):
                if (i, j) in doors: rect((x + i) * C, (y + j) * C, C, C, '#7d5a36'); rect((x + i) * C + (0 if j in (0, h - 1) else 14), (y + j) * C + (14 if j in (0, h - 1) else 0), C if j in (0, h - 1) else 12, 12 if j in (0, h - 1) else C, '#b98549')
                else: wall(x + i, y + j)
def bed(x, y, colour): rect(x, y, 34, 72, '#4f3521', 'rx="5"'); rect(x + 4, y + 20, 26, 48, colour, 'rx="4"'); rect(x + 6, y + 5, 22, 13, '#e9e4d6', 'rx="4"')
def table(x, y, w, h): rect(x, y, w, h, '#a87a48', 'rx="6" stroke="#6d4a29" stroke-width="4"')
def lamp(x, y): out.append(f'<circle cx="{x}" cy="{y}" r="150" fill="url(#lamp)"/><circle cx="{x}" cy="{y}" r="7" fill="#ffe9a8"/>')
def pawn(x, y, body, hair, turn=0): out.append(f'<g transform="translate({x} {y}) rotate({turn})"><ellipse cx="0" cy="17" rx="15" ry="6" fill="#000" opacity=".3"/><path d="M-13 14 q 0 -22 13 -22 q 13 0 13 22 Z" fill="{body}" stroke="#1d1a16" stroke-width="2.5"/><circle cx="0" cy="-14" r="11" fill="#e3b58d" stroke="#1d1a16" stroke-width="2.5"/><path d="M-11 -15 q 0 -13 11 -13 q 11 0 11 13 q -11 -6 -22 0 Z" fill="{hair}" stroke="#1d1a16" stroke-width="2"/></g>')

room(2, 9, 9, 7, floor_wood, {(8, 3), (4, 0)}); room(13, 8, 8, 6, floor_stone, {(0, 3), (4, 5)})
cells(22, 11, 4, 5, field); cells(4, 17, 9, 1, field); cells(22, 4, 3, 4, field)
for k, colour in enumerate(('#7a3f48', '#3f5f7a', '#5d7a3f')): bed(3 * C + 8 + k * 62, 10 * C + 6, colour)
table(3 * C + 24, 13 * C + 14, 150, 52); table(15 * C, 10 * C + 4, 128, 40); rect(18 * C + 24, 9 * C + 8, 60, 34, '#54606b', 'rx="4" stroke="#2f3840" stroke-width="4"'); rect(18 * C + 32, 9 * C + 15, 44, 14, '#79d2e6', 'rx="2"')
for k in range(4): rect(14 * C + 10 + k * 44, 12 * C + 6, 30, 26, ('#9a5b34', '#8f8f94', '#b99a4a', '#5f7f9a')[k], 'rx="4" stroke="#25221d" stroke-width="3"')
# A wall that is only planned yet.
for i in range(15, 21): rect(i * C + 3, 15 * C + 3, C - 6, C - 6, '#78b7ff', 'opacity=".28" stroke="#9fd0ff" stroke-width="3" stroke-dasharray="7 5"')
lamp(8 * C + 20, 12 * C + 20); lamp(16 * C + 30, 10 * C)
pawn(7 * C + 4, 12 * C + 32, '#56739a', '#5a3b22'); pawn(8 * C + 32, 14 * C + 8, '#8a5a3a', '#2b2320'); pawn(16 * C + 22, 11 * C + 26, '#6c8d4b', '#c08a3e'); pawn(23 * C + 20, 13 * C + 20, '#9a4b4b', '#3a2a20'); pawn(18 * C + 14, 14 * C + 24, '#7a5a96', '#d8cfc0')
rect(0, 0, W, H, 'url(#dark)')

names = [('Mika', '#ffd126', 330, 440), ('Bo', '#40b3ff', 735, 395), ('Lena', '#ff59b8', 196, 560), ('阿杰', '#66f259', 985, 470), ('Sam', '#ff7326', 640, 590), ('小雨', '#b380ff', 880, 610), ('Tom', '#26f2e0', 1085, 235), ('Eva', '#f5f5f5', 505, 520)]
for name, colour, x, y in names:
    wide = 26 + sum(27 if ord(c) > 255 else 16 for c in name)
    out.append(f'<g transform="translate({x} {y})" filter="url(#lift)"><rect x="34" y="42" width="{wide}" height="36" rx="7" fill="#14120f" opacity=".82"/><text x="{34 + wide / 2}" y="69" font-size="25" font-weight="600" text-anchor="middle" fill="{colour}">{name}</text><path d="M0 0 L0 53 L12.5 42 L21 61 L31 56.500 L22.500 38 L39 37 Z" fill="{colour}" stroke="#14120f" stroke-width="4.500" stroke-linejoin="round"/></g>')

page = f'''<!doctype html><meta charset="utf-8"><style>html,body{{margin:0;background:#000;overflow:hidden}}svg{{display:block}}text{{font-family:"Segoe UI","Microsoft YaHei",sans-serif}}</style>
<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}"><defs>
<radialGradient id="lamp"><stop offset="0" stop-color="#ffdf9a" stop-opacity=".42"/><stop offset="1" stop-color="#ffdf9a" stop-opacity="0"/></radialGradient>
<linearGradient id="dark" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#14120f" stop-opacity=".94"/><stop offset=".34" stop-color="#14120f" stop-opacity=".72"/><stop offset=".56" stop-color="#14120f" stop-opacity=".08"/><stop offset="1" stop-color="#14120f" stop-opacity=".22"/></linearGradient>
<filter id="lift" x="-40%" y="-40%" width="200%" height="200%"><feDropShadow dx="2" dy="4" stdDeviation="3" flood-color="#000" flood-opacity=".55"/></filter></defs>
{chr(10).join(out)}
<text x="68" y="168" font-size="150" font-weight="800" letter-spacing="-3" fill="#f6efdf">RimCoop</text>
<text x="74" y="236" font-size="46" font-weight="700" fill="#ffd126">多人共管一个殖民地</text>
<text x="74" y="288" font-size="33" font-weight="600" fill="#e4dccb">One colony, up to 8 players</text>
</svg>'''
io.open(sys.argv[1], 'w', encoding='utf-8', newline='\n').write(page)
