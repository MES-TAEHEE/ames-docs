// PP-005 기간별 현황(열)·기간별 발주 — 머리글 경계(.mrppv-grip)를 끌어 열 너비 조정(11-30).
// 끄는 동안은 표의 CSS 변수(--pv-item·--pv-car·--pv-num)만 바꿔 고정 열이 같이 움직이고,
// 놓으면 .NET(SetWidth)에 알려 저장한다. 손잡이 더블클릭 = 그 너비를 기본값으로.
// 합계·월·주·일 머리글(data-span = 그 아래 숫자 칸 수)을 끌면 움직인 거리를 칸 수로 나눠 숫자 열 너비를 바꾼다.
const LIMIT = { item: [120, 520], car: [50, 240], num: [52, 200], oq: [70, 240], op: [60, 200], ov: [110, 360] };
let dn = null;

function onDown(e) {
    const g = e.target instanceof Element ? e.target.closest('.mrppv-grip') : null;
    if (!g || !dn || e.button !== 0) return;
    const table = g.closest('table.mrppv');
    const k = g.dataset.k;
    if (!table || !LIMIT[k]) return;
    e.preventDefault();
    e.stopPropagation();
    const v = '--pv-' + k;
    const [min, max] = LIMIT[k];
    const startX = e.clientX;
    const span = Math.max(1, parseInt(g.dataset.span || '1', 10) || 1);
    const startW = parseFloat(getComputedStyle(table).getPropertyValue(v)) || g.parentElement.getBoundingClientRect().width;
    let w = startW;
    g.classList.add('active');
    table.classList.add('resizing');
    document.body.style.cursor = 'col-resize';
    const move = ev => {
        w = Math.round(Math.min(max, Math.max(min, startW + (ev.clientX - startX) / span)));
        table.style.setProperty(v, w + 'px');
    };
    const up = () => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        document.body.style.cursor = '';
        g.classList.remove('active');
        table.classList.remove('resizing');
        if (w !== startW && dn) dn.invokeMethodAsync('SetWidth', k, w).catch(() => { });
    };
    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
}

function onDbl(e) {
    const g = e.target instanceof Element ? e.target.closest('.mrppv-grip') : null;
    if (!g || !dn) return;
    e.preventDefault();
    e.stopPropagation();
    dn.invokeMethodAsync('SetWidth', g.dataset.k, 0).catch(() => { });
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
