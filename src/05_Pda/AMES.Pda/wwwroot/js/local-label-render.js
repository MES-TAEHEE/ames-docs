export async function render(element, width, height, index = 0) {
    const label = element.querySelectorAll(":scope > .pda-local-label-preview > svg")[index];
    if (!label) throw new Error("The label preview is unavailable.");
    const svg = label.cloneNode(true);
    svg.setAttribute("width", String(height));
    svg.setAttribute("height", String(width));
    const content = new XMLSerializer().serializeToString(svg);
    const url = URL.createObjectURL(new Blob([content], { type: "image/svg+xml" }));
    try {
        const image = new Image();
        image.src = url;
        await image.decode();
        const canvas = document.createElement("canvas");
        canvas.width = width;
        canvas.height = height;
        const context = canvas.getContext("2d");
        context.fillStyle = "#fff";
        context.fillRect(0, 0, width, height);
        context.translate(width, 0);
        context.rotate(Math.PI / 2);
        context.drawImage(image, 0, 0, height, width);
        return canvas.toDataURL("image/png").split(",")[1];
    } finally {
        URL.revokeObjectURL(url);
    }
}
