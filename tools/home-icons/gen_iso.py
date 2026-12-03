# -*- coding: utf-8 -*-
# 아이소메트릭 공장 시안 생성기 (Apple 마케팅 일러스트 톤)
import math, heapq, sys, os

C = math.cos(math.pi / 6)
OUT = sys.argv[1]

def P(x, y, z):
    return ((x - y) * C, (x + y) * 0.5 - z)

def f(v):
    s = f'{v:.2f}'.rstrip('0').rstrip('.')
    return '0' if s in ('-0', '') else s


class O:
    def __init__(s, sc, bb, shadow=True):
        s.sc, s.bb, s.out, s.shadow = sc, bb, [], shadow

    def _pts(s, ps):
        r = []
        for p in ps:
            q = P(*p)
            s.sc.ext.append(q)
            r.append(f(q[0]) + ',' + f(q[1]))
        return ' '.join(r)

    def poly(s, ps, cls):
        s.out.append(f'<polygon class="{cls}" points="{s._pts(ps)}"/>')

    def pl(s, ps, cls):
        s.out.append(f'<polyline class="{cls}" points="{s._pts(ps)}"/>')

    def line(s, a, b, cls='det'):
        s.pl([a, b], cls)

    def box(s, x, y, z, w, d, h, m, hl=True):
        X, Y, Z = x + w, y + d, z + h
        s.poly([(x, y, Z), (X, y, Z), (X, Y, Z), (x, Y, Z)], m + '-t')
        s.poly([(x, Y, z), (X, Y, z), (X, Y, Z), (x, Y, Z)], m + '-l')
        s.poly([(X, y, z), (X, Y, z), (X, Y, Z), (X, y, Z)], m + '-r')
        if hl:
            s.pl([(x, Y, Z), (X, Y, Z), (X, y, Z)], 'hl')

    def frustum(s, x, y, z, w, d, h, i, m):
        X, Y, Z = x + w, y + d, z + h
        s.poly([(x + i, Y - i, z), (X - i, Y - i, z), (X, Y, Z), (x, Y, Z)], m + '-l')
        s.poly([(X - i, y + i, z), (X - i, Y - i, z), (X, Y, Z), (X, y, Z)], m + '-r')
        s.poly([(x, y, Z), (X, y, Z), (X, Y, Z), (x, Y, Z)], m + '-t')
        s.pl([(x, Y, Z), (X, Y, Z), (X, y, Z)], 'hl')

    def qx(s, x, y0, y1, z0, z1, cls):
        s.poly([(x, y0, z0), (x, y1, z0), (x, y1, z1), (x, y0, z1)], cls)

    def qy(s, y, x0, x1, z0, z1, cls):
        s.poly([(x0, y, z0), (x1, y, z0), (x1, y, z1), (x0, y, z1)], cls)

    def qz(s, z, x0, x1, y0, y1, cls):
        s.poly([(x0, y0, z), (x1, y0, z), (x1, y1, z), (x0, y1, z)], cls)

    def cx(s, x, cy, cz, r, cls, n=32):
        s.poly([(x, cy + r * math.cos(2 * math.pi * k / n), cz + r * math.sin(2 * math.pi * k / n)) for k in range(n)], cls)

    def cy(s, y, cx, cz, r, cls, n=32):
        s.poly([(cx + r * math.cos(2 * math.pi * k / n), y, cz + r * math.sin(2 * math.pi * k / n)) for k in range(n)], cls)

    def cz(s, z, cx, cy, r, cls, n=40):
        s.poly([(cx + r * math.cos(2 * math.pi * k / n), cy + r * math.sin(2 * math.pi * k / n), z) for k in range(n)], cls)

    def arcz(s, z, cx, cy, r0, r1, a0, a1, cls):
        n = max(6, int(abs(a1 - a0) / 6))
        outer = [(cx + r1 * math.cos(math.radians(a0 + (a1 - a0) * k / n)), cy + r1 * math.sin(math.radians(a0 + (a1 - a0) * k / n)), z) for k in range(n + 1)]
        inner = [(cx + r0 * math.cos(math.radians(a0 + (a1 - a0) * k / n)), cy + r0 * math.sin(math.radians(a0 + (a1 - a0) * k / n)), z) for k in range(n, -1, -1)]
        s.poly(outer + inner, cls)

    def cyl(s, cx, cy, z, r, h, m, topcls=None):
        T, B = P(cx, cy, z + h), P(cx, cy, z)
        rx, ry = r * C * math.sqrt(2), r * math.sqrt(2) / 2
        for q in [(T[0] - rx, T[1] - ry), (B[0] + rx, B[1] + ry)]:
            s.sc.ext.append(q)
        s.out.append(f'<path class="{m}-c" d="M{f(T[0]-rx)},{f(T[1])}L{f(B[0]-rx)},{f(B[1])}'
                     f'A{f(rx)},{f(ry)} 0 0 0 {f(B[0]+rx)},{f(B[1])}L{f(T[0]+rx)},{f(T[1])}Z"/>')
        s.out.append(f'<ellipse class="{topcls or m + "-t"}" cx="{f(T[0])}" cy="{f(T[1])}" rx="{f(rx)}" ry="{f(ry)}"/>')

    def prismx(s, x0, x1, sec, m):
        n = len(sec)
        cyc = sum(p[0] for p in sec) / n
        czc = sum(p[1] for p in sec) / n
        for i in range(n):
            a, b = sec[i], sec[(i + 1) % n]
            ny, nz = (b[1] - a[1]), -(b[0] - a[0])
            if ny * ((a[0] + b[0]) / 2 - cyc) + nz * ((a[1] + b[1]) / 2 - czc) < 0:
                ny, nz = -ny, -nz
            if ny + nz <= 0:
                continue
            L = math.hypot(ny, nz)
            t = 't' if nz / L > 0.75 else 'l'
            s.poly([(x0, a[0], a[1]), (x1, a[0], a[1]), (x1, b[0], b[1]), (x0, b[0], b[1])], m + '-' + t)
        s.poly([(x1, p[0], p[1]) for p in sec], m + '-r')

    def raw(s, txt):
        s.out.append(txt)


class Scene:
    def __init__(s, plate=True, size=100, grid=10):
        s.objs, s.floor, s.over, s.ext = [], [], [], []
        s.fl = O(s, (0, 0, 0, 0, 0, 0))
        s.ov = O(s, (0, 0, 0, 0, 0, 0))
        if plate:
            s.fl.box(0, 0, -4, size, size, 4, 'plate')
            for g in range(grid, size, grid):
                s.fl.line((g, 0, 0.01), (g, size, 0.01), 'fgrid')
                s.fl.line((0, g, 0.01), (size, g, 0.01), 'fgrid')

    def obj(s, x0, y0, z0, x1, y1, z1, shadow=True):
        o = O(s, (x0, y0, z0, x1, y1, z1), shadow)
        s.objs.append(o)
        return o

    def box(s, x, y, z, w, d, h, m, hl=True, shadow=True):
        o = s.obj(x, y, z, x + w, y + d, z + h, shadow)
        o.box(x, y, z, w, d, h, m, hl)
        return o

    def order(s):
        objs, n, eps = s.objs, len(s.objs), 0.01

        def beh(a, b):
            A, B = a.bb, b.bb
            return A[3] <= B[0] + eps or A[4] <= B[1] + eps or A[5] <= B[2] + eps

        succ, indeg = [[] for _ in range(n)], [0] * n
        for i in range(n):
            for j in range(n):
                if i != j and beh(objs[i], objs[j]) and not beh(objs[j], objs[i]):
                    succ[i].append(j)
                    indeg[j] += 1

        def key(i):
            b = objs[i].bb
            return (b[0] + b[3] + b[1] + b[4] + b[2] + b[5], i)

        ready = [key(i) for i in range(n) if indeg[i] == 0]
        heapq.heapify(ready)
        out, done = [], set()
        while len(out) < n:
            if not ready:
                i = min((i for i in range(n) if i not in done), key=key)
                heapq.heappush(ready, key(i))
            _, i = heapq.heappop(ready)
            if i in done:
                continue
            done.add(i)
            out.append(objs[i])
            for j in succ[i]:
                indeg[j] -= 1
                if indeg[j] == 0:
                    heapq.heappush(ready, key(j))
        return out

    def svg(s, label, cls='iso', pad=3):
        objs = s.order()
        sh = O(s, (0,) * 6)
        for o in s.objs:
            b = o.bb
            if o.shadow and b[2] < 0.5:
                sh.qz(0.02, b[0] - 0.6, b[3] + 2.2, b[1] - 0.6, b[4] + 2.2, 'sh')
        body = ''.join(''.join(o.out) for o in objs)
        xs = [p[0] for p in s.ext]
        ys = [p[1] for p in s.ext]
        x0, y0 = min(xs) - pad, min(ys) - pad
        w, h = max(xs) - min(xs) + 2 * pad, max(ys) - min(ys) + 2 * pad
        return (f'<svg class="{cls}" viewBox="{f(x0)} {f(y0)} {f(w)} {f(h)}" role="img" aria-label="{label}" '
                f'preserveAspectRatio="xMidYMid meet">'
                f'<g>{"".join(s.fl.out)}</g><g class="shg">{"".join(sh.out)}</g>{body}<g>{"".join(s.ov.out)}</g></svg>')


# ---------- 공용 부품 ----------
def octo(cy, cz, r, n=12):
    return [(cy + r * math.cos(2 * math.pi * (k + .5) / n), cz + r * math.sin(2 * math.pi * (k + .5) / n)) for k in range(n)]

def crate(o, x, y, z, w, d, h, m='alu'):
    o.box(x, y, z, w, d, h, m)
    o.line((x + w / 2, y, z + h + .01), (x + w / 2, y + d, z + h + .01), 'tape')
    o.qy(y + d + .01, x + w * .58, x + w * .86, z + h * .45, z + h * .75, 'lab')

def pallet_load(sc, x, y, z, w, d, h, m='alu'):
    o = sc.obj(x, y, z, x + w, y + d, z + 1.4 + h)
    o.box(x, y, z, w, d, 1.4, 'dark', hl=False)
    for t in (0.15, 0.5, 0.85):
        o.qy(y + d + .01, x + w * t - .9, x + w * t + .9, z + .15, z + 1.0, 'void')
    o.box(x + .4, y + .4, z + 1.4, w - .8, d - .8, h, m)
    for k in range(1, 4):
        zz = z + 1.4 + h * k / 4
        o.line((x + .4, y + d - .4 + .01, zz), (x + w - .4, y + d - .4 + .01, zz), 'det')
    o.qy(y + d - .4 + .02, x + w * .55, x + w * .85, z + 1.4 + h * .5, z + 1.4 + h * .78, 'lab')
    return o

def stack_light(o, x, y, z, segs=('gray', 'blue', 'alu')):
    o.cyl(x, y, z, .55, 3, 'gray')
    zz = z + 3
    for m in segs:
        o.cyl(x, y, zz, .95, 1.6, m)
        zz += 1.6
    o.cyl(x, y, zz, .7, .5, 'dark')

def screen_y(o, y, x0, x1, z0, z1, kind='chart'):
    o.qy(y, x0, x1, z0, z1, 'scr')
    w, h = x1 - x0, z1 - z0
    if kind == 'chart':
        vals = [.25, .38, .32, .55, .48, .7, .62, .82]
        pts = [(x0 + w * (.08 + .84 * i / (len(vals) - 1)), y + .01, z0 + h * (.12 + .7 * v)) for i, v in enumerate(vals)]
        o.poly([(x0 + w * .08, y + .01, z0 + h * .12)] + pts + [(x0 + w * .92, y + .01, z0 + h * .12)], 'area')
        o.pl(pts, 'glw')
    else:
        for k in range(4):
            zz = z1 - h * (.22 + k * .2)
            o.line((x0 + w * .1, y + .01, zz), (x0 + w * (.45 + .1 * (k % 3)), y + .01, zz), 'scrl')
        o.qy(y + .01, x0 + w * .68, x0 + w * .9, z0 + h * .18, z1 - h * .2, 'scrb')

def floor_lane(sc, pts, cls='lane'):
    sc.fl.pl([(p[0], p[1], .03) for p in pts], cls)


# ---------- SCM: 입고 도크 ----------
def scm():
    s = Scene()
    o = s.obj(0, 0, 0, 100, 6, 38)
    o.box(0, 0, 0, 100, 6, 36, 'mid')
    for xx in (10, 40, 76):
        o.line((xx, 6.01, 0), (xx, 6.01, 36), 'det')
    for (a, b, op) in ((14, 34, 30), (50, 72, 20)):
        o.qy(6.01, a - 1, b + 1, 8, 31.5, 'gray-l')
        o.qy(6.02, a, b, 8, 30, 'void')
        for zz in [op + k * 1.6 for k in range(int((30 - op) / 1.6))]:
            o.qy(6.03, a, b, zz, zz + 1.4, 'alu-l')
        o.qy(6.03, a, b, op - .6, op, 'gray-r')
    o.box(0, 0, 36, 100, 6.6, 1.6, 'gray')
    # 도크
    o = s.obj(0, 6, 0, 100, 26, 8)
    o.box(0, 6, 0, 100, 20, 8, 'gray')
    o.qz(8.01, 14, 34, 6.5, 22, 'mid-t')
    for t in range(15, 34, 2):
        o.line((t, 6.5, 8.02), (t + 1, 22, 8.02), 'det')
    o.line((0, 26, 7.2), (100, 26, 7.2), 'det')
    for bx in (12, 34.5, 47.5, 72.5):
        s.box(bx, 26, 2, 2.5, 1.2, 4.5, 'dark', shadow=False)
    # 도크 위 팔레트
    for i in range(2):
        for j in range(2):
            pass
    pallet_load(s, 16, 9, 8, 16, 12, 10)
    pallet_load(s, 80, 10, 8, 12, 11, 7)
    # 컨베이어
    for yy in (30, 46, 62, 78, 92):
        s.box(56.5, yy, 0, 1.2, 1.2, 9, 'gray', hl=False, shadow=False)
        s.box(63.3, yy, 0, 1.2, 1.2, 9, 'gray', hl=False, shadow=False)
    o = s.obj(55, 8, 9, 66, 97, 12)
    o.box(55, 8, 9, 11, 89, 3, 'gray')
    o.qz(12.01, 56, 65, 8, 97, 'dark-t')
    for yy in range(9, 97, 2):
        o.line((56, yy, 12.02), (65, yy, 12.02), 'roll')
    s.box(54, 8, 11, 1, 89, 2.6, 'alu')
    s.box(66, 8, 11, 1, 89, 2.6, 'alu')
    for yy in (14, 36, 58, 80):
        o = s.obj(57, yy, 12, 64, yy + 7, 19.5)
        crate(o, 57, yy, 12, 7, 7, 7)
    # 스캔 게이트 (액센트)
    s.box(51.5, 66, 0, 2, 2, 26, 'alu')
    s.box(67.5, 66, 0, 2, 2, 26, 'alu')
    o = s.obj(51.5, 66, 26, 69.5, 68, 29)
    o.box(51.5, 66, 26, 18, 2, 3, 'gray')
    o.qy(68.01, 53.5, 67.5, 26.6, 27.6, 'glowbar')
    o.qy(68.02, 59, 62, 27.9, 28.5, 'scrb')
    s.ov.poly([(54, 67, 26), (66, 67, 26), (66, 67, 13), (54, 67, 13)], 'beam')
    # 바닥 적치
    for (x, y, h) in ((14, 44, 9), (14, 60, 12), (30, 44, 6), (82, 44, 10), (82, 60, 8)):
        pallet_load(s, x, y, 0, 12, 11, h)
    floor_lane(s, [(50, 28), (50, 99)])
    floor_lane(s, [(72, 28), (72, 99)])
    floor_lane(s, [(8, 40), (46, 40), (46, 78), (8, 78), (8, 40)], 'zone')
    return s


# ---------- PP: 사출 라인 + 스케줄 보드 ----------
def machine(s, x0, y0, hi=False):
    o = s.obj(x0, y0, 0, x0 + 56, y0 + 14, 9)
    o.box(x0, y0, 0, 56, 14, 9, 'mid')
    for k in range(6):
        xx = x0 + 32 + k * 3.2
        o.qy(y0 + 14.01, xx, xx + 1.8, 2.5, 6.5, 'void')
    o.line((x0, y0 + 14.01, 8), (x0 + 56, y0 + 14.01, 8), 'det')
    # 형체부
    o = s.obj(x0 + 1, y0 + 1, 9, x0 + 25, y0 + 13, 29)
    o.box(x0 + 1, y0 + 1, 9, 24, 12, 13, 'alu')
    o.qy(y0 + 13.01, x0 + 3, x0 + 23, 11.5, 20, 'glass')
    o.line((x0 + 13, y0 + 13.02, 11.5), (x0 + 13, y0 + 13.02, 20), 'hl')
    for zz in (14.5, 17):
        o.line((x0 + 4, y0 + 13.03, zz), (x0 + 22, y0 + 13.03, zz), 'scrl')
    for yy in (y0 + 3, y0 + 11):
        o.line((x0 + 2, yy, 22.02), (x0 + 24, yy, 22.02), 'det')
    stack_light(o, x0 + 4, y0 + 4, 22, ('gray', 'blue' if hi else 'alu', 'alu'))
    # 고정판
    s.box(x0 + 25, y0, 9, 3, 14, 17, 'gray')
    # 사출부
    o = s.obj(x0 + 28, y0 + 1, 9, x0 + 56, y0 + 13, 31)
    o.box(x0 + 28, y0 + 3, 9, 20, 8, 4, 'gray')
    xx = x0 + 28
    o.prismx(xx, xx + 2, octo(y0 + 7, 17, 1.6), 'alu')
    xx += 2
    for k in range(5):
        o.prismx(xx, xx + 2.6, octo(y0 + 7, 17, 3.1), 'gray')
        o.prismx(xx + 2.6, xx + 3.6, octo(y0 + 7, 17, 2.6), 'alu')
        xx += 3.6
    o.box(x0 + 40, y0 + 5.5, 20, 4, 3, 3, 'gray')
    o.frustum(x0 + 38, y0 + 3, 23, 8, 8, 7, 2, 'alu')
    o.box(x0 + 48, y0 + 2, 9, 8, 10, 14, 'mid')
    o.qy(y0 + 12.01, x0 + 49, x0 + 55, 11, 21, 'gray-l')
    for zz in (13, 15, 17, 19):
        o.line((x0 + 49.5, y0 + 12.02, zz), (x0 + 54.5, y0 + 12.02, zz), 'det')
    # HMI
    o = s.obj(x0 + 30, y0 + 15.5, 0, x0 + 38, y0 + 18.5, 21)
    o.box(x0 + 33.3, y0 + 16.3, 0, 1.4, 1.4, 13, 'gray', hl=False)
    o.box(x0 + 30, y0 + 15.5, 13, 8, 3, 7, 'dark')
    screen_y(o, y0 + 18.51, x0 + 30.7, x0 + 37.3, 13.7, 19.3, 'chart' if hi else 'list')
    # 제품 상자
    pallet_load(s, x0 + 18, y0 + 16, 0, 8, 7, 5)

def pp():
    s = Scene()
    s.box(10, 3, 0, 2, 2, 10, 'gray', hl=False)
    s.box(68, 3, 0, 2, 2, 10, 'gray', hl=False)
    o = s.obj(8, 2, 10, 72, 6, 38)
    o.box(8, 2, 10, 64, 4, 28, 'mid')
    o.qy(6.01, 10, 70, 12, 36, 'scr')
    o.qy(6.02, 10, 70, 33, 36, 'scrh')
    for k in range(1, 12):
        xx = 10 + k * 5
        o.line((xx, 6.02, 12), (xx, 6.02, 33), 'gridl')
    rows = [[(12, 30, 'bar'), (31, 44, 'bar'), (46, 60, 'barh')],
            [(14, 26, 'bar'), (27, 47, 'bara'), (49, 66, 'bar')],
            [(11, 22, 'bar'), (24, 40, 'bar'), (42, 58, 'bar')],
            [(16, 34, 'bar'), (36, 52, 'barh'), (54, 68, 'bar')],
            [(12, 20, 'bar'), (22, 44, 'bar'), (47, 63, 'bar')]]
    for r, row in enumerate(rows):
        z = 29.5 - r * 4
        for a, b, c in row:
            o.qy(6.03, a, b, z, z + 2.2, c)
    o.line((44, 6.04, 12), (44, 6.04, 35.5), 'now')
    machine(s, 10, 26, hi=True)
    machine(s, 10, 56)
    for (y, h) in ((30, 10), (46, 6), (62, 12), (78, 8)):
        pallet_load(s, 78, y, 0, 12, 11, h)
    floor_lane(s, [(72, 22), (72, 99)])
    floor_lane(s, [(6, 22), (100, 22)])
    return s


# ---------- MNT: 정비 중인 설비 ----------
def mnt():
    s = Scene()
    o = s.obj(18, 22, 0, 70, 62, 6)
    o.box(18, 22, 0, 52, 40, 6, 'mid')
    o = s.obj(20, 24, 6, 68, 60, 40)
    o.box(20, 24, 6, 48, 36, 30, 'alu')
    # 열린 점검구 내부
    o.qy(60.01, 30, 50, 10, 32, 'void')
    o.qy(60.02, 31.5, 39, 12, 22, 'gray-r')
    o.qy(60.02, 41, 48.5, 12, 18, 'gray-r')
    o.qy(60.02, 31.5, 48.5, 24.5, 30.5, 'gray-r')
    for xx in range(33, 48, 2):
        o.qy(60.03, xx, xx + 1, 25.5, 29.5, 'alu-l')
    for zz in (14, 16, 18, 20):
        o.line((32.5, 60.03, zz), (38, 60.03, zz), 'scrl')
    o.qy(60.03, 43, 46.5, 13.5, 16.5, 'scrb')
    o.pl([(39, 60.03, 17), (41, 60.03, 17), (41, 60.03, 21), (47, 60.03, 21), (47, 60.03, 24.5)], 'wire')
    # 측면 패널
    o.qy(60.01, 52, 66, 10, 32, 'alu-l')
    for zz in range(12, 31, 2):
        o.line((54, 60.02, zz), (64, 60.02, zz), 'det')
    o.qx(68.01, 28, 56, 10, 32, 'alu-r')
    o.line((68.02, 42, 10), (68.02, 42, 32), 'det')
    o.qx(68.02, 46, 54, 26, 30, 'lab')
    for yy in range(30, 40, 2):
        o.line((68.02, yy, 13), (68.02, yy, 23), 'det')
    o.cyl(36, 38, 36, 6, 2.5, 'gray')
    o.cz(38.52, 36, 38, 4.6, 'void')
    for a in range(0, 360, 45):
        r = math.radians(a)
        o.line((36, 38, 38.53), (36 + 4.4 * math.cos(r), 38 + 4.4 * math.sin(r), 38.53), 'blade')
    o.box(52, 30, 36, 10, 10, 3, 'gray')
    # 열린 문
    o = s.obj(50, 60, 10, 51, 80, 32)
    o.box(50, 60, 10, 1, 20, 22, 'alu')
    o.qx(51.01, 62, 78, 12, 30, 'alu-l')
    for zz in range(14, 29, 2):
        o.line((51.02, 64, zz), (51.02, 76, zz), 'det')
    o.qx(51.02, 72, 75.5, 22, 26.5, 'tag')
    o.line((51.03, 73.75, 26.5), (51.03, 73.75, 28), 'wire')
    # 공구 카트
    o = s.obj(74, 62, 0, 88, 72, 19)
    for (wx, wy) in ((74.6, 62.6), (86.2, 62.6), (74.6, 70.2), (86.2, 70.2)):
        o.box(wx, wy, 0, 1.2, 1.2, 2, 'dark', hl=False)
    o.box(74, 62, 2, 14, 10, 14, 'mid')
    for k in range(4):
        z0 = 3 + k * 3.2
        o.qy(72.01, 75, 87, z0, z0 + 2.8, 'mid-l')
        o.line((79, 72.02, z0 + 2.1), (83, 72.02, z0 + 2.1), 'hl')
    for k in range(3):
        o.qx(88.01, 63, 71, 3 + k * 4.4, 6.8 + k * 4.4, 'mid-r')
    o.qz(16.01, 74.6, 87.4, 62.6, 71.4, 'dark-t')
    o.poly([(77.6, 66.2, 16.05), (84.2, 66.2, 16.05), (84.2, 67.4, 16.05), (77.6, 67.4, 16.05)], 'tool')
    o.poly([(84, 65.6, 16.05), (86.6, 65.6, 16.05), (86.6, 66.3, 16.05), (85.4, 66.3, 16.05),
            (85.4, 67.3, 16.05), (86.6, 67.3, 16.05), (86.6, 68, 16.05), (84, 68, 16.05)], 'tool')
    o.cz(16.05, 76.4, 66.8, 1.4, 'tool', 20)
    o.cz(16.06, 76.4, 66.8, .7, 'dark-t', 16)
    o.pl([(76, 69.6, 16.4), (82, 69.6, 16.4)], 'drv')
    o.pl([(82, 69.6, 16.4), (85.6, 69.6, 16.4)], 'drvh')
    o.box(80, 63, 16, 6, 2.2, 2.5, 'blue')
    # 진단 태블릿 스탠드
    o = s.obj(8, 66, 0, 16, 70, 22)
    o.box(11.4, 67.4, 0, 1.2, 1.2, 15, 'gray', hl=False)
    o.box(8, 66, 15, 8, 4, 7, 'dark')
    screen_y(o, 70.01, 8.7, 15.3, 15.7, 21.3, 'chart')
    # 안전 구역
    floor_lane(s, [(14, 18), (74, 18), (74, 86), (14, 86), (14, 18)], 'zone')
    for px in (14, 44, 74):
        o = s.obj(px - 1, 85, 0, px + 1, 87, 9)
        o.cyl(px, 86, 0, 1.3, .6, 'dark')
        o.cyl(px, 86, .6, .5, 8.4, 'alu')
    s.ov.pl([(14, 86, 8), (29, 86, 6.6), (44, 86, 8), (59, 86, 6.6), (74, 86, 8)], 'chain')
    return s


# ---------- RPT: 데이터 대시보드 판 ----------
def rpt():
    s = Scene()
    o = s.obj(8, 8, 0, 92, 92, 3)
    o.box(8, 8, 0, 84, 84, 3, 'dark')
    for g in range(15, 92, 7):
        o.line((g, 9, 3.01), (g, 91, 3.01), 'gridl')
        o.line((9, g, 3.01), (91, g, 3.01), 'gridl')
    o.pl([(9, 91, 3.02), (91, 91, 3.02), (91, 9, 3.02)], 'edge')
    o = s.obj(12, 10, 3, 88, 12, 31)
    o.box(12, 10, 3, 76, 2, 28, 'mid')
    o.qy(12.01, 14, 86, 5, 29, 'scr')
    for zz in (9, 14, 19, 24):
        o.line((16, 12.02, zz), (84, 12.02, zz), 'gridl')
    vals = [6, 9, 8, 12, 11, 15, 14, 18, 17, 21]
    pts = [(16 + i * 68 / 9, 12.03, 6 + v) for i, v in enumerate(vals)]
    o.poly([(16, 12.03, 6)] + pts + [(84, 12.03, 6)], 'area')
    o.pl(pts, 'glw')
    for p in pts[-1:]:
        o.cy(12.04, p[0], p[2], .8, 'dot', 12)
    heights = [[10, 14, 12, 18], [13, 17, 22, 27], [9, 15, 20, 34]]
    for r, yy in enumerate((24, 42, 60)):
        for c, xx in enumerate((18, 34, 50, 66)):
            h = heights[r][c]
            m = 'blue' if (r, c) == (2, 3) else ('alu' if r == 2 else ('gray' if r == 1 else 'mid'))
            o = s.obj(xx, yy, 3, xx + 9, yy + 9, 3 + h)
            o.box(xx, yy, 3, 9, 9, h, m)
            if m != 'blue':
                for k in range(1, int(h / 4)):
                    o.line((xx, yy + 9.01, 3 + k * 4), (xx + 9, yy + 9.01, 3 + k * 4), 'det')
    o = s.obj(66, 74, 3, 86, 90, 3.6)
    o.arcz(3.3, 77, 82, 4.5, 8, -90, 150, 'blue-t')
    o.arcz(3.3, 77, 82, 4.5, 8, 152, 230, 'alu-t')
    o.arcz(3.3, 77, 82, 4.5, 8, 232, 268, 'gray-t')
    o = s.obj(14, 76, 3, 40, 78, 13)
    o.box(14, 76, 3, 26, 2, 10, 'mid')
    o.qy(78.01, 15, 39, 4, 12, 'scr')
    for k, (a, b) in enumerate(((16, 24), (16, 30), (16, 21))):
        o.line((a, 78.02, 10.5 - k * 2.3), (b, 78.02, 10.5 - k * 2.3), 'scrl')
    o.qy(78.02, 31, 38, 5, 11, 'scrb')
    return s


# ---------- WH: 고층 랙 + 지게차 ----------
def wh():
    s = Scene()
    import random
    rnd = random.Random(7)
    ups = (6, 32, 58, 84)
    for row, y0 in enumerate((8, 46)):
        y1 = y0 + 12
        for xu in ups:
            s.box(xu, y0, 0, 1.5, 1.5, 50, 'alu', shadow=False)
            s.box(xu, y1 - 1.5, 0, 1.5, 1.5, 50, 'alu', shadow=False)
            o = s.obj(xu, y0 + 1.5, 0, xu + 1.5, y1 - 1.5, 50, shadow=False)
            zz = 2
            pts = []
            for k in range(8):
                pts.append((xu + .75, y0 + 1.5 if k % 2 == 0 else y1 - 1.5, zz + k * 6))
            o.pl(pts, 'brace')
        for b in range(3):
            xa = ups[b] + 1.5
            for zl in (16, 32, 48):
                s.box(xa, y0, zl - 2.4, 24.5, 1.2, 2.4, 'mid', shadow=False)
                s.box(xa, y1 - 1.2, zl - 2.4, 24.5, 1.2, 2.4, 'mid', shadow=False)
            for zl in (0, 16, 32):
                for px in (xa + .6, xa + 12.6):
                    if rnd.random() < .18:
                        continue
                    h = rnd.choice((8, 9.5, 11, 12))
                    m = 'blue' if (row, b, zl, px) == (1, 1, 16, xa + 12.6) else 'alu'
                    pallet_load(s, px, y0 + 1.5, zl, 11.2, 9, h, m)
    # 지게차
    o = s.obj(40, 20.6, 0, 54, 42, 25)
    o.box(42.5, 22, 9, 1.4, 7.4, .8, 'gray', hl=False)
    o.box(47.6, 22, 9, 1.4, 7.4, .8, 'gray', hl=False)
    o.box(41, 21.4, 9.8, 10, 8.2, 1.3, 'dark', hl=False)
    o.box(41.4, 21.8, 11.1, 9.2, 7.4, 8, 'alu')
    o.line((41.4, 29.21, 15), (50.6, 29.21, 15), 'det')
    o.box(41, 29.3, 1, 1.2, 1.2, 24, 'dark')
    o.box(49.8, 29.3, 1, 1.2, 1.2, 24, 'dark')
    for zz in (8, 16, 24):
        o.box(42.2, 29.5, zz, 7.6, .8, .9, 'gray', hl=False)
    o.box(41, 30.5, 1, 10, 7, 9, 'gray')
    o.box(41, 37.5, 1, 10, 3.2, 10.5, 'mid')
    o.line((41, 40.71, 9), (51, 40.71, 9), 'det')
    o.box(43.5, 33, 10, 5, 3, 1.5, 'dark')
    o.box(43.5, 35.5, 11.5, 5, .8, 4.5, 'dark')
    for (px, py) in ((41.2, 31), (41.2, 38.8)):
        o.box(px, py, 10, .7, .7, 12, 'dark', hl=False)
    for (px, py) in ((50.1, 31), (50.1, 38.8)):
        o.box(px, py, 10, .7, .7, 12, 'dark', hl=False)
    o.box(41, 30.8, 22, 9.8, 8.7, .8, 'gray')
    for yy in (33, 35, 37):
        o.line((41, yy, 22.81), (50.8, yy, 22.81), 'det')
    o.cyl(46, 35, 22.8, .7, 1.1, 'blue')
    for wy in (33, 38.5):
        o.cx(51.02, wy, 2.6, 2.6, 'tire', 28)
        o.cx(51.04, wy, 2.6, 1.2, 'hub', 20)
    floor_lane(s, [(2, 24.5), (98, 24.5)])
    floor_lane(s, [(2, 42.5), (98, 42.5)])
    s.fl.poly([(60, 32, .04), (66, 32, .04), (66, 30.5, .04), (69, 33.5, .04), (66, 36.5, .04), (66, 35, .04), (60, 35, .04)], 'arrow')
    return s


# ---------- FG: 컨테이너 트럭 출하 도크 ----------
def fg():
    s = Scene()
    o = s.obj(0, 0, 0, 100, 6, 40)
    o.box(0, 0, 0, 100, 6, 38, 'mid')
    o.box(0, 0, 38, 100, 6.6, 1.6, 'gray')
    o.qy(6.01, 20, 50, 7, 36, 'dark-l')
    o.qy(6.02, 23, 47, 9, 33, 'void')
    o.qy(6.01, 60, 82, 8, 32, 'gray-l')
    o.qy(6.02, 61, 81, 9, 31, 'void')
    for k in range(6):
        zz = 20 + k * 1.8
        o.qy(6.03, 61, 81, zz, zz + 1.5, 'alu-l')
    o.qy(6.03, 52, 56, 26, 30, 'glowbar')
    for xx in (12, 90):
        o.line((xx, 6.01, 0), (xx, 6.01, 38), 'det')
    s.box(0, 6, 0, 56, 8, 9, 'gray')
    o = s.obj(56, 6, 0, 100, 34, 9)
    o.box(56, 6, 0, 44, 28, 9, 'gray')
    o.line((56, 34.01, 8.2), (100, 34.01, 8.2), 'det')
    for i in range(2):
        for j in range(2):
            pallet_load(s, 60 + i * 15, 9 + j * 12, 9, 12, 10, 9 + (i + j) % 2 * 2)
    # 트레일러
    o = s.obj(24, 14, 0, 46.2, 72, 32)
    o.box(26, 16, 4, 18, 54, 5, 'dark', hl=False)
    for wy in (20, 26):
        o.cx(46.02, wy, 3.4, 3.2, 'tire', 28)
        o.cx(46.04, wy, 3.4, 1.5, 'hub', 20)
    o.box(30, 60, 0, 1, 1, 5, 'gray', hl=False)
    o.box(24, 14, 9, 22, 58, 23, 'alu')
    for yy in [14 + k * 2.2 for k in range(1, 27)]:
        o.line((46.01, yy, 9.6), (46.01, yy, 31.4), 'rib')
    for xx in range(26, 46, 3):
        o.line((xx, 14, 32.01), (xx, 72, 32.01), 'det')
    o.qy(72.01, 25, 45, 10, 31, 'alu-l')
    o.line((24, 72.02, 28), (46, 72.02, 28), 'det')
    o.qx(46.02, 62, 70, 27.6, 28.6, 'glowbar')
    # 트랙터
    o = s.obj(24, 73, 0, 46.2, 94, 29)
    o.box(26, 73, 3, 18, 20, 5, 'dark', hl=False)
    for wy in (76.5, 89):
        o.cx(46.02, wy, 3.4, 3.2, 'tire', 28)
        o.cx(46.04, wy, 3.4, 1.5, 'hub', 20)
    o.box(24, 80, 7, 22, 13, 16, 'mid')
    o.frustum(25, 80, 23, 20, 8, 5, 1.5, 'gray')
    o.qy(93.01, 25.5, 44.5, 15, 22, 'glass')
    o.line((35, 93.02, 15), (35, 93.02, 22), 'hl')
    o.qy(93.01, 29, 41, 8, 13, 'dark-l')
    for zz in (9, 10.2, 11.4):
        o.line((29.5, 93.02, zz), (40.5, 93.02, zz), 'det')
    o.qy(93.02, 25.5, 28, 10, 11.5, 'lamp')
    o.qy(93.02, 42, 44.5, 10, 11.5, 'lamp')
    o.qx(46.01, 84, 91, 15, 22, 'glass')
    o.line((46.02, 83, 8), (46.02, 83, 22.5), 'det')
    o.box(46.2, 80, 4.5, 1.2, 8, 1, 'gray', hl=False)
    s.box(47.5, 19, 0, 1.6, 2.2, 1.8, 'blue')
    floor_lane(s, [(20, 14), (20, 99)])
    floor_lane(s, [(50, 14), (50, 99)])
    return s


# ---------- MD: 서버 랙 + 데이터 블록 ----------
def md():
    s = Scene()
    for (tx, ty) in ((20, 50), (30, 50), (20, 60)):
        for a in range(3):
            for b in range(3):
                s.fl.cz(.04, tx + 2 + a * 3, ty + 2 + b * 3, .35, 'perf', 10)
    for i, xr in enumerate((8, 23, 38, 53)):
        o = s.obj(xr, 14, 0, xr + 14, 32, 44)
        o.box(xr, 14, 0, 14, 18, 44, 'mid')
        o.qy(32.01, xr + 1, xr + 13, 2, 42, 'dark-l')
        for k in range(12):
            z0 = 3.5 + k * 3.2
            o.qy(32.02, xr + 2, xr + 12, z0, z0 + 2.4, 'gray-l')
            o.line((xr + 5, 32.03, z0 + 1.2), (xr + 10.5, 32.03, z0 + 1.2), 'det')
            if (k + i) % 3 != 1:
                o.cy(32.03, xr + 3, z0 + 1.2, .35, 'led' if (k + i) % 5 else 'ledw', 8)
        if xr == 53:
            o.qx(67.01, 16, 30, 2, 42, 'mid-r')
            for zz in range(6, 40, 4):
                o.line((67.02, 17, zz), (67.02, 29, zz), 'det')
        s.box(xr + 6, 21, 44, 2, 2, 2, 'gray', hl=False, shadow=False)
    o = s.obj(8, 20, 46, 67, 26, 47.6)
    o.box(8, 20, 46, 59, 6, 1.6, 'alu')
    for yy in (21.5, 23, 24.5):
        o.line((8, yy, 47.61), (67, yy, 47.61), 'cable')
    cubes = {(0, 0): 3, (1, 0): 2, (2, 0): 1, (0, 1): 2, (1, 1): 4, (2, 1): 2, (0, 2): 1, (1, 2): 2, (2, 2): 3}
    for (a, b), n in cubes.items():
        for k in range(n):
            x, y, z = 58 + a * 9, 50 + b * 9, k * 8.6
            m = 'blue' if (a, b, k) == (1, 1, 3) else ('alu' if k == n - 1 else 'gray')
            o = s.obj(x, y, z, x + 8, y + 8, z + 8)
            o.box(x, y, z, 8, 8, 8, m)
            if m != 'blue':
                o.qy(y + 8.01, x + 1.2, x + 6.8, z + 1.2, z + 6.8, m + '-in')
    for k, zz in enumerate((0, 7, 14)):
        o = s.obj(17, 61, zz, 35, 79, zz + 5.5)
        o.cyl(26, 70, zz, 9, 5.5, 'alu' if k < 2 else 'gray', 'gray-t' if k < 2 else 'blue-t')
    floor_lane(s, [(4, 38), (96, 38)])
    return s


# ---------- SYS: 제어반·캐비닛 ----------
def sys_():
    s = Scene()
    for i, xc in enumerate((6, 25, 44, 63)):
        o = s.obj(xc, 8, 0, xc + 18, 24, 50 if i == 3 else 46)
        o.box(xc, 8, 0, 18, 16, 3, 'dark', hl=False)
        o.box(xc, 8, 3, 18, 16, 43, 'mid')
        o.qx(xc + 18.01, 10, 22, 6, 42, 'mid-r')
        if i == 0:
            o.line((xc + 9, 24.01, 4), (xc + 9, 24.01, 45), 'det')
            for hx in (xc + 7.6, xc + 10.4):
                o.line((hx, 24.02, 22), (hx, 24.02, 27), 'hl')
            for k in range(5):
                o.line((xc + 2, 24.02, 6 + k * 1.4), (xc + 7, 24.02, 6 + k * 1.4), 'det')
                o.line((xc + 11, 24.02, 6 + k * 1.4), (xc + 16, 24.02, 6 + k * 1.4), 'det')
            o.qy(24.02, xc + 2, xc + 7, 40, 42.5, 'lab')
        if i == 1:
            o.qy(24.01, xc + 2, xc + 16, 24, 40, 'dark-l')
            screen_y(o, 24.02, xc + 3, xc + 15, 25, 39, 'chart')
            for k, bx in enumerate((xc + 4, xc + 7.5, xc + 11)):
                o.cy(24.02, bx, 19, 1, 'btn' if k else 'btnb', 16)
            o.qy(24.02, xc + 3, xc + 15, 8, 14, 'gray-l')
            for k in range(3):
                o.line((xc + 4, 24.03, 9.5 + k * 1.6), (xc + 14, 24.03, 9.5 + k * 1.6), 'det')
        if i == 2:
            o.qy(24.01, xc + 1, xc + 17, 4, 45, 'void')
            for zz in (12, 22, 32):
                o.qy(24.02, xc + 2, xc + 16, zz, zz + .8, 'alu-l')
                for k in range(6):
                    o.qy(24.03, xc + 2.5 + k * 2.2, xc + 4.2 + k * 2.2, zz + .8, zz + 6, 'alu-r' if k != 2 else 'blue-l')
            o.qy(24.02, xc + 2, xc + 16, 39, 43, 'gray-r')
        if i == 3:
            o.line((xc + 9, 24.01, 4), (xc + 9, 24.01, 45), 'det')
            for k in range(8):
                o.line((xc + 3, 24.02, 30 + k * 1.3), (xc + 15, 24.02, 30 + k * 1.3), 'det')
            stack_light(o, xc + 14, 12, 46)
    o = s.obj(62, 24, 4, 62.8, 41, 44)
    o.box(62, 24, 4, .8, 17, 40, 'alu')
    o.qx(62.81, 26, 39, 7, 41, 'alu-l')
    o.line((62.82, 30, 24), (62.82, 30, 28), 'hl')
    # 콘솔
    o = s.obj(22, 56, 0, 70, 70, 31)
    o.box(22, 56, 0, 48, 14, 16, 'gray')
    o.line((22, 70.01, 2), (70, 70.01, 2), 'det')
    for xx in (34, 46, 58):
        o.line((xx, 70.01, 2), (xx, 70.01, 15), 'det')
    o.prismx(22, 70, [(56, 16), (70, 16), (70, 17.2), (56, 21)], 'alu')

    def slope(x, y):
        return 17.2 + (70 - y) / 14 * 3.8 + .03
    for k in range(9):
        bx = 26 + k * 4.6
        o.poly([(bx, 66, slope(bx, 66)), (bx + 2.6, 66, slope(bx, 66)), (bx + 2.6, 68, slope(bx, 68)), (bx, 68, slope(bx, 68))],
               'blue-t' if k == 4 else 'dark-t')
    for i in range(3):
        mx = 25 + i * 15
        o.box(mx + 5, 57.5, 21, 2, 1, 2.5, 'dark', hl=False)
        o.box(mx, 57, 23.5, 12, 1, 8, 'dark')
        screen_y(o, 58.01, mx + .6, mx + 11.4, 24.1, 30.9, 'chart' if i == 1 else 'list')
    s.fl.qz(.03, 33, 38, 24, 56, 'trench')
    for yy in range(28, 56, 4):
        s.fl.line((33, yy, .04), (38, yy, .04), 'det')
    floor_lane(s, [(4, 48), (96, 48)])
    return s


# ---------- 32px 단순화 ----------
def mini(kind):
    s = Scene(plate=False)
    if kind == 'scm':
        o = s.obj(0, 0, 0, 10, 34, 5)
        o.box(0, 0, 3, 10, 34, 2, 'gray')
        o = s.obj(1.5, 3, 5, 8.5, 10, 12); o.box(1.5, 3, 5, 7, 7, 7, 'alu')
        o = s.obj(1.5, 20, 5, 8.5, 27, 12); o.box(1.5, 20, 5, 7, 7, 7, 'blue')
    if kind == 'pp':
        s.box(0, 0, 0, 34, 10, 6, 'mid')
        s.box(1, 1, 6, 13, 8, 9, 'alu')
        s.box(14, 0, 6, 2, 10, 11, 'gray')
        o = s.obj(16, 1, 6, 34, 9, 22)
        o.prismx(16, 30, octo(5, 11, 2.4, 8), 'gray')
        o.frustum(22, 1.5, 13.4, 7, 7, 6, 2, 'blue')
        o.box(30, 1, 6, 4, 8, 9, 'mid')
    if kind == 'mnt':
        o = s.obj(0, 0, 0, 24, 20, 22)
        o.box(0, 0, 0, 24, 20, 22, 'alu')
        o.qy(20.01, 4, 14, 4, 18, 'void')
        o.qy(20.02, 6, 12, 10, 13, 'scrb')
        o = s.obj(14, 20, 4, 15, 30, 18); o.box(14, 20, 4, 1, 10, 14, 'gray')
    if kind == 'rpt':
        s.box(0, 0, 0, 30, 12, 1.5, 'dark', hl=False)
        for k, h in enumerate((8, 14, 22)):
            s.box(2 + k * 9.5, 2.5, 1.5, 7, 7, h, 'blue' if k == 2 else 'alu')
    if kind == 'wh':
        for xu in (0, 24):
            for yu in (0, 8.5):
                s.box(xu, yu, 0, 1.5, 1.5, 28, 'alu')
        for zl in (12, 26):
            s.box(1.5, 0, zl - 2, 22.5, 1.2, 2, 'mid')
            s.box(1.5, 8.8, zl - 2, 22.5, 1.2, 2, 'mid')
        s.box(3, 1.5, 0, 9, 7, 8, 'alu')
        s.box(13.5, 1.5, 12, 9, 7, 9, 'blue')
        s.box(3, 1.5, 12, 9, 7, 7, 'alu')
    if kind == 'fg':
        o = s.obj(0, 0, 0, 12, 46, 20)
        o.box(1, 2, 2, 10, 42, 3, 'dark', hl=False)
        for wy in (6, 38):
            o.cx(11.02, wy, 2.4, 2.3, 'tire', 20)
        o.box(0, 0, 5, 12, 30, 14, 'alu')
        o.box(0, 32, 4, 12, 12, 12, 'mid')
        o.qy(44.01, 1, 11, 10, 15, 'glass')
    if kind == 'md':
        for k, zz in enumerate((0, 6, 12)):
            o = s.obj(0, 0, zz, 20, 20, zz + 4.5)
            o.cyl(10, 10, zz, 10, 4.5, 'alu', 'blue-t' if k == 2 else 'gray-t')
    if kind == 'sys':
        o = s.obj(0, 0, 0, 16, 12, 34)
        o.box(0, 0, 0, 16, 12, 28, 'mid')
        o.qy(12.01, 2, 14, 13, 24, 'scr')
        o.pl([(3, 12.02, 15), (6, 12.02, 18), (9, 12.02, 17), (13, 12.02, 22)], 'glw')
        o.qy(12.01, 2, 14, 3, 9, 'gray-l')
        stack_light(o, 12, 4, 28, ('blue', 'alu'))
    return s


MATS = {
    #        top a/b,              left a/b,            right a/b
    'plate': ('#141c2c', '#101727', '#0d1320', '#0a0f1a', '#080c15', '#070a12'),
    'mid':   ('#343e55', '#2b3449', '#222a3b', '#1c2333', '#171d2a', '#131823'),
    'gray':  ('#727985', '#5f6672', '#4a505b', '#3d424c', '#30343c', '#272a31'),
    'alu':   ('#d7dbe2', '#b9bfc9', '#979ea9', '#808793', '#626873', '#50555e'),
    'dark':  ('#262a32', '#1f232a', '#181b21', '#14171c', '#101216', '#0d0f12'),
    'blue':  ('#a9d0ff', '#7fb4f6', '#5b98e6', '#4581d4', '#3768b5', '#2c579a'),
}

def defs():
    g = []
    for m, c in MATS.items():
        for i, face in enumerate('tlr'):
            a, b = c[i * 2], c[i * 2 + 1]
            vec = 'x1="0" y1="0" x2="1" y2="1"' if face == 't' else ('x1="0" y1="0" x2="1" y2="0"' if face == 'l' else 'x1="0" y1="0" x2="0" y2="1"')
            g.append(f'<linearGradient id="g-{m}-{face}" {vec}><stop offset="0" stop-color="{a}"/><stop offset="1" stop-color="{b}"/></linearGradient>')
        g.append(f'<linearGradient id="g-{m}-c" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="{c[2]}"/>'
                 f'<stop offset=".45" stop-color="{c[3]}"/><stop offset="1" stop-color="{c[5]}"/></linearGradient>')
    g.append('<filter id="isoSoft" x="-20%" y="-20%" width="140%" height="140%"><feGaussianBlur stdDeviation="1.6"/></filter>')
    g.append('<filter id="isoGlow" x="-30%" y="-30%" width="160%" height="160%"><feGaussianBlur stdDeviation=".7" result="b"/>'
             '<feMerge><feMergeNode in="b"/><feMergeNode in="SourceGraphic"/></feMerge></filter>')
    return '<svg class="defs" aria-hidden="true" focusable="false"><defs>' + ''.join(g) + '</defs></svg>'

def mat_css():
    out = []
    for m in MATS:
        for face in 'tlrc':
            out.append(f'.{m}-{face}{{fill:url(#g-{m}-{face})}}')
        out.append(f'.{m}-in{{fill:none;stroke:rgba(255,255,255,.07);stroke-width:.3}}')
    return '\n'.join(out)


MODULES = [
    ('scm', 'SCM', '구매·발주 관리', '입고 도크 · 컨베이어 · 스캔 게이트', scm),
    ('pp', 'PP', '생산 계획', '사출 라인 · 작업 스케줄 보드', pp),
    ('mnt', 'MNT', '설비 보전', '점검구 개방 설비 · 공구 카트', mnt),
    ('rpt', 'RPT', '보고서', '데이터 기둥 · 추세 패널', rpt),
    ('wh', 'WH', '창고 관리', '고층 랙 · 팔레트 · 지게차', wh),
    ('fg', 'FG', '완제품(출하) 관리', '컨테이너 트럭 · 출하 도크', fg),
    ('md', 'MD', '마스터 데이터', '서버 랙 · 데이터 블록', md),
    ('sys', 'SYS', '시스템', '제어반 · 운영 콘솔', sys_),
]

CSS = r'''
:root{
  --bg:#05080f; --bg-2:#0a1020; --ink:#f5f5f7; --ink-2:#a1a1a6; --ink-3:#6e6e73;
  --card:rgba(255,255,255,.045); --card-hi:rgba(255,255,255,.075); --card-bd:rgba(255,255,255,.09);
  --stage:radial-gradient(120% 90% at 50% 0%, rgba(147,197,253,.10), rgba(147,197,253,0) 60%);
  --accent:#93c5fd; --accent-2:#5b98e6;
  --iso-seam:rgba(0,0,0,.28); --iso-hl:rgba(255,255,255,.32); --iso-det:rgba(255,255,255,.10);
  --iso-scr:#0a1424; --iso-glass:rgba(147,197,253,.16);
  --radius:28px; --font:"Inter",system-ui,-apple-system,"Segoe UI","Noto Sans KR",sans-serif;
}
*{box-sizing:border-box}
html,body{margin:0}
body{
  background:var(--bg);
  background-image:radial-gradient(60% 40% at 15% 0%, rgba(91,152,230,.16), transparent 70%),
                   radial-gradient(50% 40% at 90% 30%, rgba(147,197,253,.07), transparent 70%),
                   linear-gradient(180deg,var(--bg-2),var(--bg) 60%);
  background-attachment:fixed;
  color:var(--ink); font-family:var(--font); -webkit-font-smoothing:antialiased;
  letter-spacing:-.011em; overflow-x:hidden;
}
.defs{position:absolute;width:0;height:0;overflow:hidden}
.wrap{max-width:1240px;margin:0 auto;padding:72px 40px 96px}
.eyebrow{font-size:13px;font-weight:600;color:var(--accent);letter-spacing:.02em;margin:0 0 12px}
h1{font-size:clamp(32px,5vw,56px);line-height:1.05;font-weight:700;letter-spacing:-.035em;margin:0 0 16px}
.lead{font-size:clamp(16px,1.6vw,21px);line-height:1.45;color:var(--ink-2);max-width:720px;margin:0 0 56px;font-weight:400}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(270px,1fr));gap:20px}
.tile{
  position:relative;border-radius:var(--radius);background:var(--card);
  border:1px solid var(--card-bd);
  -webkit-backdrop-filter:blur(24px) saturate(150%);backdrop-filter:blur(24px) saturate(150%);
  box-shadow:inset 0 1px 0 rgba(255,255,255,.06),0 20px 40px -24px rgba(0,0,0,.6);
  overflow:hidden;transition:background .25s ease,transform .25s ease;
}
.tile:hover{background:var(--card-hi);transform:translateY(-2px)}
.stage{height:190px;padding:22px 18px 6px;background:var(--stage);display:flex;align-items:center;justify-content:center}
.stage svg{width:100%;height:100%}
.meta{padding:14px 24px 24px}
.code{font-size:12px;font-weight:600;color:var(--ink-3);letter-spacing:.04em;margin:0 0 4px}
.name{font-size:20px;font-weight:600;letter-spacing:-.02em;margin:0 0 6px}
.cap{font-size:13px;color:var(--ink-2);margin:0;line-height:1.4}
.sec{margin:72px 0 20px;font-size:13px;font-weight:600;color:var(--ink-3);letter-spacing:.02em}
.minis{display:flex;flex-wrap:wrap;gap:12px}
.mini{display:flex;align-items:center;gap:12px;padding:10px 16px 10px 10px;border-radius:18px;background:var(--card);border:1px solid var(--card-bd);
  -webkit-backdrop-filter:blur(20px);backdrop-filter:blur(20px)}
.mini .ic{width:44px;height:44px;border-radius:13px;display:grid;place-items:center;
  background:linear-gradient(180deg,rgba(255,255,255,.09),rgba(255,255,255,.03));box-shadow:inset 0 1px 0 rgba(255,255,255,.08)}
.mini svg{width:32px;height:32px}
.mini span{font-size:13px;font-weight:600;color:var(--ink-2)}
.notes{margin-top:56px;display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:24px;color:var(--ink-2);font-size:14px;line-height:1.5}
.notes b{display:block;color:var(--ink);font-weight:600;margin-bottom:4px}
@media (max-width:640px){
  .wrap{padding:40px 16px 64px}
  .grid{grid-template-columns:1fr}
  .lead{margin-bottom:36px}
  .stage{height:170px}
}
/* --- 아이소 일러스트 --- */
.iso polygon,.iso path,.iso ellipse{stroke:var(--iso-seam);stroke-width:.25;stroke-linejoin:round}
.iso polyline{fill:none;stroke-linecap:round;stroke-linejoin:round}
.hl{stroke:var(--iso-hl);stroke-width:.35}
.det{stroke:var(--iso-det);stroke-width:.3}
.fgrid{stroke:rgba(255,255,255,.035);stroke-width:.3}
.gridl{stroke:rgba(147,197,253,.09);stroke-width:.25;fill:none}
.shg{filter:url(#isoSoft)}
.iso .sh{fill:rgba(0,0,0,.55);stroke:none}
.iso .void{fill:#04060b}
.iso .scr{fill:var(--iso-scr);stroke:rgba(255,255,255,.06)}
.iso .scrh{fill:rgba(147,197,253,.08);stroke:none}
.iso .glass{fill:var(--iso-glass);stroke:rgba(255,255,255,.12)}
.iso .lab{fill:rgba(255,255,255,.78);stroke:none}
.iso .tag{fill:#e8ebf0;stroke:none}
.iso .area{fill:rgba(147,197,253,.12);stroke:none}
.glw{stroke:var(--accent);stroke-width:.55;filter:url(#isoGlow)}
.scrl{stroke:rgba(147,197,253,.45);stroke-width:.45}
.iso .scrb{fill:rgba(147,197,253,.55);stroke:none}
.iso .glowbar{fill:var(--accent);stroke:none;filter:url(#isoGlow)}
.iso .beam{fill:rgba(147,197,253,.10);stroke:none}
.iso .bar{fill:rgba(255,255,255,.16);stroke:none}
.iso .barh{fill:rgba(255,255,255,.30);stroke:none}
.iso .bara{fill:var(--accent);stroke:none;filter:url(#isoGlow)}
.now{stroke:#fff;stroke-width:.35;stroke-dasharray:1 .8}
.iso .dot{fill:#fff;stroke:none}
.iso .led{fill:rgba(147,197,253,.9);stroke:none}
.iso .ledw{fill:rgba(255,255,255,.75);stroke:none}
.iso .btn{fill:#8d939e;stroke:rgba(0,0,0,.4)}
.iso .btnb{fill:var(--accent);stroke:none}
.iso .tool{fill:#c4c9d1;stroke:rgba(0,0,0,.35)}
.drv{stroke:#c4c9d1;stroke-width:.4}
.drvh{stroke:#3b3f47;stroke-width:1.1}
.wire{stroke:rgba(147,197,253,.6);stroke-width:.35}
.blade{stroke:rgba(255,255,255,.18);stroke-width:.5}
.roll{stroke:rgba(255,255,255,.08);stroke-width:.35}
.rib{stroke:rgba(0,0,0,.16);stroke-width:.35}
.tape{stroke:rgba(0,0,0,.18);stroke-width:.7}
.brace{stroke:rgba(255,255,255,.22);stroke-width:.3}
.cable{stroke:rgba(147,197,253,.5);stroke-width:.4}
.edge{stroke:rgba(147,197,253,.35);stroke-width:.35}
.lane{stroke:rgba(255,255,255,.14);stroke-width:.5;stroke-dasharray:2 1.6}
.zone{stroke:rgba(147,197,253,.35);stroke-width:.45;stroke-dasharray:1.6 1.2}
.chain{stroke:#9aa1ad;stroke-width:.35;stroke-dasharray:.6 .4}
.iso .arrow{fill:rgba(255,255,255,.08);stroke:none}
.iso .tire{fill:#0b0c0f;stroke:rgba(255,255,255,.08)}
.iso .hub{fill:#8d939e;stroke:rgba(0,0,0,.4)}
.iso .lamp{fill:#eef2f7;stroke:none}
.iso .trench{fill:#0a0e16;stroke:rgba(255,255,255,.06)}
.iso .perf{fill:rgba(0,0,0,.6);stroke:none}
.mini-iso .hl{stroke-width:.5}
.mini-iso polygon,.mini-iso path,.mini-iso ellipse{stroke-width:.4}
'''

def build():
    tiles, minis = [], []
    for i, (k, code, name, cap, fn) in enumerate(MODULES):
        svg = fn().svg(f'{code} {name} 일러스트')
        tiles.append(f'<article class="tile"><div class="stage">{svg}</div><div class="meta">'
                     f'<p class="code">{code}</p><h2 class="name">{name}</h2><p class="cap">{cap}</p></div></article>')
        msvg = mini(k).svg(f'{code} 아이콘', 'iso mini-iso', pad=1.5)
        minis.append(f'<div class="mini"><div class="ic">{msvg}</div><span>{code}</span></div>')
    html = f'''<!doctype html>
<html lang="ko">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>아이소메트릭 공장</title>
<link rel="preconnect" href="https://fonts.googleapis.com">
<link rel="preconnect" href="https://fonts.gstatic.com" crossorigin>
<link href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&amp;family=Noto+Sans+KR:wght@400;500;700&amp;display=swap" rel="stylesheet">
<style>{CSS}
{mat_css()}
</style>
</head>
<body>
{defs()}
<main class="wrap">
<p class="eyebrow">시안 V3 · 아이소메트릭 산업 일러스트</p>
<h1>공장 전체를, 한 장면씩.</h1>
<p class="lead">30° 아이소메트릭 정투상으로 그린 공장 미니어처. 무광 알루미늄·스페이스 그레이·미드나이트 재질에 부드러운 그라데이션 조명, 색은 그레이 계열과 블루 하나로 절제했습니다.</p>
<section class="grid" aria-label="모듈">
{''.join(tiles)}
</section>
<p class="sec">작은 크기 · 32px 단순화</p>
<div class="minis">{''.join(minis)}</div>
<div class="notes">
<div><b>재질</b>알루미늄(밝은 면), 스페이스 그레이(기계·구조), 미드나이트(벽·바탕) 세 가지. 면마다 윗면→왼쪽→오른쪽 3단 명암에 그라데이션.</div>
<div><b>강조</b>장면마다 블루 한 곳만 — 스캔 게이트, 신호등, 선택 팔레트, 최고 지표처럼 의미 있는 지점.</div>
<div><b>디테일</b>셔터 슬랫·히터 밴드·랙 브레이싱·주름 컨테이너 등 가는 선은 저대비로 넣어 멀리서는 매끈하게.</div>
</div>
</main>
</body>
</html>
'''
    with open(OUT, 'w', encoding='utf-8') as fp:
        fp.write(html)
    print(len(html))

build()
