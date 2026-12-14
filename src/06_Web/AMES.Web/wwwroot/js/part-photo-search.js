const active = new WeakMap();
const assets = new URL("../vendor/label-ocr/", import.meta.url);
let enginePromise;

function loadEngine() {
    if (window.Tesseract) return Promise.resolve(window.Tesseract);
    enginePromise ??= new Promise((resolve, reject) => {
        const script = document.createElement("script");
        script.src = new URL("tesseract.min.js", assets).href;
        script.onload = () => resolve(window.Tesseract);
        script.onerror = reject;
        document.head.append(script);
    }).catch(error => { enginePromise = null; throw error; });
    return enginePromise;
}

function textBlocks(ocrBlocks) {
    const words = (ocrBlocks ?? []).flatMap(block => block.paragraphs.flatMap(p =>
        p.lines.flatMap(line => line.words)))
        .map(word => ({ text: word.text.trim(), ...word.bbox }))
        .filter(word => /[a-z0-9]|^[.\/_-]+$/i.test(word.text) && word.x1 > word.x0 && word.y1 > word.y0)
        .sort((a, b) => a.y0 - b.y0 || a.x0 - b.x0);
    const rows = [];
    for (const word of words) {
        const height = word.y1 - word.y0;
        // OCR can assign fragments of the same printed line to separate blocks.
        const row = rows.find(candidate => {
            const overlap = Math.min(candidate.y1, word.y1) - Math.max(candidate.y0, word.y0);
            return overlap >= Math.min(candidate.y1 - candidate.y0, height) * .55
                && Math.abs(candidate.y0 + candidate.y1 - word.y0 - word.y1) <= Math.max(candidate.y1 - candidate.y0, height);
        });
        if (row) row.words.push(word);
        else rows.push({ y0: word.y0, y1: word.y1, words: [word] });
    }

    const grouped = [];
    for (const row of rows) {
        row.words.sort((a, b) => a.x0 - b.x0);
        let block;
        let previous;
        for (const word of row.words) {
            const separator = /^[.\/_-]/.test(word.text) || /[.\/_-]$/.test(previous?.text ?? "");
            const label = separator ? word.text : " " + word.text;
            const gap = previous ? word.x0 - previous.x1 : Infinity;
            const height = previous ? Math.max(previous.y1 - previous.y0, word.y1 - word.y0) : 0;
            const allowedGap = height * (separator ? .95 : .65);
            if (block && gap <= allowedGap && block.text.length + label.length <= 100) {
                block.text += label;
                block.x1 = Math.max(block.x1, word.x1);
                block.y0 = Math.min(block.y0, word.y0);
                block.y1 = Math.max(block.y1, word.y1);
            } else {
                block = { ...word };
                grouped.push(block);
            }
            previous = word;
        }
    }
    return grouped.filter(block => /[a-z0-9]/i.test(block.text) && block.text.length <= 100);
}

export function attach(root, dotnet) {
    detach(root);
    const abort = new AbortController();
    const options = { signal: abort.signal };
    const state = { abort, url: null, revision: 0 };
    active.set(root, state);
    const file = root.querySelector("[data-photo-file]");
    const photo = root.querySelector("[data-photo-picture]");
    const img = root.querySelector("[data-photo-image]");
    const blocks = root.querySelector("[data-photo-blocks]");
    const notify = kind => dotnet.invokeMethodAsync("PhotoStatus", kind).catch(() => {});
    const live = revision => !abort.signal.aborted && state.revision === revision;

    async function read(source) {
        const revision = ++state.revision;
        blocks.replaceChildren();
        photo.hidden = true;
        if (state.url) URL.revokeObjectURL(state.url);
        state.url = URL.createObjectURL(source);
        notify("reading");
        file.disabled = true;
        let worker;
        try {
            img.src = state.url;
            await img.decode();
            if (!live(revision)) return;
            const scale = Math.min(1, 2200 / Math.max(img.naturalWidth, img.naturalHeight));
            const canvas = document.createElement("canvas");
            canvas.width = Math.max(1, Math.round(img.naturalWidth * scale));
            canvas.height = Math.max(1, Math.round(img.naturalHeight * scale));
            canvas.getContext("2d").drawImage(img, 0, 0, canvas.width, canvas.height);
            photo.hidden = false;
            const engine = await loadEngine();
            if (!live(revision)) return;
            worker = await engine.createWorker("eng", 1, {
                workerPath: new URL("worker.min.js", assets).href,
                corePath: new URL("tesseract-core-lstm.wasm.js", assets).href,
                langPath: assets.href.replace(/\/$/, ""),
                workerBlobURL: false
            });
            if (!live(revision)) return;
            await worker.setParameters({ tessedit_pageseg_mode: engine.PSM.SPARSE_TEXT });
            const result = await worker.recognize(canvas, {}, { blocks: true });
            if (!live(revision)) return;
            for (const { text: label, ...b } of textBlocks(result.data.blocks)) {
                const button = document.createElement("button");
                button.type = "button";
                button.textContent = label;
                button.setAttribute("aria-label", label);
                button.setAttribute("aria-pressed", "false");
                button.title = label;
                Object.assign(button.style, {
                    left: `${b.x0 / canvas.width * 100}%`, top: `${b.y0 / canvas.height * 100}%`,
                    width: `${(b.x1 - b.x0) / canvas.width * 100}%`, height: `${(b.y1 - b.y0) / canvas.height * 100}%`
                });
                button.addEventListener("click", () => {
                    blocks.querySelector('[aria-pressed="true"]')?.setAttribute("aria-pressed", "false");
                    button.setAttribute("aria-pressed", "true");
                    dotnet.invokeMethodAsync("SearchText", label).catch(() => {});
                }, options);
                blocks.append(button);
            }
            notify(blocks.childElementCount ? "ready" : "empty");
        } catch {
            if (live(revision)) notify("error");
        } finally {
            if (worker) await worker.terminate().catch(() => {});
            if (live(revision)) file.disabled = false;
        }
    }

    file.addEventListener("change", () => {
        const source = file.files[0];
        if (source) read(source);
        file.value = "";
    }, options);
    file.disabled = false;
}

export function detach(root) {
    const state = active.get(root);
    if (!state) return;
    active.delete(root);
    state.abort.abort();
    if (state.url) URL.revokeObjectURL(state.url);
}
