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

export function attach(root, dotnet, showCamera) {
    detach(root);
    const abort = new AbortController();
    const options = { signal: abort.signal };
    const state = { abort, stream: null, url: null, revision: 0 };
    active.set(root, state);
    const file = root.querySelector("[data-photo-file]");
    const camera = root.querySelector("[data-photo-camera]");
    const capture = root.querySelector("[data-photo-capture]");
    const video = root.querySelector("[data-photo-video]");
    const photo = root.querySelector("[data-photo-picture]");
    const img = root.querySelector("[data-photo-image]");
    const blocks = root.querySelector("[data-photo-blocks]");
    const notify = kind => dotnet.invokeMethodAsync("PhotoStatus", kind).catch(() => {});
    const live = revision => !abort.signal.aborted && state.revision === revision;

    function releaseCamera() {
        state.stream?.getTracks().forEach(track => track.stop());
        state.stream = null;
        video.srcObject = null;
        capture.hidden = video.hidden = true;
    }

    async function read(source) {
        const revision = ++state.revision;
        releaseCamera();
        blocks.replaceChildren();
        photo.hidden = true;
        if (state.url) URL.revokeObjectURL(state.url);
        state.url = URL.createObjectURL(source);
        notify("reading");
        file.disabled = camera.disabled = true;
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
            for (const word of result.data.blocks?.flatMap(block => block.paragraphs.flatMap(p => p.lines.flatMap(line => line.words))) ?? []) {
                const label = word.text.trim();
                if (!/[a-z0-9]/i.test(label) || label.length > 100) continue;
                const b = word.bbox;
                const button = document.createElement("button");
                button.type = "button";
                button.textContent = label;
                button.setAttribute("aria-label", label);
                button.title = label;
                Object.assign(button.style, {
                    left: `${b.x0 / canvas.width * 100}%`, top: `${b.y0 / canvas.height * 100}%`,
                    width: `${(b.x1 - b.x0) / canvas.width * 100}%`, height: `${(b.y1 - b.y0) / canvas.height * 100}%`
                });
                button.addEventListener("click", () => dotnet.invokeMethodAsync("SearchText", label).catch(() => {}), options);
                blocks.append(button);
            }
            notify(blocks.childElementCount ? "ready" : "empty");
        } catch {
            if (live(revision)) notify("error");
        } finally {
            if (worker) await worker.terminate().catch(() => {});
            if (live(revision)) file.disabled = camera.disabled = false;
        }
    }

    file.addEventListener("change", () => {
        const source = file.files[0];
        if (source) read(source);
        file.value = "";
    }, options);
    file.disabled = false;
    state.read = read;
    camera.hidden = !showCamera || !navigator.mediaDevices?.getUserMedia;
    camera.addEventListener("click", async () => {
        camera.disabled = true;
        try {
            releaseCamera();
            const stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: { ideal: "environment" } }, audio: false });
            if (abort.signal.aborted) { stream.getTracks().forEach(track => track.stop()); return; }
            state.stream = stream;
            video.srcObject = stream;
            video.hidden = false;
            await video.play();
            capture.hidden = false;
        } catch { releaseCamera(); notify("camera"); }
        finally { camera.disabled = false; }
    }, options);
    capture.addEventListener("click", () => {
        if (!video.videoWidth) return;
        const canvas = document.createElement("canvas");
        canvas.width = video.videoWidth;
        canvas.height = video.videoHeight;
        canvas.getContext("2d").drawImage(video, 0, 0);
        releaseCamera();
        canvas.toBlob(source => { if (source && !abort.signal.aborted) read(source); }, "image/jpeg", .92);
    }, options);
}

export function readBytes(root, bytes) {
    const state = active.get(root);
    if (state) void state.read(new Blob([bytes]));
}

export function detach(root) {
    const state = active.get(root);
    if (!state) return;
    active.delete(root);
    state.abort.abort();
    state.stream?.getTracks().forEach(track => track.stop());
    if (state.url) URL.revokeObjectURL(state.url);
}
