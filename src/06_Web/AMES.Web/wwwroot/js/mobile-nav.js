// 휴대폰 상단바 — 왼쪽 메뉴 서랍([data-nav-toggle])과 「내 정보」 상자([data-tools-toggle])를 열고 닫는다. 모양은 mobile.css.
// 내부·외부 포탈 셸이 같이 쓰고, 서버 왕복 없이 바로 움직이도록 body 클래스만 바꾼다(Blazor 가 다시 그려도 유지).
(() => {
    const PHONE = '(max-width: 767.98px), (max-width: 1023.98px) and (max-height: 500px)';
    const NAV = 'ames-nav-open', TOOLS = 'ames-tools-open';

    function set(cls, on) {
        document.body.classList.toggle(cls, on);
        const attr = cls === NAV ? 'data-nav-toggle' : 'data-tools-toggle';
        document.querySelectorAll('[' + attr + ']').forEach(b => b.setAttribute('aria-expanded', on ? 'true' : 'false'));
    }
    const isOpen = cls => document.body.classList.contains(cls);
    const closeAll = () => { set(NAV, false); set(TOOLS, false); };

    window.addEventListener('click', e => {
        const t = e.target;
        if (!t || !t.closest) return;
        if (t.closest('[data-nav-toggle]')) { set(TOOLS, false); set(NAV, !isOpen(NAV)); return; }
        if (t.closest('[data-tools-toggle]')) { set(NAV, false); set(TOOLS, !isOpen(TOOLS)); return; }

        if (isOpen(NAV)) {
            // 메뉴에서 화면을 고르면 닫는다. 섹션 펼치기·검색·즐겨찾기는 그대로 둔다
            if (t.closest('.ames-side')) { if (t.closest('a[href]')) set(NAV, false); return; }
        } else if (isOpen(TOOLS)) {
            // 비밀번호 변경·개인 설정은 열린 화면을 가리지 않게 상자를 닫는다
            if (t.closest('.ames-top-tools')) { if (t.closest('.ames-user-cred')) setTimeout(() => set(TOOLS, false), 0); return; }
        } else return;

        // 바깥(어두운 배경)을 누르면 닫기만 하고, 그 아래 화면은 눌리지 않게 한다
        closeAll();
        e.preventDefault();
        e.stopPropagation();
    }, true);

    window.addEventListener('keydown', e => { if (e.key === 'Escape') closeAll(); });
    window.addEventListener('popstate', closeAll);
    window.matchMedia(PHONE).addEventListener('change', closeAll);
})();
