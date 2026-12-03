// AMES 테마 토글 — data-theme("light"|없음=dark)를 <html>에 적용.
// 영속: localStorage(무플래시용) + 쿠키(서버가 매 응답에 data-theme 렌더 → 향상된 네비게이션에도 유지).
(function () {
    const KEY = 'ames.theme';
    const root = document.documentElement;
    // 테마가 바뀌면 알릴 .NET 구성 요소(상단바 버튼·개인 설정 화면) — 어느 쪽에서 바꿔도 서로 어긋나지 않게
    const watchers = new Map();
    let watchSeq = 0;
    function readCookie() {
        const m = document.cookie.match(/(?:^|;\s*)ames\.theme=(light|dark)/);
        return m ? m[1] : null;
    }
    function writeCookie(t) {
        document.cookie = 'ames.theme=' + t + ';path=/;max-age=31536000;samesite=lax';
    }
    function apply(t) {
        if (t === 'light') root.setAttribute('data-theme', 'light');
        else root.removeAttribute('data-theme');
        // Radzen 테마 CSS(App.razor 의 두 link) 중 현재 테마 쪽만 켠다
        const dark = document.getElementById('ames-rz-dark'), light = document.getElementById('ames-rz-light');
        if (dark) dark.media = t === 'light' ? 'not all' : 'all';
        if (light) light.media = t === 'light' ? 'all' : 'not all';
    }
    window.amesTheme = {
        get() { try { return localStorage.getItem(KEY) || readCookie() || 'dark'; } catch (e) { return readCookie() || 'dark'; } },
        set(t) {
            t = t === 'light' ? 'light' : 'dark';
            try { localStorage.setItem(KEY, t); } catch (e) { }
            writeCookie(t); apply(t);
            watchers.forEach(ref => { try { ref.invokeMethodAsync('OnAmesThemeChanged', t).catch(() => { }); } catch (e) { } });
            return t;
        },
        toggle() { return this.set(this.get() === 'light' ? 'dark' : 'light'); },
        init() { const t = this.get(); writeCookie(t); apply(t); },   // 쿠키 동기화(서버 렌더용)
        // ref 는 [JSInvokable] OnAmesThemeChanged(string) 를 가진 DotNetObjectReference — 반환한 번호로 unwatch
        watch(ref) { const id = ++watchSeq; watchers.set(id, ref); return id; },
        unwatch(id) { watchers.delete(id); }
    };
    window.amesTheme.init();

    // 홈 화면 스타일(개인 설정) — 값은 「스타일.마감」(예: glass.solid, soft.glass). 테마와 같은 방식으로
    // localStorage + 쿠키 ames.home 에 두고, <html data-home data-home-fin> 으로 적용한다(홈은 CSS 로 고른다).
    // App.razor 가 쿠키를 읽어 서버 렌더에 같은 속성을 심는다 — 값 목록·기본값은 App.razor 와 같게 유지.
    const HOME_KEY = 'ames.home';
    const STYLES = ['diorama', 'type', 'glass', 'studio', 'soft'];
    const FINS = ['solid', 'glass'];
    function parseHome(v) {
        const p = String(v || '').split('.');
        return {
            style: STYLES.indexOf(p[0]) >= 0 ? p[0] : 'glass',
            fin: FINS.indexOf(p[1]) >= 0 ? p[1] : 'solid'
        };
    }
    function readHomeCookie() {
        const m = document.cookie.match(/(?:^|;\s*)ames\.home=([a-z.]+)/);
        return m ? m[1] : null;
    }
    function applyHome(h) {
        root.setAttribute('data-home', h.style);
        root.setAttribute('data-home-fin', h.fin);
    }
    window.amesHome = {
        get() {
            let v = null;
            try { v = localStorage.getItem(HOME_KEY); } catch (e) { }
            const h = parseHome(v || readHomeCookie());
            return h.style + '.' + h.fin;
        },
        set(style, fin) {
            const cur = parseHome(this.get());
            const h = parseHome((style || cur.style) + '.' + (fin || cur.fin));
            const v = h.style + '.' + h.fin;
            try { localStorage.setItem(HOME_KEY, v); } catch (e) { }
            document.cookie = 'ames.home=' + v + ';path=/;max-age=31536000;samesite=lax';
            applyHome(h);
            return v;
        },
        init() { this.set(); }
    };
    window.amesHome.init();
})();
