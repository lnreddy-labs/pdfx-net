import { describe, it } from "node:test";
import assert from "node:assert/strict";
import {
  pdfRectToViewportRect,
  viewportRectToPdfBox,
  normalizeRectPoints,
  computeViewportTransform,
  leakRectToPdfBox,
} from "./coord-utils.js";

function assertClose(actual, expected, eps = 1e-9, label = "") {
  assert.ok(
    Math.abs(actual - expected) <= eps,
    `${label ? label + ": " : ""}expected ${expected}, got ${actual} (diff ${Math.abs(actual - expected)})`,
  );
}

/**
 * Construct a PDF.js-compatible PageViewport mock exposing both metadata
 * (`viewBox`, `scale`, `rotation`, `transform`) and PDF.js helper methods
 * (`convertToViewportRectangle`, `convertToPdfPoint`).
 */
function makePdfJsViewport({ viewBox, scale = 1, rotation = 0 }) {
  const m = computeViewportTransform({ viewBox, scale, rotation });
  const [a, b, c, d, e, f] = m;
  const det = a * d - b * c;
  return {
    viewBox,
    scale,
    rotation,
    transform: m,
    convertToViewportRectangle([x1, y1, x2, y2]) {
      const vx1 = a * x1 + c * y1 + e;
      const vy1 = b * x1 + d * y1 + f;
      const vx2 = a * x2 + c * y2 + e;
      const vy2 = b * x2 + d * y2 + f;
      return [vx1, vy1, vx2, vy2];
    },
    convertToPdfPoint(vx, vy) {
      const dx = vx - e;
      const dy = vy - f;
      return [
        (d * dx - c * dy) / det,
        (-b * dx + a * dy) / det,
      ];
    },
  };
}

describe("normalizeRectPoints", () => {
  it("handles forward, reversed, and zero-area points", () => {
    assert.deepEqual(normalizeRectPoints(10, 20, 110, 70), {
      left: 10,
      top: 20,
      width: 100,
      height: 50,
    });
    assert.deepEqual(normalizeRectPoints(110, 70, 10, 20), {
      left: 10,
      top: 20,
      width: 100,
      height: 50,
    });
    assert.deepEqual(normalizeRectPoints(50, 90, 20, 10), {
      left: 20,
      top: 10,
      width: 30,
      height: 80,
    });
    assert.deepEqual(normalizeRectPoints(5, 5, 5, 5), {
      left: 5,
      top: 5,
      width: 0,
      height: 0,
    });
  });
});

describe("pdfRectToViewportRect & viewportRectToPdfBox", () => {
  const LETTER = [0, 0, 612, 792];
  const NONZERO_CROP = [36, 72, 648, 864]; // width=612, height=792, origin=(36,72)
  const NEGATIVE_BOX = [-50, -25, 550, 775]; // width=600, height=800

  it("maps standard 0-degree page coordinates accurately for both array and object inputs", () => {
    const vp = { viewBox: LETTER, scale: 1.5, rotation: 0 };
    // PDF box at bottom-left x=72, y=680, w=200, h=20 -> top edge at y=700 (92pt from top of 792)
    const fromArray = pdfRectToViewportRect([72, 680, 272, 700], vp);
    const fromObj = pdfRectToViewportRect({ x: 72, y: 680, width: 200, height: 20 }, vp);

    assert.deepEqual(fromArray, fromObj);
    assertClose(fromArray.left, 72 * 1.5);
    assertClose(fromArray.top, (792 - 700) * 1.5);
    assertClose(fromArray.width, 200 * 1.5);
    assertClose(fromArray.height, 20 * 1.5);
  });

  it("maps 90-degree clockwise rotation accurately", () => {
    const vp = { viewBox: [0, 0, 600, 800], scale: 2, rotation: 90 };
    // Bottom-left of PDF page (0..100, 0..50) rotates to top-left of viewport:
    // vx = y * scale => [0, 100], vy = x * scale => [0, 200]
    const rect = pdfRectToViewportRect({ x: 0, y: 0, width: 100, height: 50 }, vp);
    assertClose(rect.left, 0);
    assertClose(rect.top, 0);
    assertClose(rect.width, 100); // 50 * 2
    assertClose(rect.height, 200); // 100 * 2
  });

  it("maps 180-degree rotation accurately", () => {
    const vp = { viewBox: [0, 0, 600, 800], scale: 1, rotation: 180 };
    // Bottom-right corner of PDF page (x=500..600, y=0..40) becomes top-left of viewport:
    // vx = 600 - x => [0, 100], vy = y => [0, 40]
    const rect = pdfRectToViewportRect([500, 0, 600, 40], vp);
    assertClose(rect.left, 0);
    assertClose(rect.top, 0);
    assertClose(rect.width, 100);
    assertClose(rect.height, 40);
  });

  it("maps 270-degree rotation accurately", () => {
    const vp = { viewBox: [0, 0, 600, 800], scale: 1, rotation: 270 };
    // Top-right corner of PDF page (x=500..600, y=750..800) becomes top-left of viewport:
    // vx = 800 - y => [0, 50], vy = 600 - x => [0, 100]
    const rect = pdfRectToViewportRect({ x: 500, y: 750, width: 100, height: 50 }, vp);
    assertClose(rect.left, 0);
    assertClose(rect.top, 0);
    assertClose(rect.width, 50);
    assertClose(rect.height, 100);
  });

  it("handles non-zero MediaBox/CropBox origins across 0/90/180/270 rotations", () => {
    for (const rotation of [0, 90, 180, 270]) {
      for (const scale of [0.5, 1, 1.75, 2.5]) {
        for (const viewBox of [LETTER, NONZERO_CROP, NEGATIVE_BOX]) {
          const vp = { viewBox, scale, rotation };
          const [minX, minY, maxX, maxY] = viewBox;

          // Interior PDF box well inside the viewBox
          const pdfBox = {
            x: minX + 48.25,
            y: minY + 115.5,
            width: 184.75,
            height: 36.25,
          };

          const vpRect = pdfRectToViewportRect(pdfBox, vp);
          assert.ok(vpRect.width > 0, `width > 0 (rot=${rotation})`);
          assert.ok(vpRect.height > 0, `height > 0 (rot=${rotation})`);

          const roundTripped = viewportRectToPdfBox(vpRect, vp);
          assertClose(roundTripped.x, pdfBox.x, 1e-9, `x (rot=${rotation}, scale=${scale})`);
          assertClose(roundTripped.y, pdfBox.y, 1e-9, `y (rot=${rotation}, scale=${scale})`);
          assertClose(roundTripped.width, pdfBox.width, 1e-9, `w (rot=${rotation}, scale=${scale})`);
          assertClose(roundTripped.height, pdfBox.height, 1e-9, `h (rot=${rotation}, scale=${scale})`);

          // Full page viewBox must map to [0, 0, vpW, vpH]
          const fullVp = pdfRectToViewportRect([minX, minY, maxX, maxY], vp);
          const expectedW = (rotation === 90 || rotation === 270 ? maxY - minY : maxX - minX) * scale;
          const expectedH = (rotation === 90 || rotation === 270 ? maxX - minX : maxY - minY) * scale;
          assertClose(fullVp.left, 0, 1e-9, `full left (rot=${rotation})`);
          assertClose(fullVp.top, 0, 1e-9, `full top (rot=${rotation})`);
          assertClose(fullVp.width, expectedW, 1e-9, `full width (rot=${rotation})`);
          assertClose(fullVp.height, expectedH, 1e-9, `full height (rot=${rotation})`);
        }
      }
    }
  });

  it("matches PDF.js viewport method delegation identically to matrix fallback", () => {
    for (const rotation of [0, 90, 180, 270]) {
      const params = { viewBox: NONZERO_CROP, scale: 1.35, rotation };
      const plainVp = { ...params };
      const pdfJsVp = makePdfJsViewport(params);

      const pdfBox = { x: 90, y: 210, width: 240, height: 42 };
      const vpA = pdfRectToViewportRect(pdfBox, plainVp);
      const vpB = pdfRectToViewportRect(pdfBox, pdfJsVp);

      assertClose(vpA.left, vpB.left);
      assertClose(vpA.top, vpB.top);
      assertClose(vpA.width, vpB.width);
      assertClose(vpA.height, vpB.height);

      const backA = viewportRectToPdfBox(vpA, plainVp);
      const backB = viewportRectToPdfBox(vpB, pdfJsVp);

      assertClose(backA.x, backB.x);
      assertClose(backA.y, backB.y);
      assertClose(backA.width, backB.width);
      assertClose(backA.height, backB.height);
    }
  });

  it("clamps out-of-bounds viewport drags to the page viewBox", () => {
    const vp = { viewBox: NONZERO_CROP, scale: 1, rotation: 0 };
    // Drag starting outside top-left (-50, -50) and extending past bottom-right (900, 1000)
    const clamped = viewportRectToPdfBox({ left: -50, top: -50, width: 950, height: 1050 }, vp);
    assertClose(clamped.x, 36);
    assertClose(clamped.y, 72);
    assertClose(clamped.width, 612);
    assertClose(clamped.height, 792);

    // Drag partially outside left edge
    const partial = viewportRectToPdfBox({ left: -20, top: 100, width: 60, height: 40 }, vp);
    assertClose(partial.x, 36);
    assertClose(partial.width, 40);
    assertClose(partial.y, 864 - 140);
    assertClose(partial.height, 40);
  });

  it("handles negative or >360 rotation inputs consistently", () => {
    const box = { x: 100, y: 200, width: 150, height: 30 };
    const rNeg90 = pdfRectToViewportRect(box, { viewBox: LETTER, scale: 1, rotation: -90 });
    const r270 = pdfRectToViewportRect(box, { viewBox: LETTER, scale: 1, rotation: 270 });
    assert.deepEqual(rNeg90, r270);

    const r450 = pdfRectToViewportRect(box, { viewBox: LETTER, scale: 1, rotation: 450 });
    const r90 = pdfRectToViewportRect(box, { viewBox: LETTER, scale: 1, rotation: 90 });
    assert.deepEqual(r450, r90);
  });
});

describe("leakRectToPdfBox", () => {
  it("converts [x, y, width, height] arrays and box objects, rejecting empty/invalid rects", () => {
    assert.deepEqual(leakRectToPdfBox([46, 682, 185, 16]), {
      x: 46,
      y: 682,
      width: 185,
      height: 16,
    });
    assert.deepEqual(leakRectToPdfBox({ x: 10, y: 20, width: 30, height: 40 }), {
      x: 10,
      y: 20,
      width: 30,
      height: 40,
    });
    assert.equal(leakRectToPdfBox([0, 0, 0, 0]), null);
    assert.equal(leakRectToPdfBox(null), null);
  });
});
