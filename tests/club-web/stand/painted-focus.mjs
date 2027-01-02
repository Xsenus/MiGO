import assert from "node:assert/strict";

export async function paintedFocus(target) {
  // Capture the viewport in memory. An element screenshot could scroll the message
  // back into view and hide the very regression this check is meant to detect.
  const png = await target.page().screenshot({ scale: "css" });
  assert.equal(await target.evaluate(async (node, image) => {
    const { left, right, top, bottom, width, height } = node.getBoundingClientRect();
    const style = getComputedStyle(node);
    const stroke = parseFloat(style.outlineWidth);
    const ring = stroke + parseFloat(style.outlineOffset);
    if (node !== document.activeElement || stroke <= 0 || ring <= 0 ||
        left < ring || right + ring > document.documentElement.clientWidth ||
        top < ring || bottom + ring > innerHeight || width <= 0 || height <= 0) return false;
    const x = left + width / 2, y = top + height / 2;
    for (const row of [top + 2, y, bottom - 2])
      if (!node.contains(document.elementFromPoint(x, row))) return false;

    // Sample the actual outline on all four sides. A style alone cannot prove
    // the ring was painted outside the box or escaped clipping by an ancestor.
    const bytes = Uint8Array.from(atob(image), ch => ch.charCodeAt(0));
    const bitmap = await createImageBitmap(new Blob([bytes], { type: "image/png" }));
    const canvas = document.createElement("canvas");
    canvas.width = bitmap.width;
    canvas.height = bitmap.height;
    const ctx = canvas.getContext("2d", { willReadFrequently: true });
    const pixel = (u, v) => ctx.getImageData(Math.floor(u), Math.floor(v), 1, 1).data;
    ctx.fillStyle = style.outlineColor;
    ctx.fillRect(0, 0, 1, 1);
    const color = pixel(0, 0);
    ctx.drawImage(bitmap, 0, 0);
    bitmap.close();
    const d = ring - stroke / 2;
    return color[3] > 0 && [[x, top - d], [x, bottom + d], [left - d, y], [right + d, y]]
      .every(([u, v]) => pixel(u, v).every((value, i) => Math.abs(value - color[i]) <= 3));
  }, png.toString("base64")), true, "Expected visible focus and a painted outline on all four sides");
}
