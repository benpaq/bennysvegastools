// Run: node tools/PremiereTools/tests/test_core.js
// Checks the pure logic ports (captions, switcher, framing). No Premiere needed.
"use strict";
var assert = require("assert");
var path = require("path");
var core = path.join(__dirname, "..", "extension", "js", "core");
var C = require(path.join(core, "captions.js"));
var S = require(path.join(core, "switcher.js"));
var F = require(path.join(core, "framing.js"));

var seed = 12345;
function rnd() { seed = (seed * 1103515245 + 12345) & 0x7fffffff; return seed / 0x7fffffff; }
var VOCAB = ["hello", "world,", "this", "is", "a", "test.", "um", "Dr.", "really?", "okay", "supercalifragilistic", "and", "then", "we", "go!", "vegas", "premiere", "yes;", "no"];

// ---- captions: fuzz invariants (same checks as the VEGAS fuzz test) ----
var runs = 0;
for (var trial = 0; trial < 3000; trial++) {
  var n = 1 + Math.floor(rnd() * 80), t = rnd() * 2, words = [];
  for (var i = 0; i < n; i++) {
    t += rnd() < 0.1 ? rnd() * 2 : rnd() * 0.3;
    var d = 0.05 + rnd() * 0.5;
    words.push({ start: t, end: t + d, text: VOCAB[Math.floor(rnd() * VOCAB.length)], confidence: rnd() });
    t += d;
  }
  var o = {
    maxCharsPerLine: 10 + Math.floor(rnd() * 40), maxLines: 1 + Math.floor(rnd() * 3),
    maxDuration: 1 + rnd() * 6, minDuration: rnd() * 2, pauseSplit: 0.2 + rnd(), holdAfter: rnd() * 0.5,
    dropFillers: rnd() < 0.5, maxCharsPerSecond: rnd() < 0.5 ? 0 : 10 + rnd() * 15,
    minWordConfidence: rnd() < 0.5 ? 0 : rnd() * 0.5, autoCapitalize: rnd() < 0.5
  };
  var caps = C.build(words, o);
  var kept = words.filter(function (w) {
    if (o.minWordConfidence > 0 && w.confidence < o.minWordConfidence) return false;
    if (o.dropFillers && w.text === "um") return false;
    return true;
  }).map(function (w) { return w.text; });
  var got = [];
  caps.forEach(function (c) { c.lines.join(" ").split(" ").forEach(function (x) { got.push(x); }); });
  assert.strictEqual(got.join(" ").toLowerCase(), kept.join(" ").toLowerCase(), "words preserved");
  for (var k = 0; k < caps.length; k++) {
    var c = caps[k];
    assert.ok(c.end > c.start, "positive duration");
    if (k > 0) assert.ok(c.start >= caps[k - 1].end - 1e-9, "no overlap");
    c.lines.forEach(function (l) {
      if (l.indexOf(" ") >= 0) assert.ok(l.length <= o.maxCharsPerLine, "line length " + l.length + " > " + o.maxCharsPerLine);
    });
  }
  runs++;
}
// Specific behaviours
var w2 = [{ start: 0, end: 0.4, text: "vegas," }, { start: 0.5, end: 0.9, text: "rocks" }];
assert.strictEqual(C.build(w2, { findReplace: C.parseFindReplace("VEGAS=>VEGAS Pro") })[0].lines[0], "VEGAS Pro, rocks");
assert.strictEqual(C.formatSrtTime(3725.0456), "01:02:05,046");
var tsv = C.parseWordsTsv("0.000\t0.500\t0.910\thello\n0.6\t0.9\tworld\n# c\n");
assert.deepStrictEqual(tsv.map(function (w) { return [w.text, w.confidence]; }), [["hello", 0.91], ["world", 1]]);
assert.strictEqual(C.parseLanguageCode("English (en)"), "en");
console.log("captions: " + runs + " fuzz runs ok");

// ---- switcher: two mics with bleed + a hot mic ----
var win = 0.1, N = 600; // 60 s
function speaker(w) { return Math.floor(w / 100) % 2; } // 10 s turns
var db = { 0: [], 1: [] };
for (var w = 0; w < N; w++) {
  var sp = speaker(w);
  var noise = function () { return (rnd() - 0.5) * 4; };
  db[0].push((sp === 0 ? -12 : -40) + 10 + noise()); // hot mic (+10 dB) with bleed
  db[1].push((sp === 1 ? -20 : -48) + noise());
}
var bal = S.balanceAndSmooth(db, win, -50);
var sw = S.decideSwitches(bal, win, 3, 1.5, S.SILENT_LEVEL + 1, 0.3, 0.15);
var correct = 0;
for (w = 0; w < N; w++) {
  var tt = w * win, cam = sw[0].cam;
  sw.forEach(function (s) { if (s.time <= tt) cam = s.cam; });
  if (cam === speaker(w)) correct++;
}
assert.ok(correct / N > 0.95, "switch accuracy " + correct / N);
for (var q = 1; q < sw.length; q++) assert.ok(sw[q].time - sw[q - 1].time >= 1.5 - 1e-9, "min hold");
console.log("switcher: " + sw.length + " switches, " + (100 * correct / N).toFixed(1) + "% of windows on the talker");

// overlap -> split
var db2 = { 0: [], 1: [] };
for (w = 0; w < N; w++) {
  var both = w >= 200 && w < 260; // 6 s of crosstalk
  db2[0].push((w < 260 ? -20 : -50) + (rnd() - 0.5) * 2);
  db2[1].push((w >= 200 ? -22 : -50) + (rnd() - 0.5) * 2);
}
var bal2 = S.balanceAndSmooth(db2, win, -50);
var segs = S.findOverlaps(bal2, win, 1.0, 0.3, N * win);
assert.strictEqual(segs.length, 1);
assert.deepStrictEqual(segs[0].cams, [0, 1]);
assert.ok(Math.abs(segs[0].start - 19.7) < 0.5 && Math.abs(segs[0].end - 26.2) < 0.6, JSON.stringify(segs[0]));
var sw2 = S.decideSwitches(bal2, win, 3, 1.5, S.SILENT_LEVEL + 1, 0.3, 0.15);
var pieces = S.planPieces(sw2, segs, N * win);
assert.ok(pieces.some(function (p) { return p.split && p.cams.length === 2; }));
for (q = 1; q < pieces.length; q++) assert.ok(Math.abs(pieces[q].start - pieces[q - 1].end) < 1e-9, "pieces contiguous");
assert.strictEqual(pieces[0].start, 0); assert.ok(Math.abs(pieces[pieces.length - 1].end - N * win) < 1e-9);
console.log("split screen: " + JSON.stringify(segs.map(function (s) { return [s.start.toFixed(2), s.end.toFixed(2), s.cams]; })) + ", " + pieces.length + " pieces");

// BinFeeder vs direct RMS
var bins = new S.LevelBins(10, 0.5), feeder = new S.BinFeeder(bins, 0, 16000);
for (i = 0; i < 16000 * 5; i++) feeder.add(0.5 * Math.sin(i / 10));
bins.toDb().forEach(function (v) { assert.ok(Math.abs(v - 20 * Math.log10(0.5 / Math.SQRT2)) < 0.1, "rms " + v); });

// ---- framing: placeWindow and currentWindow are inverse ----
var src = { w: 1920, h: 1080 }, seq = { w: 1080, h: 1920 };
var winBox = F.box(700, 100, 540, 960), slot = F.box(0, 0, 1080, 1920);
var pl = F.placeWindow(src, winBox, slot, seq);
assert.ok(Math.abs(pl.scale - 200) < 1e-9);
var back = F.currentWindow(src, seq, { scale: pl.scale, position: pl.position }, pl.crop).box;
["x", "y", "w", "h"].forEach(function (k) { assert.ok(Math.abs(back[k] - winBox[k]) < 1e-6, k); });
var back2 = F.currentWindow(src, seq, { scale: pl.scale, position: pl.position }, null).box; // no crop: same visible area
["x", "y", "w", "h"].forEach(function (k) { assert.ok(Math.abs(back2[k] - winBox[k]) < 1e-6, k + " nocrop"); });
// tracked framing: moving the window centre right moves crop right and position left
var tf = F.trackedFraming(src, seq, { win: winBox, scale: pl.scale, position: pl.position, crop: pl.crop }, [970 + 100, 580]);
var moved = F.placeWindow(src, F.box(800, 100, 540, 960), slot, seq);
assert.ok(Math.abs(tf.position[0] - moved.position[0]) < 1e-9 && Math.abs(tf.crop.left - moved.crop.left) < 1e-9);
var plan = F.makePlan({ layout: "stack", position: 0, size: 40, shape: 0, margin: 30 }, 1080, 1920);
assert.deepStrictEqual(plan.camSlot, { x: 0, y: 0, w: 1080, h: 768 });
console.log("framing: ok");
console.log("ALL TESTS PASSED");
