(() => {
    let downloading = false;
    const apkType = "application/vnd.android.package-archive";

    document.addEventListener("click", async event => {
        const button = event.target.closest?.("button[data-pda-download]");
        const panel = button?.closest("[data-pda-downloads]");
        if (!panel || downloading) return;

        const code = button.dataset.pdaDownload;
        const pending = panel.querySelector("[data-pda-download-pending]");
        const preparing = pending.querySelector("[data-pda-download-preparing]");
        const transferring = pending.querySelector("[data-pda-download-transferring]");
        const bar = pending.querySelector("[data-pda-download-bar]");
        const bytesLabel = pending.querySelector("[data-pda-download-bytes]");
        const percentLabel = pending.querySelector("[data-pda-download-percent]");
        const saved = panel.querySelector("[data-pda-download-saved]");
        const error = panel.querySelector("[data-pda-download-error]");
        const buttons = panel.querySelectorAll("button[data-pda-download]:enabled");
        const megabytes = new Intl.NumberFormat(document.documentElement.lang || undefined, {
            minimumFractionDigits: 1, maximumFractionDigits: 1
        });
        let total = Number(button.dataset.pdaDownloadSize) || 0;
        let received = 0;
        let lastUpdate = -Infinity;

        function renderProgress(complete = false) {
            preparing.hidden = received > 0;
            transferring.hidden = !preparing.hidden;
            if (!received) {
                bar.removeAttribute("value");
                bytesLabel.textContent = "";
                percentLabel.textContent = "";
                return;
            }

            const receivedText = megabytes.format(received / 1_000_000);
            if (total > 0) {
                const percent = complete ? 100 : Math.min(99, Math.floor(received * 100 / total));
                bar.value = percent;
                percentLabel.textContent = percent ? `${percent}%` : "<1%";
                bytesLabel.textContent = `${receivedText} / ${megabytes.format(total / 1_000_000)} MB`;
            } else {
                bar.removeAttribute("value");
                percentLabel.textContent = "";
                bytesLabel.textContent = `${receivedText} MB`;
            }
        }

        downloading = true;
        buttons.forEach(item => item.disabled = true);
        button.setAttribute("aria-busy", "true");
        saved.hidden = error.hidden = true;
        renderProgress();
        pending.hidden = false;

        try {
            const response = await fetch(`/sys/pda-management/apk/${encodeURIComponent(code)}`);
            if (!response.ok || response.headers.get("content-type") !== apkType) {
                throw new Error("APK download failed.");
            }

            total = Number(response.headers.get("content-length")) || total;
            const stream = response.body.pipeThrough(new TransformStream({
                transform(chunk, controller) {
                    received += chunk.byteLength;
                    const now = performance.now();
                    if (now - lastUpdate >= 100) {
                        renderProgress();
                        lastUpdate = now;
                    }
                    controller.enqueue(chunk);
                }
            }));
            const file = await new Response(stream, { headers: { "content-type": apkType } }).blob();
            if (!file.size) throw new Error("APK is empty.");
            total = received = file.size;
            renderProgress(true);
            const url = URL.createObjectURL(file);
            const link = document.createElement("a");
            link.href = url;
            link.download = `EOS-PDA-${code}.apk`;
            document.body.appendChild(link);
            link.click();
            link.remove();
            setTimeout(() => URL.revokeObjectURL(url), 60_000);
            saved.hidden = false;
            pending.hidden = true;
            await new Promise(resolve => setTimeout(resolve, 750));
        } catch {
            error.hidden = false;
        } finally {
            pending.hidden = true;
            buttons.forEach(item => item.disabled = false);
            button.removeAttribute("aria-busy");
            downloading = false;
        }
    });
})();
