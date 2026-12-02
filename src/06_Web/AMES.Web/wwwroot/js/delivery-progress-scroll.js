const states = new WeakMap();

export function attach(root, dotnet, revision, hasMore) {
    const viewport = root?.querySelector('.delivery-summary-grid .rz-data-grid-data');
    if (!viewport) return;
    let state = states.get(root);
    if (state?.viewport !== viewport) {
        detach(root);
        state = { viewport, revision, hasMore, pending: false, disposed: false };
        state.load = async () => {
            if (state.disposed || state.pending || !state.hasMore ||
                viewport.scrollTop + viewport.clientHeight < viewport.scrollHeight - 40) return;
            state.pending = true;
            const requestedRevision = state.revision;
            try {
                const more = await dotnet.invokeMethodAsync('LoadNextRows', requestedRevision);
                if (state.revision === requestedRevision) state.hasMore = more;
            } catch {
                // A disconnected circuit resumes through the page's existing reconnect/refresh flow.
                state.hasMore = false;
            } finally { state.pending = false; }
        };
        state.onScroll = () => {
            if (viewport.scrollTop === state.top) return;
            state.top = viewport.scrollTop;
            void state.load();
        };
        state.resize = new ResizeObserver(() => void state.load());
        state.resize.observe(viewport);
        viewport.addEventListener('scroll', state.onScroll, { passive: true });
        states.set(root, state);
    }
    if (state.revision !== revision) viewport.scrollTop = 0;
    state.revision = revision;
    state.hasMore = hasMore;
    state.top = viewport.scrollTop;
}

export function detach(root) {
    const state = states.get(root);
    if (!state) return;
    state.disposed = true;
    state.resize.disconnect();
    state.viewport.removeEventListener('scroll', state.onScroll);
    states.delete(root);
}
