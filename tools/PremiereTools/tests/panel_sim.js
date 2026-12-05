// End-to-end simulation of the panel against a fake Premiere.
// Runs the real index.html + js/main.js (in jsdom) and the real jsx/host.jsx (in a Node vm)
// on a small mock of Premiere's ExtendScript object model, with real ffmpeg for audio.
// It catches wiring bugs; it can't prove Premiere's own API behaves like the mock.
//
//   npm i jsdom@24   (once, anywhere on NODE_PATH)
//   node tools/PremiereTools/tests/panel_sim.js
"use strict";
var fs = require("fs"), os = require("os"), path = require("path"), vm = require("vm"), cp = require("child_process");
var assert = require("assert");
var JSDOM = require("jsdom").JSDOM;

var EXT = path.join(__dirname, "..", "extension");
var TMP = fs.mkdtempSync(path.join(os.tmpdir(), "bvt-sim-"));
var TICKS = 254016000000;

// ---------------------------------------------------------------- fake tool installs
process.env.LOCALAPPDATA = path.join(TMP, "local");
process.env.APPDATA = path.join(TMP, "roaming");
var toolsDir = path.join(process.env.LOCALAPPDATA, "BennysVegasTools");
fs.mkdirSync(path.join(toolsDir, "AutoSwitchMulticam"), { recursive: true });
fs.mkdirSync(path.join(toolsDir, "FaceTrack"), { recursive: true });
var ffmpegPath = cp.execSync("command -v ffmpeg").toString().trim();
fs.symlinkSync(ffmpegPath, path.join(toolsDir, "AutoSwitchMulticam", "ffmpeg.exe"));
// Fake face tracker: window starts centred, then glides right.
fs.writeFileSync(path.join(toolsDir, "FaceTrack", "facetrack.exe"),
  "#!/bin/sh\necho DETECTOR fake\necho PROGRESS 0.5\necho 'KF 10.0000 960.00 540.00 hold'\n" +
  "echo 'KF 12.0000 960.00 540.00 smooth'\necho 'KF 13.0000 1200.00 540.00 hold'\necho 'DONE 3 keyframes, face found in 10/10 samples'\n");
fs.chmodSync(path.join(toolsDir, "FaceTrack", "facetrack.exe"), 0o755);

// Mic files: person 0 talks 0-10 s and 20-26 s, person 1 talks 10-26 s (crosstalk 20-26 s), with a little bleed.
function tone(file, spans, freq) {
  var expr = spans.map(function (s) { return "between(t," + s[0] + "," + s[1] + ")"; }).join("+");
  cp.execSync(ffmpegPath + " -v error -y -f lavfi -i \"sine=frequency=" + freq + ":duration=40\" -af \"volume='0.02+0.6*(" + expr + ")':eval=frame\" " + file);
}
var mic0 = path.join(TMP, "mic0.wav"), mic1 = path.join(TMP, "mic1.wav");
tone(mic0, [[0, 10], [20, 26]], 220);
tone(mic1, [[10, 26]], 330);
fs.writeFileSync(path.join(TMP, "face.mp4"), ""); // the fake tracker never opens it

// ---------------------------------------------------------------- mock Premiere
function Time(sec) { this._s = sec || 0; }
Object.defineProperty(Time.prototype, "seconds", { get: function () { return this._s; }, set: function (v) { this._s = Number(v); } });
Object.defineProperty(Time.prototype, "ticks", { get: function () { return String(Math.round(this._s * TICKS)); }, set: function (v) { this._s = Number(v) / TICKS; } });
Time.prototype.getFormatted = function () { return "T" + this._s; };

function coll(arr, countName) {
  Object.defineProperty(arr, countName || "numItems", { get: function () { return arr.length; } });
  return arr;
}
function Param(name, value) { this.displayName = name; this.value = value; this.keys = []; this.tv = false; this.interp = {}; }
Param.prototype.getValue = function () { return this.value; };
Param.prototype.setValue = function (v) { if (this.tv) throw new Error("setValue on time-varying " + this.displayName); this.value = v; return 0; };
Param.prototype.isTimeVarying = function () { return this.tv; };
Param.prototype.setTimeVarying = function (b) { this.tv = b; if (!b) this.keys = []; return 0; };
Param.prototype.addKey = function (t) { if (!this.tv) throw new Error("addKey needs time varying"); this.keys.push({ t: t.seconds, v: this.value }); return 0; };
Param.prototype.setValueAtKey = function (t, v) {
  var k = this.keys.filter(function (x) { return Math.abs(x.t - t.seconds) < 1e-6; })[0];
  if (!k) throw new Error("no key at " + t.seconds); k.v = v; return 0;
};
Param.prototype.getKeys = function () { return this.keys.map(function (k) { return new Time(k.t); }); };
Param.prototype.getValueAtKey = function (t) { return this.keys.filter(function (x) { return Math.abs(x.t - t.seconds) < 1e-6; })[0].v; };
Param.prototype.setInterpolationTypeAtKey = function (t, mode) { this.interp[t.seconds] = mode; return 0; };
Param.prototype.areKeyframesSupported = function () { return true; };

function Component(matchName, displayName, params) { this.matchName = matchName; this.displayName = displayName; this.properties = coll(params); }
function motion() {
  return new Component("AE.ADBE Motion", "Motion", [new Param("Position", [0.5, 0.5]), new Param("Scale", 100), new Param("Scale Width", 100),
    new Param("Uniform Scale", true), new Param("Rotation", 0), new Param("Anchor Point", [0.5, 0.5]), new Param("Anti-flicker Filter", 0)]);
}
function crop() { return new Component("AE.ADBE Crop", "Crop", [new Param("Left", 0), new Param("Top", 0), new Param("Right", 0), new Param("Bottom", 0), new Param("Zoom", false), new Param("Edge Feather", 0)]); }
function cloneComp(c) {
  var n = new Component(c.matchName, c.displayName, c.properties.map(function (p) {
    var q = new Param(p.displayName, Array.isArray(p.value) ? p.value.slice() : p.value);
    q.tv = p.tv; q.keys = p.keys.map(function (k) { return { t: k.t, v: k.v }; }); return q;
  }));
  return n;
}
function Item(mediaPath, w, h) {
  this.getMediaPath = function () { return mediaPath; };
  this.getProjectMetadata = function () { return w ? "<x:Column.Intrinsic.VideoInfo>" + w + " x " + h + " (1.0)</x:Column.Intrinsic.VideoInfo>" : ""; };
  this.isSequence = function () { return false; };
  this.type = 1;
}
function Clip(name, item, start, end, inPoint, video) {
  this.name = name; this.projectItem = item;
  this.start = new Time(start); this.end = new Time(end); this.inPoint = new Time(inPoint); this.outPoint = new Time(inPoint + end - start);
  this.components = coll(video ? [new Component("AE.ADBE Opacity", "Opacity", []), motion()] : []);
  this.disabled = false; this.sel = false;
}
Clip.prototype.getSpeed = function () { return 1; };
Clip.prototype.isSelected = function () { return this.sel; };
function Track(name, clips) { this.name = name; this.clips = coll(clips); }
Track.prototype.isMuted = function () { return false; };

var log = [];
var camItem0 = new Item(path.join(TMP, "cam0.mp4"), 1920, 1080), camItem1 = new Item(path.join(TMP, "cam1.mp4"), 1920, 1080);
var seq = {
  name: "Podcast ep 1", sequenceID: "seq1", timebase: String(TICKS / 30), frameSizeHorizontal: 1920, frameSizeVertical: 1080,
  end: String(40 * TICKS), videoDisplayFormat: 104,
  videoTracks: coll([
    new Track("Cam A", [new Clip("camA.mp4", camItem0, 0, 40, 5, true)]),
    new Track("Cam B", [new Clip("camB.mp4", camItem1, 0, 40, 7, true)]),
    new Track("Facecam", [new Clip("face.mp4", new Item(path.join(TMP, "face.mp4"), 1920, 1080), 0, 20, 10, true)])
  ], "numTracks"),
  audioTracks: coll([
    new Track("Mic A", [new Clip("mic0.wav", new Item(mic0), 0, 40, 0, false)]),
    new Track("Mic B", [new Clip("mic1.wav", new Item(mic1), 0, 40, 0, false)])
  ], "numTracks"),
  getInPointAsTime: function () { return new Time(0); },
  getOutPointAsTime: function () { return new Time(0); },
  getSettings: function () { return { videoFrameWidth: seq.frameSizeHorizontal, videoFrameHeight: seq.frameSizeVertical, videoFrameRate: new Time(1 / 30) }; },
  setSettings: function (s) { seq.frameSizeHorizontal = s.videoFrameWidth; seq.frameSizeVertical = s.videoFrameHeight; },
  createCaptionTrack: function (item, start) { log.push(["captionTrack", item.getMediaPath(), start]); return true; },
  importMGT: function (p, ticks, v) {
    var c = new Clip("mogrt", new Item(p), Number(ticks) / TICKS, Number(ticks) / TICKS + 5, 0, true);
    var text = new Param("Source Text", '{"textEditValue":"Template","fontTextRunLength":[8],"fontEditValue":["Arial"]}');
    c.getMGTComponent = function () { return new Component("mgt", "Graphic Parameters", [text]); };
    c.textParam = text;
    while (seq.videoTracks.length <= v) seq.videoTracks.push(new Track("V" + (seq.videoTracks.length + 1), []));
    seq.videoTracks[v].clips.push(c);
    return c;
  }
};
var imported = [];
var app = {
  version: "26.0", build: "1",
  project: {
    path: "/x.prproj", activeSequence: seq,
    importFiles: function (paths) { paths.forEach(function (p) { imported.push(new Item(p)); }); return true; },
    getInsertionBin: function () { return null; },
    rootItem: { children: coll(imported) }
  },
  enableQE: function () {}
};
function qeTrack(i) {
  var t = seq.videoTracks[i];
  return {
    get numItems() { return t.clips.length; },
    getItemAt: function (j) { var c = t.clips[j]; return { type: "Clip", name: c.name, start: { secs: c.start.seconds }, addVideoEffect: function () { c.components.push(crop()); } }; },
    razor: function (tc) {
      var s = Number(String(tc).substring(1));
      for (var j = 0; j < t.clips.length; j++) {
        var c = t.clips[j];
        if (s > c.start.seconds + 1e-6 && s < c.end.seconds - 1e-6) {
          var n = new Clip(c.name, c.projectItem, s, c.end.seconds, c.inPoint.seconds + (s - c.start.seconds), false);
          n.components = coll(c.components.map(cloneComp)); n.disabled = c.disabled;
          c.end = new Time(s); c.outPoint = new Time(c.inPoint.seconds + s - c.start.seconds);
          t.clips.splice(j + 1, 0, n);
          return;
        }
      }
    }
  };
}
var qe = { project: { getActiveSequence: function () { return { getVideoTrackAt: qeTrack, addTracks: function (nv) { for (var i = 0; i < nv; i++) seq.videoTracks.push(new Track("V" + (seq.videoTracks.length + 1), [])); } }; }, getVideoEffectByName: function (n) { return n === "Crop" ? {} : null; } } };

var ctx = vm.createContext({ app: app, qe: qe, Time: Time, ProjectItemType: { BIN: 2 }, Sequence: { CAPTION_FORMAT_SUBTITLE: 0 } });
vm.runInContext(fs.readFileSync(path.join(EXT, "jsx", "host.jsx"), "utf8"), ctx);

// ---------------------------------------------------------------- panel in jsdom
var html = fs.readFileSync(path.join(EXT, "index.html"), "utf8").replace('<script src="js/main.js"></script>', "");
var dom = new JSDOM(html, { runScripts: "outside-only", url: "file://" + EXT + "/index.html" });
var w = dom.window;
w.require = require;
w.process = process;
w.confirm = function () { return true; };
w.prompt = function () { return "My preset"; };
w.__adobe_cep__ = {
  getSystemPath: function () { return EXT; },
  evalScript: function (script, cb) {
    var res;
    try { res = vm.runInContext(script, ctx); } catch (e) { res = "EvalScript error."; console.error(e); }
    setTimeout(function () { cb(res); }, 0);
  }
};
w.cep = { fs: { showOpenDialogEx: function () { return { data: [] }; } } };
w.eval(fs.readFileSync(path.join(EXT, "js", "main.js"), "utf8"));
var doc = w.document;

function sleep(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
async function waitIdle() {
  for (var i = 0; i < 600; i++) {
    await sleep(50);
    var b = doc.querySelector(".page.on button.go");
    if (b && !b.disabled) return doc.getElementById("status").textContent;
  }
  throw new Error("timed out");
}
function tab(name) { Array.prototype.filter.call(doc.querySelectorAll("nav button"), function (b) { return b.textContent === name; })[0].click(); }
function go() { doc.querySelector(".page.on button.go").click(); }
function isErr() { return doc.getElementById("status").className === "error"; }
function param(clip, comp, name) {
  var c = clip.components.filter(function (x) { return x.matchName === comp; })[0];
  return c && c.properties.filter(function (p) { return p.displayName === name; })[0];
}

(async function main() {
  await sleep(100);

  // ---- Auto Switch
  tab("Auto Switch"); await sleep(100);
  go();
  var msg = await waitIdle();
  console.log("[Auto Switch] " + msg.replace(/\n/g, " | "));
  assert.ok(!isErr(), msg);
  var a = seq.videoTracks[0].clips, b = seq.videoTracks[1].clips;
  function onAt(clips, t) { return clips.filter(function (c) { return t >= c.start.seconds && t < c.end.seconds; })[0]; }
  assert.ok(!onAt(a, 5).disabled && onAt(b, 5).disabled, "cam A at 5 s");
  assert.ok(onAt(a, 15).disabled && !onAt(b, 15).disabled, "cam B at 15 s");
  assert.ok(!onAt(a, 23).disabled && !onAt(b, 23).disabled, "both at 23 s (split)");
  assert.ok(Math.abs(param(onAt(a, 23), "AE.ADBE Crop", "Left").value - 25) < 0.01, "split crop");
  assert.ok(Math.abs(param(onAt(b, 23), "AE.ADBE Motion", "Position").value[0] - 0.75) < 0.01, "split position right half");
  assert.ok(!onAt(a, 30).disabled !== !onAt(b, 30).disabled, "one cam after the overlap");
  a.concat(b).forEach(function (c) { assert.ok(Math.abs(c.inPoint.seconds - c.start.seconds - (c.projectItem === camItem0 ? 5 : 7)) < 1e-6, "sync kept"); });

  // ---- Facecam Layout (vertical stack): facecam V3 0-20 s; gameplay V1
  tab("Layout"); await sleep(150);
  var cams = doc.querySelectorAll(".page.on select")[0];
  cams.value = "2";
  Array.prototype.forEach.call(doc.querySelectorAll(".page.on input[type=checkbox][data-index]"), function (cb) { cb.checked = cb.getAttribute("data-index") === "0"; });
  go();
  msg = await waitIdle();
  console.log("[Layout] " + msg.replace(/\n/g, " | "));
  assert.ok(!isErr(), msg);
  assert.strictEqual(seq.frameSizeHorizontal, 1080);
  var face = seq.videoTracks[2].clips[0];
  // stack 40%: cam slot 1080x768 (1.406:1), 16:9 source -> window 1518.75x1080 -> scale 71.11%
  assert.ok(Math.abs(param(face, "AE.ADBE Motion", "Scale").value - 1080 / 1518.75 * 100) < 0.01, "cam scale " + param(face, "AE.ADBE Motion", "Scale").value);
  // The facecam ends at 20 s: gameplay goes full screen there (hold keys inside a clip, or a
  // different static framing on each side of a cut).
  var gclips = seq.videoTracks[0].clips;
  var across = gclips.filter(function (c) { return c.start.seconds < 19.9 && c.end.seconds > 20.1; })[0];
  function posAt(c, t) {
    var p = param(c, "AE.ADBE Motion", "Position");
    if (!p.tv) return p.value;
    var v = p.keys[0].v; p.keys.forEach(function (k) { if (k.t <= c.inPoint.seconds + (t - c.start.seconds) + 1e-9) v = k.v; }); return v;
  }
  if (across) {
    var gpos = param(across, "AE.ADBE Motion", "Position");
    assert.ok(gpos.tv && gpos.keys.length >= 2, "hold keys at the cam's end");
    assert.strictEqual(gpos.interp[gpos.keys[0].t], 4, "hold interpolation");
  }
  var before = posAt(onAt(gclips, 10), 10), after = posAt(onAt(gclips, 30), 30);
  assert.ok(Math.abs(before[1] - (768 + 1152 / 2) / 1920) < 1e-6, "gameplay in the lower slot with cam: " + before);
  assert.ok(Math.abs(after[1] - 0.5) < 1e-6, "gameplay full screen without cam: " + after);

  // ---- Face Track on the facecam (has a Crop box from the layout now)
  tab("Face Track"); await sleep(50);
  face.sel = true;
  go();
  msg = await waitIdle();
  console.log("[Face Track] " + msg.replace(/\n/g, " | "));
  assert.ok(!isErr(), msg);
  var left = param(face, "AE.ADBE Crop", "Left");
  assert.ok(left.tv && left.keys.length === 3, "crop keys");
  assert.ok(Math.abs(left.keys[2].v - left.keys[0].v - 240 / 1920 * 100) < 1e-6, "crop moved with the face");
  var fp = param(face, "AE.ADBE Motion", "Position");
  assert.ok(fp.keys[2].v[0] < fp.keys[0].v[0], "position compensates");
  assert.strictEqual(fp.keys[0].t, 10, "keys on media time");

  // ---- Captions from an existing transcript, onto a .mogrt and a caption track
  var tsv = path.join(TMP, "t_words.tsv");
  fs.writeFileSync(tsv, "0.5\t0.9\t0.99\thello\n1.0\t1.4\t0.99\tthere,\n1.5\t2.0\t0.9\tthis\n2.1\t2.5\t0.9\tworks.\n");
  var mog = path.join(TMP, "style.mogrt"); fs.writeFileSync(mog, "x");
  tab("Captions"); await sleep(50);
  var page = doc.querySelector(".page.on");
  function setText(label, v) {
    var row = Array.prototype.filter.call(page.querySelectorAll(".row"), function (r) { return r.querySelector("label") && r.querySelector("label").textContent === label; })[0];
    var inp = row.querySelector("input, select"); inp.value = v;
  }
  setText("Existing _words.tsv", tsv);
  setText("Save .srt / transcript in", TMP);
  setText("Put captions on", "mogrt");
  setText("Template (.mogrt)", mog);
  go();
  msg = await waitIdle();
  console.log("[Captions/mogrt] " + msg.replace(/\n/g, " | "));
  assert.ok(!isErr(), msg);
  var mogClips = [].concat.apply([], seq.videoTracks.map(function (t) { return t.clips.filter(function (c) { return c.textParam; }); }));
  assert.ok(mogClips.length >= 1);
  assert.ok(JSON.parse(mogClips[0].textParam.value).textEditValue.indexOf("Hello") === 0, mogClips[0].textParam.value);
  setText("Put captions on", "captions");
  go();
  msg = await waitIdle();
  console.log("[Captions/track] " + msg.replace(/\n/g, " | "));
  assert.ok(!isErr(), msg);
  assert.ok(log.some(function (l) { return l[0] === "captionTrack"; }));
  console.log("PANEL SIMULATION PASSED");
  process.exit(0);
})().catch(function (e) { console.error("FAILED:", e && e.stack || e); process.exit(1); });
