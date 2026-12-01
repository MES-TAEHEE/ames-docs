// PP-005 기간별 현황(열)·기간별 발주 — 머리글 경계(.mrppv-grip)를 끌어 열 너비 조정(11-30).
// 12-01: 끈 칸만 바뀐다(예전엔 숫자 칸 전체가 같이 바뀌었다).
//   data-k = 표 CSS 변수 이름들(--pv-item·car·uom·om·oq·op·ov, 합계 칸 --pv-t-종류) — 고정 열 위치가 같이 따라온다.
//   data-c = 기간 칸 id 들 — 같은 id(data-c)의 th·td 너비만 바꾼다. 월·주 머리글은 그 아래 칸들을 나눠 넓힌다.
// 놓으면 .NET(SetWidths)에 알려 저장한다. 손잡이 더블클릭 = 그 칸들을 기본 너비로.
const LIMIT = { item: [120, 520], car: [50, 240], uom: [40, 160], om: [60, 200], oq: [70, 240], op: [60, 200], ov: [110, 360] };
const DEF = [40, 400];
const keysOf = g => (g.dataset.k || g.dataset.c || '').split(' ').filter(x => x);
let dn = null;

function onDown(e) {
    const g = e.target instanceof Element ? e.target.closest('.mrppv-grip') : null;
    if (!g || !dn || e.button !== 0) return;
    const table = g.closest('table.mrppv');
    const keys = keysOf(g);
    if (!table || keys.length === 0) return;
    e.preventDefault();
    e.stopPropagation();
    const byVar = !!g.dataset.k;
    const cs = getComputedStyle(table);
    const cells = k => table.querySelectorAll(`[data-c="${k}"]`);
    const cols = keys.map(k => {
        const [min, max] = LIMIT[k] || DEF;
        let w0;
        if (byVar) w0 = parseFloat(cs.getPropertyValue('--pv-' + k));
        else { const c = cells(k)[0]; w0 = c ? parseFloat(c.style.width) || c.getBoundingClientRect().width : NaN; }
        return { k, min, max, w0: w0 || g.parentElement.getBoundingClientRect().width / keys.length, w: 0 };
    });
    cols.forEach(c => c.w = c.w0);
    const startX = e.clientX;
    g.classList.add('active');
    table.classList.add('resizing');
    document.body.style.cursor = 'col-resize';
    const move = ev => {
        const d = (ev.clientX - startX) / cols.length;
        for (const c of cols) {
            c.w = Math.round(Math.min(c.max, Math.max(c.min, c.w0 + d)));
            if (byVar) table.style.setProperty('--pv-' + c.k, c.w + 'px');
            else for (const el of cells(c.k)) { el.style.width = el.style.minWidth = el.style.maxWidth = c.w + 'px'; }
        }
    };
    const up = () => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        document.body.style.cursor = '';
        g.classList.remove('active');
        table.classList.remove('resizing');
        const changed = cols.filter(c => c.w !== c.w0);
        if (changed.length && dn) dn.invokeMethodAsync('SetWidths', Object.fromEntries(changed.map(c => [c.k, c.w]))).catch(() => { });
    };
    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
}

function onDbl(e) {
    const g = e.target instanceof Element ? e.target.closest('.mrppv-grip') : null;
    if (!g || !dn) return;
    e.preventDefault();
    e.stopPropagation();
    dn.invokeMethodAsync('SetWidths', Object.fromEntries(keysOf(g).map(k => [k, 0]))).catch(() => { });
}

// 헤더의 다른 클릭(펼치기·체크박스)으로 번지지 않게 손잡이 클릭은 막는다
function onClick(e) {
    if (e.target instanceof Element && e.target.closest('.mrppv-grip')) { e.preventDefault(); e.stopPropagation(); }
}

export function init(dotnet) {
    dispose();
    dn = dotnet;
    document.addEventListener('pointerdown', onDown, true);
    document.addEventListener('dblclick', onDbl, true);
    document.addEventListener('click', onClick, true);
}

export function dispose() {
    document.removeEventListener('pointerdown', onDown, true);
    document.removeEventListener('dblclick', onDbl, true);
    document.removeEventListener('click', onClick, true);
    dn = null;
}
