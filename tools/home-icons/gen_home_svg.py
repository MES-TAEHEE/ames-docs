# -*- coding: utf-8 -*-
# 홈 스타일(디오라마·스튜디오)용 단독 SVG 생성기 — 같은 폴더 gen_iso.py(시안 v3 생성기)의 장면 함수를 그대로 쓰고
# 재질·선 색만 변형(다크/라이트)별로 바꿔 쓴다.
#   홈 타일 장면: wwwroot/home/iso/{diorama|studio}-{dark|light}-{모듈}.svg
#   좌측 메뉴 아이콘(32px 단순화): wwwroot/home/iso/mini-{dark|light}-{모듈}.svg
# 사용(저장소 루트에서): python tools/home-icons/gen_home_svg.py  [출력 폴더 — 기본 src/06_Web/AMES.Web/wwwroot/home/iso]
import sys, os, re
HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, 'gen_iso.py')
OUTDIR = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, '..', '..', 'src', '06_Web', 'AMES.Web', 'wwwroot', 'home', 'iso')
src = open(SRC, encoding='utf-8').read()
src = src[:src.index("\nCSS = r'''")]
sys.argv = ['x', os.devnull]
g = {'__name__': 'iso_src'}
exec(compile(src, SRC, 'exec'), g)

BASE = dict(g['MATS'])

# ── 렌더 비용(12-03 느려짐): SVG 필터(feGaussianBlur 접지 그림자·발광)를 쓰지 않는다 ──
# 배경 SVG 는 그 칸을 다시 그릴 때마다 벡터로 다시 래스터될 수 있어(추정) 필터가 있으면 비싸다.
# 접지 그림자는 블러 대신 「넓이를 조금씩 키운 반투명 사각형 3겹」으로 부드러운 가장자리를 흉내 낸다.
_O, _f, _P = g['O'], g['f'], g['P']
def _svg(s, label, cls='iso', pad=3):
    objs = s.order()
    sh = _O(s, (0,) * 6)
    for o in s.objs:
        b = o.bb
        if o.shadow and b[2] < 0.5:
            for d in (1.4, .7, 0):           # 바깥 → 안쪽, 겹칠수록 진해진다
                sh.qz(0.02, b[0] - 0.6 - d, b[3] + 2.2 + d, b[1] - 0.6 - d, b[4] + 2.2 + d, 'sh')
    body = ''.join(''.join(o.out) for o in objs)
    xs = [q[0] for q in s.ext]
    ys = [q[1] for q in s.ext]
    x0, y0 = min(xs) - pad, min(ys) - pad
    w, h = max(xs) - min(xs) + 2 * pad, max(ys) - min(ys) + 2 * pad
    return (f'<svg class="{cls}" viewBox="{_f(x0)} {_f(y0)} {_f(w)} {_f(h)}">'
            f'<g>{"".join(s.fl.out)}</g><g>{"".join(sh.out)}</g>{body}<g>{"".join(s.ov.out)}</g></svg>')
g['Scene'].svg = _svg

# ── 재질 6색(윗면 a/b, 왼면 a/b, 오른면 a/b) ──
MATS = {
    'diorama-dark': BASE,
    'studio-dark': dict(BASE, **{
        'plate': ('#1b2337', '#182032', '#121a2a', '#0f1624', '#0c121d', '#0a0f19'),
        'mid':   ('#36415a', '#2d374d', '#232c3f', '#1d2536', '#181f2d', '#141a26'),
        'dark':  ('#242b3b', '#1e2433', '#181d29', '#141823', '#10141c', '#0d1017'),
    }),
}
LIGHT = {
    'plate': ('#f7f5f0', '#eceae4', '#d9d6cf', '#cfccc4', '#c3bfb7', '#b8b4ab'),
    'mid':   ('#c3c8d0', '#b4bac4', '#9fa6b1', '#959ca8', '#868d99', '#7c838f'),
    'gray':  ('#8f96a1', '#7d848f', '#6a717c', '#5f6670', '#535963', '#4a5059'),
    'alu':   ('#ffffff', '#e9ecf1', '#cdd2da', '#bec4cd', '#a7aeb9', '#99a0ab'),
    'dark':  ('#4b515c', '#424852', '#383d46', '#31363e', '#2a2e35', '#25282e'),
    'blue':  ('#9fcbff', '#6eaaf8', '#4b8fe9', '#3b7ad8', '#3368bd', '#2b58a3'),
}
MATS['diorama-light'] = LIGHT
MATS['studio-light'] = dict(LIGHT, plate=('#f6f2e9', '#ede8dd', '#dcd5c6', '#d2cbbb', '#c6beac', '#bbb3a1'))

# ── 선·면 색 ──
DARK_T = dict(
    seam='rgba(0,0,0,.28)', hl='rgba(255,255,255,.32)', det='rgba(255,255,255,.10)', fgrid='rgba(255,255,255,.035)',
    gridl='rgba(147,197,253,.09)', sh='rgba(0,0,0,.24)', void='#04060b', scr='#0a1424', scrst='rgba(255,255,255,.06)',
    scrh='rgba(147,197,253,.08)', glass='rgba(147,197,253,.16)', glassst='rgba(255,255,255,.12)', lab='rgba(255,255,255,.78)',
    tag='#e8ebf0', area='rgba(147,197,253,.12)', acc='#93c5fd', accs='#93c5fd', scrl='rgba(147,197,253,.45)',
    scrb='rgba(147,197,253,.55)', beam='rgba(147,197,253,.10)', bar='rgba(255,255,255,.16)', barh='rgba(255,255,255,.30)',
    led='rgba(147,197,253,.9)', ledw='rgba(255,255,255,.75)', btn='#8d939e', btnst='rgba(0,0,0,.4)', tool='#c4c9d1',
    toolst='rgba(0,0,0,.35)', drv='#c4c9d1', drvh='#3b3f47', wire='rgba(147,197,253,.6)', blade='rgba(255,255,255,.18)',
    roll='rgba(255,255,255,.08)', rib='rgba(0,0,0,.16)', tape='rgba(0,0,0,.18)', brace='rgba(255,255,255,.22)',
    cable='rgba(147,197,253,.5)', edge='rgba(147,197,253,.35)', lane='rgba(255,255,255,.14)', zone='rgba(147,197,253,.35)',
    chain='#9aa1ad', arrow='rgba(255,255,255,.08)', tire='#0b0c0f', tirest='rgba(255,255,255,.08)', hub='#8d939e',
    lamp='#eef2f7', trench='#0a0e16', trenchst='rgba(255,255,255,.06)', perf='rgba(0,0,0,.6)', inst='rgba(255,255,255,.07)',
)
STUDIO_DARK_T = dict(DARK_T, hl='rgba(255,255,255,.30)', fgrid='rgba(147,197,253,.045)', sh='rgba(3,5,10,.26)', void='#05070d',
                     scr='#0a1222', lab='rgba(255,255,255,.74)', tag='#e3e8f0', lane='rgba(255,255,255,.13)')
# 라이트 — 밝은 알루미늄 판 위, 화면(모니터)은 실제처럼 어둡게 두고 블루는 한 단계 진하게
LIGHT_T = dict(
    seam='rgba(38,46,62,.16)', hl='rgba(255,255,255,.78)', det='rgba(30,40,58,.13)', fgrid='rgba(40,50,70,.07)',
    gridl='rgba(147,197,253,.12)', sh='rgba(70,80,100,.13)', void='#3b414c', scr='#1c2940', scrst='rgba(255,255,255,.10)',
    scrh='rgba(147,197,253,.10)', glass='rgba(59,130,246,.20)', glassst='rgba(255,255,255,.55)', lab='rgba(255,255,255,.88)',
    tag='#ffffff', area='rgba(147,197,253,.16)', acc='#2f7ff0', accs='#8cc0ff', scrl='rgba(147,197,253,.55)',
    scrb='rgba(147,197,253,.65)', beam='rgba(47,127,240,.12)', bar='rgba(255,255,255,.18)', barh='rgba(255,255,255,.34)',
    led='rgba(47,127,240,.95)', ledw='rgba(255,255,255,.9)', btn='#a3a9b3', btnst='rgba(30,40,60,.35)', tool='#b9bfc8',
    toolst='rgba(30,40,60,.3)', drv='#aab1bb', drvh='#4a505a', wire='rgba(47,127,240,.6)', blade='rgba(255,255,255,.30)',
    roll='rgba(255,255,255,.12)', rib='rgba(0,0,0,.12)', tape='rgba(0,0,0,.14)', brace='rgba(40,50,70,.20)',
    cable='rgba(47,127,240,.55)', edge='rgba(47,127,240,.42)', lane='rgba(40,50,70,.22)', zone='rgba(47,127,240,.5)',
    chain='#8a919c', arrow='rgba(40,50,70,.08)', tire='#1d2026', tirest='rgba(255,255,255,.12)', hub='#a3a9b3',
    lamp='#ffffff', trench='#b3b9c3', trenchst='rgba(30,40,60,.12)', perf='rgba(30,40,60,.45)', inst='rgba(255,255,255,.35)',
)
TOKENS = {'diorama-dark': DARK_T, 'studio-dark': STUDIO_DARK_T, 'diorama-light': LIGHT_T, 'studio-light': LIGHT_T}

CSS = '''
polygon,path,ellipse{{stroke:{seam};stroke-width:.25;stroke-linejoin:round}}
polyline{{fill:none;stroke-linecap:round;stroke-linejoin:round}}
.hl{{stroke:{hl};stroke-width:.35}}
.det{{stroke:{det};stroke-width:.3}}
.fgrid{{stroke:{fgrid};stroke-width:.3}}
.gridl{{stroke:{gridl};stroke-width:.25;fill:none}}
.sh{{fill:{sh};stroke:none}}
.void{{fill:{void}}}
.scr{{fill:{scr};stroke:{scrst}}}
.scrh{{fill:{scrh};stroke:none}}
.glass{{fill:{glass};stroke:{glassst}}}
.lab{{fill:{lab};stroke:none}}
.tag{{fill:{tag};stroke:none}}
.area{{fill:{area};stroke:none}}
.glw{{stroke:{accs};stroke-width:.6}}
.scrl{{stroke:{scrl};stroke-width:.45}}
.scrb{{fill:{scrb};stroke:none}}
.glowbar{{fill:{acc};stroke:none}}
.beam{{fill:{beam};stroke:none}}
.bar{{fill:{bar};stroke:none}}
.barh{{fill:{barh};stroke:none}}
.bara{{fill:{accs};stroke:none}}
.now{{stroke:#fff;stroke-width:.35;stroke-dasharray:1 .8}}
.dot{{fill:#fff;stroke:none}}
.led{{fill:{led};stroke:none}}
.ledw{{fill:{ledw};stroke:none}}
.btn{{fill:{btn};stroke:{btnst}}}
.btnb{{fill:{acc};stroke:none}}
.tool{{fill:{tool};stroke:{toolst}}}
.drv{{stroke:{drv};stroke-width:.4}}
.drvh{{stroke:{drvh};stroke-width:1.1}}
.wire{{stroke:{wire};stroke-width:.35}}
.blade{{stroke:{blade};stroke-width:.5}}
.roll{{stroke:{roll};stroke-width:.35}}
.rib{{stroke:{rib};stroke-width:.35}}
.tape{{stroke:{tape};stroke-width:.7}}
.brace{{stroke:{brace};stroke-width:.3}}
.cable{{stroke:{cable};stroke-width:.4}}
.edge{{stroke:{edge};stroke-width:.35}}
.lane{{stroke:{lane};stroke-width:.5;stroke-dasharray:2 1.6}}
.zone{{stroke:{zone};stroke-width:.45;stroke-dasharray:1.6 1.2}}
.chain{{stroke:{chain};stroke-width:.35;stroke-dasharray:.6 .4}}
.arrow{{fill:{arrow};stroke:none}}
.tire{{fill:{tire};stroke:{tirest}}}
.hub{{fill:{hub};stroke:{btnst}}}
.lamp{{fill:{lamp};stroke:none}}
.trench{{fill:{trench};stroke:{trenchst}}}
.perf{{fill:{perf};stroke:none}}
'''

def defs(mats):
    out = []
    for m, c in mats.items():
        for i, face in enumerate('tlr'):
            a, b = c[i * 2], c[i * 2 + 1]
            vec = 'x1="0" y1="0" x2="1" y2="1"' if face == 't' else ('x1="0" y1="0" x2="1" y2="0"' if face == 'l' else 'x1="0" y1="0" x2="0" y2="1"')
            out.append(f'<linearGradient id="{m}-{face}" {vec}><stop offset="0" stop-color="{a}"/><stop offset="1" stop-color="{b}"/></linearGradient>')
        out.append(f'<linearGradient id="{m}-c" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="{c[2]}"/>'
                   f'<stop offset=".45" stop-color="{c[3]}"/><stop offset="1" stop-color="{c[5]}"/></linearGradient>')
    return '<defs>' + ''.join(out) + '</defs>'

def mat_css(mats, inst):
    out = []
    for m in mats:
        for face in 'tlrc':
            out.append(f'.{m}-{face}{{fill:url(#{m}-{face})}}')
        out.append(f'.{m}-in{{fill:none;stroke:{inst};stroke-width:.3}}')
    return ''.join(out)

os.makedirs(OUTDIR, exist_ok=True)
total = 0
for variant, mats in MATS.items():
    tok = TOKENS[variant]
    css = re.sub(r'\s*\n\s*', '', CSS.format(**tok)) + mat_css(mats, tok['inst'])
    for k, code, _n, _cap, fn in g['MODULES']:
        svg = fn().svg(code)
        m = re.match(r'<svg class="[^"]*" viewBox="([^"]+)"[^>]*>', svg)
        vb = m.group(1).split()
        head = (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{m.group(1)}" width="{vb[2]}" height="{vb[3]}">'
                f'<style>{css}</style>{defs(mats)}')
        body = head + svg[m.end():]
        path = os.path.join(OUTDIR, f'{variant}-{k}.svg')
        with open(path, 'w', encoding='utf-8', newline='\n') as fp:
            fp.write(body)
        total += len(body)

# ── 좌측 메뉴 아이콘 — 시안 v3 의 32px 단순화(mini). 작은 크기라 선을 굵게(시안 .mini-iso 와 같은 값) ──
MINI_CSS = 'polygon,path,ellipse{stroke-width:.4}.hl{stroke-width:.5}'
for theme, variant in (('dark', 'diorama-dark'), ('light', 'diorama-light')):
    mats, tok = MATS[variant], TOKENS[variant]
    css = re.sub(r'\s*\n\s*', '', CSS.format(**tok)) + mat_css(mats, tok['inst']) + MINI_CSS
    for k, code, _n, _cap, _fn in g['MODULES']:
        svg = g['mini'](k).svg(code, 'iso mini-iso', pad=1.5)
        m = re.match(r'<svg class="[^"]*" viewBox="([^"]+)"[^>]*>', svg)
        vb = m.group(1).split()
        body = (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{m.group(1)}" width="{vb[2]}" height="{vb[3]}">'
                f'<style>{css}</style>{defs(mats)}' + svg[m.end():])
        with open(os.path.join(OUTDIR, f'mini-{theme}-{k}.svg'), 'w', encoding='utf-8', newline='\n') as fp:
            fp.write(body)
        total += len(body)
print('files', len(MATS) * 8 + 16, 'bytes', total)
