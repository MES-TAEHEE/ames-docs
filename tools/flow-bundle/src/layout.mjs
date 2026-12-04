// 흐름 보기의 자리 계산(순수 함수 — node 로 바로 검증할 수 있게 wo-flow.jsx 에서 분리).
//  · 진행 중('cur') 노드는 CSS transform: scale 로 크게 그린다. transform 은 React Flow 가 재는 크기(measured)에 안 들어가므로
//    묶음 상자·노드 간격은 여기의 slotRect(보이는 크기)로 계산한다.
//  · 노드마다 자동 자리(data.lx·ly)가 있고, 사용자가 끌지 않은 노드는 그 자리를 따라간다. 끌어 옮긴 노드(position ≠ lx·ly)는 건드리지 않는다.
//  · data: sx·cy = 서버가 준 x·가운데 y, by = 처음 크기로 정한 위쪽 y, gdx·gdy = 묶음을 끌어 옮긴 거리.

/** 자동 자리에 놓았을 때 화면에 보이는 사각형(진행 중 확대 포함) */
export function slotRect(n, curScale, lx = n.data.lx, ly = n.data.ly) {
  const w = n.measured.width, h = n.measured.height;
  const k = n.data.status === 'cur' ? (curScale - 1) / 2 : 0;
  return { x0: lx - w * k, y0: ly - h * k, x1: lx + w * (1 + k), y1: ly + h * (1 + k) };
}

/**
 * 자동 자리를 다시 계산한다. 바뀐 것이 없거나 아직 크기를 못 잰 노드가 있으면 받은 배열을 그대로 돌려준다.
 * 같은 묶음·같은 열(sx)에 쌓인 노드는 보이는 사각형끼리 gap 이상 띄운다 — 가운데 줄(cy 0)에 가장 가까운 노드는 두고 위는 위로, 아래는 아래로 민다.
 * 몇 번을 불러도 같은 결과(by 에서 매번 새로 계산하므로 갱신이 거듭돼도 밀려나지 않는다).
 */
export function applyLayout(nodes, { curScale, gap }) {
  if (!nodes.length || nodes.some(n => !n.measured?.width || !n.measured?.height)) return nodes;

  // 묶음을 끌어 옮긴 거리 — 나중에 생긴 노드(실시간 갱신)도 같은 묶음의 거리를 따른다
  const offsets = new Map();
  for (const n of nodes) if (n.data.gdx !== undefined && !offsets.has(n.data.group)) offsets.set(n.data.group, { x: n.data.gdx, y: n.data.gdy });

  const slots = new Map();
  const columns = new Map();
  for (const n of nodes) {
    const off = n.data.gdx !== undefined ? { x: n.data.gdx, y: n.data.gdy } : (offsets.get(n.data.group) ?? { x: 0, y: 0 });
    const by = n.data.by ?? n.data.cy - n.measured.height / 2;
    const slot = { n, lx: n.data.sx + off.x, ly: by + off.y, by, gdx: off.x, gdy: off.y };
    slots.set(n.id, slot);
    const key = n.data.group + '|' + n.data.sx;
    if (!columns.has(key)) columns.set(key, []);
    columns.get(key).push(slot);
  }

  const rect = s => slotRect(s.n, curScale, s.lx, s.ly);
  for (const col of columns.values()) {
    col.sort((a, b) => a.n.data.cy - b.n.data.cy);
    let anchor = 0;
    col.forEach((s, i) => { if (Math.abs(s.n.data.cy) < Math.abs(col[anchor].n.data.cy)) anchor = i; });
    for (let i = anchor + 1; i < col.length; i++) {
      const push = rect(col[i - 1]).y1 + gap - rect(col[i]).y0;
      if (push > 0) col[i].ly += push;
    }
    for (let i = anchor - 1; i >= 0; i--) {
      const push = rect(col[i]).y1 + gap - rect(col[i + 1]).y0;
      if (push > 0) col[i].ly -= push;
    }
  }

  const near = (a, b) => a !== undefined && Math.abs(a - b) <= 0.5;
  let changed = false;
  const next = nodes.map(n => {
    const s = slots.get(n.id);
    if (near(n.data.lx, s.lx) && near(n.data.ly, s.ly) && n.data.gdx !== undefined) return n;
    const moved = n.data.ly !== undefined && !(near(n.position.x, n.data.lx) && near(n.position.y, n.data.ly));
    changed = true;
    return {
      ...n,
      position: moved ? n.position : { x: s.lx, y: s.ly },
      data: { ...n.data, lx: s.lx, ly: s.ly, by: s.by, gdx: s.gdx, gdy: s.gdy },
    };
  });
  return changed ? next : nodes;
}
