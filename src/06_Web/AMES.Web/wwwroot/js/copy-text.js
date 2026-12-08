// 품번·제품명·업체명 클릭 복사 — 화면마다 따로 붙이지 않는다.
//  - 품번: data-item="품번" 이 붙은 글자(일반 클릭=복사, Ctrl+클릭=BOM 미리보기는 item-peek.js).
//  - 번호: data-copy="값"(없으면 글자) 이 붙은 곳 — WO 팝업의 WO·수주 번호.
//  - 품번·제품명·업체명 열: 표 머리 글자(ko/en/es)가 아래 목록과 같으면 그 열의 셀 글자를 복사한다(Radzen 표 포함 모든 table).
//  - 입력칸·버튼·링크·체크박스 안의 클릭, 글자 칸 밖의 빈 자리 클릭, 글자 드래그 선택 중에는 복사하지 않는다.
// window 캡처 단계에서 click 만 본다. 더블클릭(행 상세 팝업)은 별개 이벤트라 영향이 없고, 열 판별로 잡은 셀은 click 을 막지도 않는다.
// 안내 문구는 <body data-copy-done data-copy-hint> 로 App.razor 가 현재 언어로 넣는다.
(() => {
    const strip = s => (s || '').toLowerCase().replace(/[^\p{L}\p{N}#]/gu, '');
    const KINDS = [
        // 품번
        [/^(품번|품목번호|부품번호|제품번호|partno|partnumber|part#|itemno|itemnumber|item#|nºpieza|piezaº|pieza#|numerodepieza|품목코드|itemcode|código|codigo)$/, 'item'],
        // 제품명(품명)
        [/^(품명|품목명|제품명|부품명|partname|itemname|productname|nombredepieza|nombredeproducto)$/, 'name'],
        // 업체명
        [/^(업체|업체명|공급업체|공급업체명|협력사|협력사명|협력업체|협력업체명|거래선|거래선명|vendor|vendorname|supplier|suppliername|proveedor|nombredeproveedor)$/, 'vendor']
    ];
    const kindOf = th => {
        const t = strip(th.textContent);
        for (const [re, k] of KINDS) if (re.test(t)) return k;
        return null;
    };
    const SKIP = 'input, textarea, select, button, a, label, [contenteditable="true"], .rz-chkbox, .rz-dropdown, .rz-numeric, [role="button"], [role="checkbox"]';

    let tip = null, timer = 0;
    function showTip(x, y, text, hint) {
        if (!tip) {
            tip = document.createElement('div');
            tip.setAttribute('aria-hidden', 'true');
            tip.className = 'ames-copy-tip';   // 모양은 app.css 「툴팁 공용 글라스 스타일」
            document.body.appendChild(tip);
        }
        tip.textContent = '';
        const a = document.createElement('div');
        a.textContent = text;
        tip.appendChild(a);
        if (hint) {
            const b = document.createElement('div');
            b.textContent = hint;
            b.className = 'ames-copy-tip-hint';
            tip.appendChild(b);
        }
        tip.style.display = 'block';
        const w = tip.offsetWidth, h = tip.offsetHeight;
        tip.style.left = Math.max(4, Math.min(x + 12, window.innerWidth - w - 4)) + 'px';
        tip.style.top = Math.max(4, Math.min(y + 16, window.innerHeight - h - 4)) + 'px';
        clearTimeout(timer);
        timer = setTimeout(() => { if (tip) tip.style.display = 'none'; }, 1800);
    }

    function legacyCopy(text) {
        const ta = document.createElement('textarea');
        ta.value = text;
        ta.setAttribute('readonly', '');
        ta.style.cssText = 'position:fixed;left:-9999px;top:0;opacity:0;';
        const prev = document.activeElement;
        document.body.appendChild(ta);
        ta.select();
        try { document.execCommand('copy'); } catch { }
        document.body.removeChild(ta);
        if (prev && prev.focus) { try { prev.focus({ preventScroll: true }); } catch { } }
    }
    function copy(text) {
        if (navigator.clipboard && window.isSecureContext) {
            navigator.clipboard.writeText(text).catch(() => legacyCopy(text));
        } else {
            legacyCopy(text);
        }
    }

    function done(e, value, hint) {
        copy(value);
        const d = document.body.dataset;
        const shown = value.length > 60 ? value.slice(0, 57) + '...' : value;
        showTip(e.clientX, e.clientY, (d.copyDone || 'Copied') + ': ' + shown, hint ? d.copyHint : '');
    }

    window.addEventListener('click', e => {
        if (e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
        const t = e.target;
        if (!t || !t.closest) return;
        const sel = window.getSelection && window.getSelection();
        if (sel && !sel.isCollapsed && sel.toString().trim()) return;   // 글자 드래그 선택 중
        if (t.closest('input, textarea, select')) return;

        // 1) data-item — 품번 글자(복사하고 행 클릭 등으로 넘기지 않는다)
        const it = t.closest('[data-item]');
        if (it) {
            const v = (it.getAttribute('data-item') || '').trim();
            if (!v) return;
            if (!it.hasAttribute('data-copy-pass')) { e.preventDefault(); e.stopPropagation(); }   // data-copy-pass: 복사하면서 행 선택 등 원래 클릭도 그대로
            const peek = window.amesItemPeek && window.amesItemPeek.has && window.amesItemPeek.has();
            done(e, v, peek);
            return;
        }

        // 1-2) data-copy — 번호처럼 글자 그대로 복사할 곳(WO·수주 번호). 값이 비면 글자를 복사한다.
        const cp = t.closest('[data-copy]');
        if (cp) {
            const v = ((cp.getAttribute('data-copy') || cp.textContent) || '').replace(/\s+/g, ' ').trim();
            if (!v) return;
            if (!cp.hasAttribute('data-copy-pass')) { e.preventDefault(); e.stopPropagation(); }
            done(e, v, false);
            return;
        }

        // 2) 표 머리 글자로 알아낸 품번·제품명·업체명 열의 셀
        const td = t.closest('td');
        if (!td || t.closest(SKIP) || td.colSpan > 1) return;
        const tr = td.parentElement, table = td.closest('table');
        if (!tr || !table) return;
        const head = table.tHead && table.tHead.rows.length ? table.tHead.rows[table.tHead.rows.length - 1] : null;
        if (!head || head.cells.length !== tr.cells.length) return;
        const th = head.cells[td.cellIndex];
        if (!th || !kindOf(th)) return;
        const v = (td.textContent || '').replace(/\s+/g, ' ').trim();
        if (!v || v.length > 200) return;
        if (window.amesOverText && !window.amesOverText(td, e.clientX, e.clientY)) return;   // 글자 칸 밖의 빈 자리
        done(e, v, false);
    }, true);
})();
