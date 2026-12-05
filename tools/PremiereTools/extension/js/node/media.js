// Node side of the panel: finds helpers, runs processes, reads audio with ffmpeg.
// Runs inside the CEP panel (Node.js is enabled in CSXS/manifest.xml).
"use strict";

var fs = require("fs");
var os = require("os");
var path = require("path");
var cp = require("child_process");
var S = require("../core/switcher.js");

var LOCAL = process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local");
var TOOLS_DIR = path.join(LOCAL, "BennysVegasTools");
var ANALYSIS_RATE = 16000;

function exists(p) { try { return !!p && fs.existsSync(p); } catch (e) { return false; } }

function onPath(exe) {
  var dirs = (process.env.PATH || "").split(path.delimiter);
  for (var i = 0; i < dirs.length; i++) {
    var p = path.join(dirs[i].replace(/"/g, ""), exe);
    if (exists(p)) return p;
  }
  return null;
}

// ffmpeg ships with Auto Switch Multicam; fall back to one on PATH.
function findFfmpeg() {
  var c = [path.join(TOOLS_DIR, "AutoSwitchMulticam", "ffmpeg.exe"), path.join(TOOLS_DIR, "PremiereTools", "ffmpeg.exe")];
  for (var i = 0; i < c.length; i++) if (exists(c[i])) return c[i];
  return onPath(process.platform === "win32" ? "ffmpeg.exe" : "ffmpeg");
}

function findFacetrack() {
  var p = path.join(TOOLS_DIR, "FaceTrack", "facetrack.exe");
  return exists(p) ? p : null;
}

// Python for Auto Captions: user setting, then the py launcher, then python on PATH.
function findPython(userPath) {
  if (userPath && exists(userPath)) return { exe: userPath, prefix: [] };
  var py = onPath("py.exe");
  if (py) return { exe: py, prefix: ["-3"] };
  var p = onPath(process.platform === "win32" ? "python.exe" : "python3");
  if (p && p.toLowerCase().indexOf("windowsapps") < 0) return { exe: p, prefix: [] };
  return null;
}

// Runs a process, calls onLine for every stdout/stderr line. Resolves {code, tail}.
// Returns a handle with .promise and .cancel().
function run(exe, args, onLine, opts) {
  opts = opts || {};
  var child = cp.spawn(exe, args, { windowsHide: true, cwd: opts.cwd });
  var tail = [];
  function feed(stream) {
    var buf = "";
    stream.setEncoding("utf8");
    stream.on("data", function (d) {
      buf += d;
      var lines = buf.split(/\r?\n/);
      buf = lines.pop();
      lines.forEach(function (l) {
        tail.push(l); if (tail.length > 30) tail.shift();
        if (onLine) onLine(l);
      });
    });
    stream.on("end", function () { if (buf) { tail.push(buf); if (onLine) onLine(buf); } });
  }
  feed(child.stdout); feed(child.stderr);
  var promise = new Promise(function (resolve, reject) {
    child.on("error", reject);
    child.on("close", function (code) { resolve({ code: code, tail: tail.join("\n") }); });
  });
  return { promise: promise, cancel: function () { try { child.kill(); } catch (e) { /* gone */ } } };
}

// Video size via ffmpeg's banner (used when Premiere's metadata doesn't say).
function probeVideoSize(ffmpeg, file) {
  return new Promise(function (resolve) {
    if (!ffmpeg) return resolve(null);
    var h = run(ffmpeg, ["-hide_banner", "-i", file], null);
    h.promise.then(function (r) {
      var m = /Stream #.*Video:.*?(\d{2,5})x(\d{2,5})/.exec(r.tail);
      var rot = /rotate\s*:\s*(-?\d+)|rotation of (-?[\d.]+)/.exec(r.tail);
      if (!m) return resolve(null);
      var w = +m[1], hh = +m[2];
      var deg = rot ? Math.abs(parseFloat(rot[1] || rot[2])) : 0;
      if (Math.round(deg) % 180 === 90) { var t = w; w = hh; hh = t; }
      resolve({ w: w, h: hh });
    }, function () { resolve(null); });
  });
}

// Decodes one clip piece to 16 kHz mono and feeds it into a BinFeeder.
//   piece: {path, mediaStart, duration, timelineStart (s, relative to the range)}
function readPiece(ffmpeg, piece, sink, cancelToken) {
  var args = ["-nostdin", "-v", "error", "-ss", piece.mediaStart.toFixed(3), "-t", piece.duration.toFixed(3),
    "-i", piece.path, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", String(ANALYSIS_RATE), "-f", "s16le", "-"];
  return new Promise(function (resolve, reject) {
    var child = cp.spawn(ffmpeg, args, { windowsHide: true });
    if (cancelToken) cancelToken.onCancel = function () { try { child.kill(); } catch (e) { /* gone */ } };
    var err = "";
    var carry = null;
    child.stderr.on("data", function (d) { if (err.length < 600) err += d; });
    child.stdout.on("data", function (chunk) {
      if (carry) { chunk = Buffer.concat([carry, chunk]); carry = null; }
      var usable = chunk.length - (chunk.length % 2);
      sink(chunk, usable);
      if (usable < chunk.length) carry = chunk.slice(usable);
    });
    child.on("error", reject);
    child.on("close", function (code) {
      if (cancelToken && cancelToken.cancelled) return reject(new Error("Cancelled."));
      if (code !== 0) return reject(new Error("ffmpeg couldn't read " + path.basename(piece.path) + ": " + err.trim()));
      resolve();
    });
  });
}

// Audio clips -> pieces that overlap [rangeStart, rangeEnd) (sequence seconds).
//   clips: [{path, start, end, inPoint, speed, disabled}]
function planPieces(clips, rangeStart, rangeEnd) {
  var pieces = [], problems = [];
  clips.forEach(function (c) {
    if (c.disabled) return;
    var a = Math.max(c.start, rangeStart), b = Math.min(c.end, rangeEnd);
    if (b - a <= 0.001) return;
    if (!c.path || !exists(c.path)) { problems.push("missing media for \"" + c.name + "\""); return; }
    if (Math.abs((c.speed || 1) - 1) > 0.001) problems.push("\"" + c.name + "\" has a speed change (read at 100%)");
    pieces.push({ path: c.path, mediaStart: c.inPoint + (a - c.start), duration: b - a, timelineStart: a - rangeStart });
  });
  return { pieces: pieces, problems: problems };
}

// Loudness per window (dB) for one audio track's clips.
function trackLevels(ffmpeg, clips, rangeStart, rangeEnd, win, cancelToken) {
  var n = Math.max(1, Math.floor((rangeEnd - rangeStart) / win));
  var bins = new S.LevelBins(n, win);
  var plan = planPieces(clips, rangeStart, rangeEnd);
  var chain = Promise.resolve();
  plan.pieces.forEach(function (p) {
    chain = chain.then(function () {
      var feeder = new S.BinFeeder(bins, p.timelineStart, ANALYSIS_RATE);
      return readPiece(ffmpeg, p, function (buf, len) { feeder.addInt16(buf, 0, len); }, cancelToken);
    });
  });
  return chain.then(function () { return { db: bins.toDb(), problems: plan.problems, pieces: plan.pieces.length }; });
}

// Mixes the clips of one or more tracks into a 16 kHz mono WAV for transcription.
function renderMixWav(ffmpeg, clipLists, rangeStart, rangeEnd, outPath, cancelToken, onProgress) {
  var total = Math.max(0, rangeEnd - rangeStart);
  var nSamples = Math.ceil(total * ANALYSIS_RATE);
  var mix = new Float32Array(nSamples);
  var all = [], problems = [];
  clipLists.forEach(function (clips) {
    var p = planPieces(clips, rangeStart, rangeEnd);
    all = all.concat(p.pieces); problems = problems.concat(p.problems);
  });
  var done = 0;
  var chain = Promise.resolve();
  all.forEach(function (p) {
    chain = chain.then(function () {
      var pos = Math.round(p.timelineStart * ANALYSIS_RATE);
      return readPiece(ffmpeg, p, function (buf, len) {
        for (var i = 0; i < len; i += 2, pos++) if (pos >= 0 && pos < nSamples) mix[pos] += buf.readInt16LE(i) / 32768;
      }, cancelToken).then(function () { done++; if (onProgress) onProgress(done / all.length); });
    });
  });
  return chain.then(function () {
    var peak = 0;
    for (var i = 0; i < nSamples; i++) peak = Math.max(peak, Math.abs(mix[i]));
    var g = peak > 1 ? 1 / peak : 1;
    var data = Buffer.alloc(nSamples * 2);
    for (i = 0; i < nSamples; i++) data.writeInt16LE(Math.max(-32768, Math.min(32767, Math.round(mix[i] * g * 32767))), i * 2);
    var h = Buffer.alloc(44);
    h.write("RIFF", 0); h.writeUInt32LE(36 + data.length, 4); h.write("WAVE", 8);
    h.write("fmt ", 12); h.writeUInt32LE(16, 16); h.writeUInt16LE(1, 20); h.writeUInt16LE(1, 22);
    h.writeUInt32LE(ANALYSIS_RATE, 24); h.writeUInt32LE(ANALYSIS_RATE * 2, 28); h.writeUInt16LE(2, 32); h.writeUInt16LE(16, 34);
    h.write("data", 36); h.writeUInt32LE(data.length, 40);
    fs.writeFileSync(outPath, Buffer.concat([h, data]));
    return { pieces: all.length, problems: problems };
  });
}

// Settings live in %APPDATA%\BennysVegasTools\Premiere\<tool>.json (never in the install folder).
function settingsPath(tool) {
  var base = process.env.APPDATA || path.join(os.homedir(), "AppData", "Roaming");
  return path.join(base, "BennysVegasTools", "Premiere", tool + ".json");
}
function loadSettings(tool, defaults) {
  var out = {};
  for (var k in defaults) out[k] = defaults[k];
  try {
    var saved = JSON.parse(fs.readFileSync(settingsPath(tool), "utf8"));
    for (k in saved) if (k in defaults) out[k] = saved[k];
  } catch (e) { /* first run */ }
  return out;
}
function saveSettings(tool, values) {
  try {
    fs.mkdirSync(path.dirname(settingsPath(tool)), { recursive: true });
    fs.writeFileSync(settingsPath(tool), JSON.stringify(values, null, 2));
  } catch (e) { /* not fatal */ }
}

function tempFile(name) {
  var dir = path.join(os.tmpdir(), "BennysPremiereTools");
  fs.mkdirSync(dir, { recursive: true });
  return path.join(dir, Date.now().toString(36) + "_" + name);
}

module.exports = {
  TOOLS_DIR: TOOLS_DIR, ANALYSIS_RATE: ANALYSIS_RATE,
  exists: exists, findFfmpeg: findFfmpeg, findFacetrack: findFacetrack, findPython: findPython,
  run: run, probeVideoSize: probeVideoSize, trackLevels: trackLevels, renderMixWav: renderMixWav,
  planPieces: planPieces, loadSettings: loadSettings, saveSettings: saveSettings, tempFile: tempFile
};
