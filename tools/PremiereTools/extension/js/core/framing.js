// Framing math shared by the Premiere tools.
//
// VEGAS frames a clip with Pan/Crop (a window on the source) plus Track Motion.
// Premiere has no track motion, so every clip carries its own framing:
//   Crop effect  -> which part of the source is visible (the "window")
//   Motion       -> Scale + Position put that window into a slot of the frame
// Standard effects render before the fixed Motion effect, so Crop works in
// source pixels and Motion then scales/moves the cropped picture.
//
// Conventions here: boxes are {x, y, w, h} in pixels, y down. The Motion anchor
// point is assumed to be Premiere's default (the centre of the source), and
// Position is returned normalized to the sequence frame (0..1), which is how
// ExtendScript reads and writes it.
"use strict";

function box(x, y, w, h) { return { x: x, y: y, w: w, h: h }; }
function cx(b) { return b.x + b.w / 2; }
function cy(b) { return b.y + b.h / 2; }
function aspect(b) { return b.w / b.h; }
function clamp(v, lo, hi) { return lo > hi ? (lo + hi) / 2 : Math.max(lo, Math.min(hi, v)); }

// Largest box of the given aspect that fits in w x h, centred.
function fitAspect(a, w, h) {
  var bw = w, bh = w / a;
  if (bh > h) { bh = h; bw = h * a; }
  return box((w - bw) / 2, (h - bh) / 2, bw, bh);
}

// Motion + Crop that show source window `win` (source px) filling `slot`
// (sequence px), keeping the window's shape (fitted if aspects differ).
//   src: {w, h} source size, seq: {w, h} sequence size
// Returns { scale (percent), position [x, y] normalized, crop {left, top, right, bottom} percent }.
function placeWindow(src, win, slot, seq) {
  var s = Math.min(slot.w / win.w, slot.h / win.h);
  var px = cx(slot) - (cx(win) - src.w / 2) * s;
  var py = cy(slot) - (cy(win) - src.h / 2) * s;
  return {
    scale: s * 100,
    position: [px / seq.w, py / seq.h],
    crop: {
      left: Math.max(0, win.x / src.w * 100),
      top: Math.max(0, win.y / src.h * 100),
      right: Math.max(0, (src.w - win.x - win.w) / src.w * 100),
      bottom: Math.max(0, (src.h - win.y - win.h) / src.h * 100)
    }
  };
}

// The part of the source a clip currently shows: its Crop box if it has one,
// otherwise the part of the source that lands inside the sequence frame.
//   motion: {scale (percent), position [x, y] normalized}, crop: {left, top, right, bottom} percent or null
function currentWindow(src, seq, motion, crop) {
  var hasCrop = crop && (crop.left + crop.right + crop.top + crop.bottom) > 0.01;
  if (hasCrop) {
    var x = crop.left / 100 * src.w, y = crop.top / 100 * src.h;
    return { box: box(x, y, src.w * (1 - (crop.left + crop.right) / 100), src.h * (1 - (crop.top + crop.bottom) / 100)), fromCrop: true };
  }
  var s = (motion.scale || 100) / 100;
  var px = motion.position[0] * seq.w, py = motion.position[1] * seq.h;
  // Source point under the frame's top-left / bottom-right corners.
  var x0 = src.w / 2 + (0 - px) / s, y0 = src.h / 2 + (0 - py) / s;
  var x1 = src.w / 2 + (seq.w - px) / s, y1 = src.h / 2 + (seq.h - py) / s;
  return { box: box(x0, y0, x1 - x0, y1 - y0), fromCrop: false };
}

// ---------------------------------------------------------------- Facecam Layout

var SHAPES = ["16:9", "4:3", "1:1", "9:16"];
function shapeAspect(i) { return [16 / 9, 4 / 3, 1, 9 / 16][i] || 16 / 9; }

// settings: {layout: "corner"|"split"|"stack", position: int, size: percent, shape: int, margin: px}
function makePlan(s, W, H) {
  var full = box(0, 0, W, H);
  var size = s.size / 100;
  var p = { gameNoCam: full };
  if (s.layout === "corner") {
    var a = shapeAspect(s.shape);
    var cw = W * size, ch = cw / a;
    if (ch > H * 0.95) { ch = H * 0.95; cw = ch * a; }
    var m = s.margin;
    var right = s.position === 1 || s.position === 3;
    var bottom = s.position === 2 || s.position === 3;
    p.camSlot = box(right ? W - m - cw : m, bottom ? H - m - ch : m, cw, ch);
    p.gameWithCam = full;
    p.touchGameplay = false;
  } else if (s.layout === "split") {
    var sw = Math.round(W * size);
    var r = s.position === 1;
    p.camSlot = box(r ? W - sw : 0, 0, sw, H);
    p.gameWithCam = box(r ? 0 : sw, 0, W - sw, H);
    p.touchGameplay = true;
  } else {
    var sh = Math.round(H * size);
    var b = s.position === 1;
    p.camSlot = box(0, b ? H - sh : 0, W, sh);
    p.gameWithCam = box(0, b ? 0 : sh, W, H - sh);
    p.touchGameplay = true;
  }
  return p;
}

// New facecam window: slot-shaped, around the current framing's centre, keeping
// the zoom if the clip was already cropped (VEGAS ApplyCamCrop).
function camWindow(src, current, slotAspect, keepZoom, zoomPercent) {
  var full = fitAspect(slotAspect, src.w, src.h);
  var zoom = Math.max(1, zoomPercent / 100);
  var cur = current;
  var isFull = !cur || (cur.w >= src.w - 1 && cur.h >= src.h - 1);
  var h = keepZoom && !isFull ? cur.h : full.h / zoom;
  var w = h * slotAspect;
  if (w > full.w) { w = full.w; h = w / slotAspect; }
  if (h > full.h) { h = full.h; w = h * slotAspect; }
  var x = isFull ? src.w / 2 : cx(cur), y = isFull ? src.h / 2 : cy(cur);
  x = clamp(x, w / 2, src.w - w / 2);
  y = clamp(y, h / 2, src.h - h / 2);
  return box(x - w / 2, y - h / 2, w, h);
}

// Gameplay window for a slot: fill crops to the slot's shape around the current
// centre, fit shows the whole source.
function gameWindow(src, current, slot, fill) {
  if (!fill) return box(0, 0, src.w, src.h);
  var b = fitAspect(aspect(slot), src.w, src.h);
  var isFull = !current || (current.w >= src.w - 1 && current.h >= src.h - 1);
  var x = isFull ? src.w / 2 : cx(current), y = isFull ? src.h / 2 : cy(current);
  x = clamp(x, b.w / 2, src.w - b.w / 2);
  y = clamp(y, b.h / 2, src.h - b.h / 2);
  return box(x - b.w / 2, y - b.h / 2, b.w, b.h);
}

function mergeSpans(spans, tol) {
  spans = spans.slice().sort(function (a, b) { return a[0] - b[0]; });
  var out = [];
  spans.forEach(function (s) {
    if (out.length && s[0] <= out[out.length - 1][1] + tol) out[out.length - 1][1] = Math.max(out[out.length - 1][1], s[1]);
    else out.push([s[0], s[1]]);
  });
  return out;
}
function changePoints(spans) { var c = []; spans.forEach(function (s) { c.push(s[0], s[1]); }); return c; }
function camAt(spans, t) { for (var i = 0; i < spans.length; i++) if (t >= spans[i][0] && t < spans[i][1]) return true; return false; }

// ---------------------------------------------------------------- Split screen (switcher)

// Centred, slot-shaped part of the camera filling the slot (VEGAS FrameInSlot).
function splitWindow(src, slot) { return fitAspect(aspect(slot), src.w, src.h); }

// ---------------------------------------------------------------- Face Track

// The helper reports the window centre (source px) over time. Moving the window
// means moving the Crop box by the same amount and moving Position the other way,
// so the picture stays put in its slot.
function trackedFraming(src, seq, base, centre) {
  // base: { win: box, scale: percent, position: [nx, ny], crop: {...}|null }
  var dx = centre[0] - cx(base.win), dy = centre[1] - cy(base.win);
  var s = base.scale / 100;
  var out = { position: [base.position[0] - dx * s / seq.w, base.position[1] - dy * s / seq.h] };
  if (base.crop) {
    out.crop = {
      left: base.crop.left + dx / src.w * 100, right: base.crop.right - dx / src.w * 100,
      top: base.crop.top + dy / src.h * 100, bottom: base.crop.bottom - dy / src.h * 100
    };
  }
  return out;
}

module.exports = {
  box: box, fitAspect: fitAspect, placeWindow: placeWindow, currentWindow: currentWindow,
  SHAPES: SHAPES, shapeAspect: shapeAspect, makePlan: makePlan, camWindow: camWindow, gameWindow: gameWindow,
  mergeSpans: mergeSpans, changePoints: changePoints, camAt: camAt, splitWindow: splitWindow,
  trackedFraming: trackedFraming, clamp: clamp
};
