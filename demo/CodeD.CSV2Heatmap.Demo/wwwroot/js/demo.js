export function watchDrop(id) {
    const input = document.getElementById(id);
    if (!input || input.dataset.watched === "1") {
        return;
    }

    input.dataset.watched = "1";
    const zone = input.parentElement;
    if (!zone) {
        return;
    }

    const on = () => zone.classList.add("drag");
    const off = () => zone.classList.remove("drag");
    input.addEventListener("dragenter", on);
    input.addEventListener("dragover", (event) => event.preventDefault());
    input.addEventListener("dragleave", off);
    input.addEventListener("drop", off);
}

export function createObjectUrl(bytes) {
    const blob = new Blob([bytes], { type: "image/png" });
    return URL.createObjectURL(blob);
}

export function revokeObjectUrl(url) {
    if (url) {
        URL.revokeObjectURL(url);
    }
}

export function downloadPng(name, bytes) {
    const blob = new Blob([bytes], { type: "image/png" });
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement("a");
    anchor.href = url;
    anchor.download = name || "heatmap.png";
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    URL.revokeObjectURL(url);
}
