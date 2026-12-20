/**
 * Pure ES module for mapping rectangles between PDF user space (bottom-left origin,
 * points, arbitrary MediaBox/CropBox origin and /Rotate) and PDF.js CSS viewport space
 * (top-left origin, CSS pixels).
 *
 * Zero DOM dependencies — works identically in browsers and Node.js.
 */

const EPSILON = 1e-12;

function clamp(val, min, max) {
  return Math.min(Math.max(val, min), max);
}

/**
 * Normalize any two corner coordinates into a non-negative `{ left, top, width, height }` rect.
 * @param {number} x1
 * @param {number} y1
 * @param {number} x2
 * @param {number} y2
 * @returns {{ left: number, top: number, width: number, height: number }}
 */
export function normalizeRectPoints(x1, y1, x2, y2) {
  const left = Math.min(x1, x2);
  const top = Math.min(y1, y2);
  const right = Math.max(x1, x2);
  const bottom = Math.max(y1, y2);
  return {
    left,
    top,
    width: right - left,
    height: bottom - top,
  };
}

/**
 * Normalize rotation in degrees to one of 0, 90, 180, 270.
 * @param {number} rotation
 * @returns {0 | 90 | 180 | 270}
 */
export function normalizeRotation(rotation) {
  const mod = (((Number(rotation) || 0) % 360) + 360) % 360;
  if (mod === 90 || mod === 180 || mod === 270) return mod;
  return 0;
}

/**
 * Compute the 6-element 2D affine transform `[a, b, c, d, e, f]` matching PDF.js
 * `PageViewport.transform` mapping PDF user-space `(x, y)` -> viewport CSS `(vx, vy)`:
 *   vx = a * x + c * y + e
 *   vy = b * x + d * y + f
 *
 * @param {object} viewport
 * @returns {[number, number, number, number, number, number]}
 */
export function computeViewportTransform(viewport) {
  if (Array.isArray(viewport?.transform) && viewport.transform.length === 6) {
    return viewport.transform;
  }

  const vb = Array.isArray(viewport?.viewBox) && viewport.viewBox.length === 4
    ? viewport.viewBox
    : [0, 0, viewport?.width ?? 612, viewport?.height ?? 792];

  const minX = Math.min(vb[0], vb[2]);
  const maxX = Math.max(vb[0], vb[2]);
  const minY = Math.min(vb[1], vb[3]);
  const maxY = Math.max(vb[1], vb[3]);
  const scale = Number(viewport?.scale ?? 1);
  const rotation = normalizeRotation(viewport?.rotation ?? 0);
  const offsetX = Number(viewport?.offsetX ?? 0);
  const offsetY = Number(viewport?.offsetY ?? 0);

  switch (rotation) {
    case 90:
      // vx = (y - minY) * scale, vy = (x - minX) * scale
      return [0, scale, scale, 0, -minY * scale + offsetX, -minX * scale + offsetY];
    case 180:
      // vx = (maxX - x) * scale, vy = (y - minY) * scale
      return [-scale, 0, 0, scale, maxX * scale + offsetX, -minY * scale + offsetY];
    case 270:
      // vx = (maxY - y) * scale, vy = (maxX - x) * scale
      return [0, -scale, -scale, 0, maxY * scale + offsetX, maxX * scale + offsetY];
    case 0:
    default:
      // vx = (x - minX) * scale, vy = (maxY - y) * scale
      return [scale, 0, 0, -scale, -minX * scale + offsetX, maxY * scale + offsetY];
  }
}

function applyTransformPoint(m, x, y) {
  return [
    m[0] * x + m[2] * y + m[4],
    m[1] * x + m[3] * y + m[5],
  ];
}

function applyInverseTransformPoint(m, vx, vy) {
  const [a, b, c, d, e, f] = m;
  const det = a * d - b * c;
  if (Math.abs(det) < EPSILON) {
    throw new Error("Viewport transform matrix is singular and cannot be inverted.");
  }
  const dx = vx - e;
  const dy = vy - f;
  return [
    (d * dx - c * dy) / det,
    (-b * dx + a * dy) / det,
  ];
}

/**
 * Convert a `FakeRedactionFinding` rect (`[x, y, width, height]` emitted by
 * `PdfRedactor` / `js-worker`, or `{ x, y, width, height }`) into a PDF box object.
 * Returns `null` if invalid or zero-area.
 *
 * @param {number[] | { x: number, y: number, width: number, height: number } | null | undefined} rect
 * @returns {{ x: number, y: number, width: number, height: number } | null}
 */
export function leakRectToPdfBox(rect) {
  if (!rect) return null;
  if (Array.isArray(rect)) {
    if (rect.length < 4) return null;
    const x = Number(rect[0]);
    const y = Number(rect[1]);
    const width = Number(rect[2]);
    const height = Number(rect[3]);
    if (![x, y, width, height].every(Number.isFinite)) return null;
    if (width <= 0 || height <= 0) return null;
    return { x, y, width, height };
  }
  if (typeof rect === "object") {
    const x = Number(rect.x);
    const y = Number(rect.y);
    const width = Number(rect.width);
    const height = Number(rect.height);
    if (![x, y, width, height].every(Number.isFinite)) return null;
    if (width <= 0 || height <= 0) return null;
    return { x, y, width, height };
  }
  return null;
}

/**
 * Convert a PDF user-space rectangle to a CSS viewport `{ left, top, width, height }`.
 *
 * Accepts either:
 * - Standard PDF `/Rect` array `[x1, y1, x2, y2]`
 * - Box object `{ x, y, width, height }` (bottom-left origin)
 *
 * Uses `viewport.convertToViewportRectangle([x1, y1, x2, y2])` when available,
 * falling back to the exact deterministic affine matrix derived from
 * `{ viewBox, scale, rotation }` (or `viewport.transform`).
 *
 * @param {number[] | { x: number, y: number, width: number, height: number }} pdfRect
 * @param {object} viewport
 * @returns {{ left: number, top: number, width: number, height: number }}
 */
export function pdfRectToViewportRect(pdfRect, viewport) {
  if (!pdfRect || !viewport) {
    throw new TypeError("pdfRectToViewportRect requires both pdfRect and viewport.");
  }

  let x1;
  let y1;
  let x2;
  let y2;

  if (Array.isArray(pdfRect)) {
    if (pdfRect.length < 4) {
      throw new TypeError("pdfRect array must contain [x1, y1, x2, y2].");
    }
    x1 = Number(pdfRect[0]);
    y1 = Number(pdfRect[1]);
    x2 = Number(pdfRect[2]);
    y2 = Number(pdfRect[3]);
  } else {
    x1 = Number(pdfRect.x);
    y1 = Number(pdfRect.y);
    x2 = x1 + Number(pdfRect.width);
    y2 = y1 + Number(pdfRect.height);
  }

  if (typeof viewport.convertToViewportRectangle === "function") {
    const res = viewport.convertToViewportRectangle([x1, y1, x2, y2]);
    return normalizeRectPoints(res[0], res[1], res[2], res[3]);
  }

  const m = computeViewportTransform(viewport);
  const corners = [
    applyTransformPoint(m, x1, y1),
    applyTransformPoint(m, x2, y1),
    applyTransformPoint(m, x1, y2),
    applyTransformPoint(m, x2, y2),
  ];

  let minVx = Infinity;
  let minVy = Infinity;
  let maxVx = -Infinity;
  let maxVy = -Infinity;
  for (const [vx, vy] of corners) {
    if (vx < minVx) minVx = vx;
    if (vy < minVy) minVy = vy;
    if (vx > maxVx) maxVx = vx;
    if (vy > maxVy) maxVy = vy;
  }

  return normalizeRectPoints(minVx, minVy, maxVx, maxVy);
}

/**
 * Convert a CSS viewport rect `{ left, top, width, height }` (top-left origin) into a
 * PDF user-space `{ x, y, width, height }` box (bottom-left origin, positive dimensions,
 * clamped to the page's `viewBox`) matching `PdfRedactor`'s `RedactionBox`.
 *
 * Uses `viewport.convertToPdfPoint(x, y)` when available, falling back to the exact
 * inverse affine matrix derived from `{ viewBox, scale, rotation }` (or `viewport.transform`).
 *
 * @param {{ left: number, top: number, width: number, height: number }} vpRect
 * @param {object} viewport
 * @returns {{ x: number, y: number, width: number, height: number }}
 */
export function viewportRectToPdfBox(vpRect, viewport) {
  if (!vpRect || !viewport) {
    throw new TypeError("viewportRectToPdfBox requires both vpRect and viewport.");
  }

  const norm = normalizeRectPoints(
    Number(vpRect.left),
    Number(vpRect.top),
    Number(vpRect.left) + Number(vpRect.width),
    Number(vpRect.top) + Number(vpRect.height),
  );

  const vLeft = norm.left;
  const vTop = norm.top;
  const vRight = norm.left + norm.width;
  const vBottom = norm.top + norm.height;

  let pdfCorners;
  if (typeof viewport.convertToPdfPoint === "function") {
    pdfCorners = [
      viewport.convertToPdfPoint(vLeft, vTop),
      viewport.convertToPdfPoint(vRight, vTop),
      viewport.convertToPdfPoint(vLeft, vBottom),
      viewport.convertToPdfPoint(vRight, vBottom),
    ];
  } else {
    const m = computeViewportTransform(viewport);
    pdfCorners = [
      applyInverseTransformPoint(m, vLeft, vTop),
      applyInverseTransformPoint(m, vRight, vTop),
      applyInverseTransformPoint(m, vLeft, vBottom),
      applyInverseTransformPoint(m, vRight, vBottom),
    ];
  }

  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  for (const [px, py] of pdfCorners) {
    if (px < minX) minX = px;
    if (py < minY) minY = py;
    if (px > maxX) maxX = px;
    if (py > maxY) maxY = py;
  }

  // Clamp to page viewBox when present
  if (Array.isArray(viewport.viewBox) && viewport.viewBox.length === 4) {
    const vbMinX = Math.min(viewport.viewBox[0], viewport.viewBox[2]);
    const vbMaxX = Math.max(viewport.viewBox[0], viewport.viewBox[2]);
    const vbMinY = Math.min(viewport.viewBox[1], viewport.viewBox[3]);
    const vbMaxY = Math.max(viewport.viewBox[1], viewport.viewBox[3]);

    minX = clamp(minX, vbMinX, vbMaxX);
    maxX = clamp(maxX, vbMinX, vbMaxX);
    minY = clamp(minY, vbMinY, vbMaxY);
    maxY = clamp(maxY, vbMinY, vbMaxY);
  }

  return {
    x: minX,
    y: minY,
    width: Math.max(0, maxX - minX),
    height: Math.max(0, maxY - minY),
  };
}
