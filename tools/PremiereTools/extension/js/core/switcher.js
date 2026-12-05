// Switching logic for Auto Switch Multicam (Premiere).
// Port of the VEGAS AutoSwitchMulticamUI.cs v1.2 analysis: per-window loudness,
// mic balancing (v1.1), DecideSwitches with hysteresis / min hold / click guard /
// pre-roll, and overlap detection for split screen (v1.2).
// Pure JavaScript: tests/test_switcher.js runs it directly.
"use strict";

var SILENT_LEVEL = -1000.0;
var OVERLAP_ACTIVE_DB = -9.0;

var BUILT_IN_PRESETS = [
  { name: "Default", window: 0.5, hysteresis: 3.0, minHold: 1.5, lead: 0.3, silenceFloor: -50.0, sustain: 0.15, builtIn: true },
  { name: "Podcast (quiet room)", window: 0.5, hysteresis: 2.0, minHold: 1.0, lead: 0.2, silenceFloor: -55.0, sustain: 0.10, builtIn: true },
  { name: "Loud room / crosstalk", window: 0.5, hysteresis: 5.0, minHold: 2.0, lead: 0.3, silenceFloor: -45.0, sustain: 0.25, builtIn: true },
  { name: "Fast cuts", window: 0.25, hysteresis: 2.0, minHold: 0.5, lead: 0.15, silenceFloor: -50.0, sustain: 0.10, builtIn: true }
];

// Energy bins: energy[w] accumulates sum(sample^2)/sampleRate for window w.
function LevelBins(n, win) {
  this.energy = new Float64Array(n);
  this.win = win;
}
LevelBins.prototype.toDb = function () {
  var db = new Array(this.energy.length);
  for (var i = 0; i < db.length; i++) db[i] = 10.0 * Math.log10(Math.max(this.energy[i] / this.win, 1e-18));
  return db;
};

// Feeds mono samples that start at second t0 (relative to the analysis range).
function BinFeeder(bins, t0, sampleRate) {
  this.bins = bins; this.t0 = t0; this.sr = sampleRate;
  this.frame = 0; this.bin = -2; this.nextBoundary = 0;
}
BinFeeder.prototype.add = function (s) {
  if (this.frame >= this.nextBoundary || this.bin === -2) {
    var t = this.t0 + this.frame / this.sr;
    this.bin = Math.floor(t / this.bins.win);
    this.nextBoundary = Math.ceil(((this.bin + 1) * this.bins.win - this.t0) * this.sr);
    if (this.nextBoundary <= this.frame) this.nextBoundary = this.frame + 1;
  }
  if (this.bin >= 0 && this.bin < this.bins.energy.length) this.bins.energy[this.bin] += s * s / this.sr;
  this.frame++;
};
// Speed-up for a whole Int16 little-endian buffer.
BinFeeder.prototype.addInt16 = function (buf, byteOffset, byteLength) {
  for (var i = byteOffset; i + 1 < byteOffset + byteLength; i += 2) this.add(buf.readInt16LE(i) / 32768.0);
};

function percentile(values, q) {
  if (values.length === 0) return -120.0;
  var copy = Array.prototype.slice.call(values).sort(function (a, b) { return a - b; });
  var idx = Math.round(q * (copy.length - 1));
  if (idx < 0) idx = 0;
  if (idx >= copy.length) idx = copy.length - 1;
  return copy[idx];
}

// dbByCam: { camIndex: [db per window] } -> balanced levels relative to each mic's speech level.
function balanceAndSmooth(dbByCam, windowSeconds, silenceFloorDb) {
  var result = {};
  var half = Math.max(0, Math.round(0.15 / windowSeconds));
  Object.keys(dbByCam).forEach(function (key) {
    var db = dbByCam[key];
    var n = db.length;
    var smooth = new Array(n);
    for (var i = 0; i < n; i++) {
      var sum = 0, cnt = 0;
      for (var j = i - half; j <= i + half; j++) {
        if (j < 0 || j >= n) continue;
        sum += Math.pow(10.0, db[j] / 10.0); cnt++;
      }
      smooth[i] = 10.0 * Math.log10(Math.max(sum / Math.max(1, cnt), 1e-18));
    }
    var floor = percentile(smooth, 0.10);
    var talkGate = Math.max(floor + 8.0, silenceFloorDb);
    var talking = smooth.filter(function (v) { return v >= talkGate; });
    var speech = talking.length >= 5 ? percentile(talking, 0.90) : percentile(smooth, 0.99);
    if (speech <= talkGate) speech = talkGate + 6.0;
    var rel = new Array(n);
    for (var k = 0; k < n; k++) rel[k] = smooth[k] >= talkGate ? smooth[k] - speech : SILENT_LEVEL;
    result[key] = rel;
  });
  return result;
}

function sortedCams(dict) {
  return Object.keys(dict).map(Number).sort(function (a, b) { return a - b; });
}

// Returns [{time, cam}] (time in seconds from the range start). The first entry is at 0.
function decideSwitches(dbByCam, windowSeconds, hysteresisDb, minHoldSeconds, silenceFloorDb, leadSeconds, sustainSeconds) {
  var cams = sortedCams(dbByCam);
  var nWindows = Infinity;
  cams.forEach(function (c) { nWindows = Math.min(nWindows, dbByCam[c].length); });
  if (!isFinite(nWindows)) nWindows = 0;

  var minHoldWindows = Math.max(1, Math.round(minHoldSeconds / windowSeconds));
  var sustainWindows = sustainSeconds > 0 ? Math.max(2, Math.ceil(sustainSeconds / windowSeconds)) : 1;

  var raw = [];
  var currentCam = -1, windowsSinceSwitch = 0, pendingCandidate = -1, pendingCount = 0;

  for (var w = 0; w < nWindows; w++) {
    var candidate = cams[0], candidateLevel = -Infinity;
    for (var ci = 0; ci < cams.length; ci++) {
      var lvl = dbByCam[cams[ci]][w];
      if (lvl > candidateLevel) { candidateLevel = lvl; candidate = cams[ci]; }
    }
    if (currentCam === -1) {
      currentCam = candidateLevel > silenceFloorDb ? candidate : cams[0];
      raw.push([0, currentCam]);
      windowsSinceSwitch = 0; pendingCandidate = -1; pendingCount = 0;
      continue;
    }
    windowsSinceSwitch++;
    if (candidate === currentCam) { pendingCandidate = -1; pendingCount = 0; continue; }
    if (candidate === pendingCandidate) pendingCount++;
    else { pendingCandidate = candidate; pendingCount = 1; }

    var currentLevel = dbByCam[currentCam][w];
    var loudEnough = candidateLevel > silenceFloorDb;
    var clearlyLouder = (candidateLevel - currentLevel) >= hysteresisDb;
    var heldLongEnough = windowsSinceSwitch >= minHoldWindows;
    var sustainedEnough = pendingCount >= sustainWindows;
    if (loudEnough && clearlyLouder && heldLongEnough && sustainedEnough) {
      raw.push([w, candidate]);
      currentCam = candidate;
      windowsSinceSwitch = 0; pendingCandidate = -1; pendingCount = 0;
    }
  }

  var result = [];
  var lastTime = -Infinity;
  for (var i = 0; i < raw.length; i++) {
    var t = raw[i][0] * windowSeconds;
    if (i > 0) t -= leadSeconds;
    if (t < 0) t = 0;
    if (t <= lastTime) t = lastTime + 0.01;
    result.push({ time: t, cam: raw[i][1] });
    lastTime = t;
  }
  if (result.length > 1) {
    var filtered = [result[0]];
    for (var r = 1; r < result.length; r++) {
      if (result[r].time - filtered[filtered.length - 1].time < minHoldSeconds) continue;
      filtered.push(result[r]);
    }
    result = filtered;
  }
  var totalDuration = nWindows * windowSeconds;
  while (result.length > 1) {
    if (totalDuration - result[result.length - 1].time < minHoldSeconds) result.pop();
    else break;
  }
  return result;
}

function sameCams(a, b) {
  if (a.length !== b.length) return false;
  for (var i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
  return true;
}

// rel = balanced levels. Returns [{start, end, cams:[...]}] in seconds from the range start.
function findOverlaps(rel, win, minOverlapSec, leadSec, totalSec) {
  var segs = [];
  var cams = sortedCams(rel);
  if (minOverlapSec <= 0 || cams.length < 2) return segs;
  var n = Infinity;
  cams.forEach(function (c) { n = Math.min(n, rel[c].length); });

  var overlap = new Array(n);
  for (var w = 0; w < n; w++) {
    var c = 0;
    cams.forEach(function (cam) { if (rel[cam][w] >= OVERLAP_ACTIVE_DB) c++; });
    overlap[w] = c >= 2;
  }
  var gap = Math.max(1, Math.round(0.6 / win));
  var lastOn = -1;
  for (w = 0; w < n; w++) {
    if (!overlap[w]) continue;
    if (lastOn >= 0 && w - lastOn - 1 > 0 && w - lastOn - 1 <= gap)
      for (var k = lastOn + 1; k < w; k++) overlap[k] = true;
    lastOn = w;
  }

  var minWin = Math.max(1, Math.round(minOverlapSec / win));
  var i = 0;
  while (i < n) {
    if (!overlap[i]) { i++; continue; }
    var j = i;
    while (j < n && overlap[j]) j++;
    if (j - i >= minWin) {
      var counts = [];
      cams.forEach(function (cam) {
        var cnt = 0;
        for (var x = i; x < j; x++) if (rel[cam][x] >= OVERLAP_ACTIVE_DB) cnt++;
        if (cnt >= 0.3 * (j - i)) counts.push([cam, cnt]);
      });
      // Stable sort by count, descending (C# List.Sort is unstable, but ties keep cam order here).
      counts.sort(function (a, b) { return b[1] - a[1] || a[0] - b[0]; });
      if (counts.length >= 2) {
        var seg = { cams: [], start: 0, end: 0 };
        for (var q = 0; q < counts.length && q < 4; q++) seg.cams.push(counts[q][0]);
        seg.cams.sort(function (a, b) { return a - b; });
        seg.start = Math.max(0, i * win - leadSec);
        seg.end = Math.min(totalSec, j * win + 0.25);
        if (segs.length > 0 && seg.start < segs[segs.length - 1].end) {
          var prev = segs[segs.length - 1];
          if (sameCams(prev.cams, seg.cams)) { prev.end = seg.end; seg = null; }
          else seg.start = prev.end;
        }
        if (seg && seg.end - seg.start >= minOverlapSec * 0.5) segs.push(seg);
      }
    }
    i = j;
  }
  return segs;
}

// Output-frame slots (pixels, y down) for k people.
function splitSlots(k, W, H) {
  var r = [];
  if (k === 4) {
    var hw = W / 2, hh = H / 2;
    return [{ x: 0, y: 0, w: hw, h: hh }, { x: hw, y: 0, w: hw, h: hh }, { x: 0, y: hh, w: hw, h: hh }, { x: hw, y: hh, w: hw, h: hh }];
  }
  var portrait = H > W;
  for (var i = 0; i < k; i++) {
    if (portrait) r.push({ x: 0, y: H * i / k, w: W, h: H / k });
    else r.push({ x: W * i / k, y: 0, w: W / k, h: H });
  }
  return r;
}

// Turns switches + split segments into a list of timeline pieces:
// [{start, end, cams:[...], split:bool}] covering [0, total). Split segments win.
function planPieces(switches, splits, total) {
  var bounds = [0, total];
  switches.forEach(function (s) { bounds.push(s.time); });
  splits.forEach(function (s) { bounds.push(s.start, s.end); });
  bounds = bounds.filter(function (t) { return t >= 0 && t <= total; }).sort(function (a, b) { return a - b; });
  var uniq = [];
  bounds.forEach(function (t) { if (uniq.length === 0 || t - uniq[uniq.length - 1] > 1e-6) uniq.push(t); });

  function camAt(t) {
    var cam = switches.length ? switches[0].cam : 0;
    for (var i = 0; i < switches.length; i++) if (switches[i].time <= t + 1e-9) cam = switches[i].cam;
    return cam;
  }
  function splitAt(t) {
    for (var i = 0; i < splits.length; i++) if (t >= splits[i].start - 1e-9 && t < splits[i].end - 1e-9) return splits[i];
    return null;
  }

  var pieces = [];
  for (var i = 0; i + 1 < uniq.length; i++) {
    var a = uniq[i], b = uniq[i + 1];
    var mid = (a + b) / 2;
    var sp = splitAt(mid);
    var p = sp ? { start: a, end: b, cams: sp.cams.slice(), split: true } : { start: a, end: b, cams: [camAt(mid)], split: false };
    var last = pieces[pieces.length - 1];
    if (last && last.split === p.split && sameCams(last.cams, p.cams)) last.end = b;
    else pieces.push(p);
  }
  return pieces;
}

module.exports = {
  SILENT_LEVEL: SILENT_LEVEL,
  BUILT_IN_PRESETS: BUILT_IN_PRESETS,
  LevelBins: LevelBins,
  BinFeeder: BinFeeder,
  percentile: percentile,
  balanceAndSmooth: balanceAndSmooth,
  decideSwitches: decideSwitches,
  findOverlaps: findOverlaps,
  splitSlots: splitSlots,
  planPieces: planPieces
};
