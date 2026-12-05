// Benny's Tools for Premiere Pro - panel logic.
// Four tabs, each a Premiere version of one of benpaq's VEGAS tools:
//   Face Track 9x16, Facecam Layout, Auto Switch Multicam, Auto Captions.
// Analysis runs here (Node + the shared logic in js/core); timeline edits go
// through jsx/host.jsx (ExtendScript), which Premiere loads with the panel.
/* global window, document, require */
"use strict";

// ---------------------------------------------------------------- bootstrapping

function extensionRoot() {
  var p = "";
  try { p = window.__adobe_cep__.getSystemPath("extension"); } catch (e) { /* not in CEP */ }
  if (!p) p = decodeURIComponent(window.location.pathname).replace(/\/[^/]*$/, "");
  p = decodeURI(p).replace(/^file:\/{2,3}/, "");
  if (/^\/[A-Za-z]:/.test(p)) p = p.substring(1);  // "/C:/..." -> "C:/..."
  return p;
}

var ROOT = extensionRoot();
var path = require("path");
var fs = require("fs");
var M = require(path.join(ROOT, "js", "node", "media.js"));
var C = require(path.join(ROOT, "js", "core", "captions.js"));
var S = require(path.join(ROOT, "js", "core", "switcher.js"));
var F = require(path.join(ROOT, "js", "core", "framing.js"));

// Calls a BVT.* function in host.jsx. Resolves with the parsed result or rejects with its error.
function host(fn, arg) {
  var lit = JSON.stringify(arg === undefined ? {} : arg).replace(/\u2028/g, "\\u2028").replace(/\u2029/g, "\\u2029");
  return new Promise(function (resolve, reject) {
    window.__adobe_cep__.evalScript("BVT." + fn + "(" + lit + ")", function (res) {
      var out;
      try { out = JSON.parse(res); } catch (e) {
        return reject(new Error("Premiere scripting error in " + fn + ": " + res));
      }
      if (!out.ok) return reject(new Error(out.error + (out.line ? " (host.jsx line " + out.line + ")" : "")));
      resolve(out);
    });
  });
}

// ---------------------------------------------------------------- UI helpers

var ui = {
  busy: false,
  cancelFn: null,
  status: function (text, isError) {
    var el = document.getElementById("status");
    el.textContent = text;
    el.className = isError ? "error" : "";
  },
  progress: function (f) {
    document.getElementById("bar").style.width = (f === null || f === undefined ? 0 : Math.round(Math.max(0, Math.min(1, f)) * 100)) + "%";
  },
  setBusy: function (b, cancelFn) {
    ui.busy = b;
    ui.cancelFn = b ? cancelFn || null : null;
    document.getElementById("cancel").disabled = !(b && cancelFn);
    Array.prototype.forEach.call(document.querySelectorAll("button.go"), function (x) { x.disabled = b; });
    if (!b) ui.progress(0);
  }
};

function el(tag, attrs, children) {
  var e = document.createElement(tag);
  if (attrs) for (var k in attrs) {
    if (k === "text") e.textContent = attrs[k];
    else if (k === "html") e.innerHTML = attrs[k];
    else if (k.indexOf("on") === 0) e.addEventListener(k.substring(2), attrs[k]);
    else e.setAttribute(k, attrs[k]);
  }
  (children || []).forEach(function (c) { if (c) e.appendChild(typeof c === "string" ? document.createTextNode(c) : c); });
  return e;
}

// A small form builder: fields keep their value in `values` and persist per tool.
function Form(tool, defaults, container) {
  this.tool = tool;
  this.values = M.loadSettings(tool, defaults);
  this.container = container;
  this.inputs = {};
}
Form.prototype.save = function () { M.saveSettings(this.tool, this.values); };
Form.prototype.read = function () {
  for (var k in this.inputs) {
    var inp = this.inputs[k];
    if (inp.type === "checkbox") this.values[k] = inp.checked;
    else if (inp.type === "number") { var v = parseFloat(inp.value); if (isFinite(v)) this.values[k] = v; }
    else this.values[k] = inp.value;
  }
  this.save();
  return this.values;
};
Form.prototype.heading = function (text) { this.container.appendChild(el("h3", { text: text })); };
Form.prototype.help = function (text) { this.container.appendChild(el("p", { class: "help", text: text })); };
Form.prototype.number = function (key, label, min, max, step) {
  var inp = el("input", { type: "number", min: min, max: max, step: step || 1 });
  inp.value = this.values[key];
  this.inputs[key] = inp;
  var row = el("div", { class: "row" }, [el("label", { text: label }), inp]);
  this.container.appendChild(row);
  return row;
};
Form.prototype.check = function (key, label) {
  var inp = el("input", { type: "checkbox" });
  inp.checked = !!this.values[key];
  this.inputs[key] = inp;
  var row = el("label", { class: "check" }, [inp, label]);
  this.container.appendChild(row);
  return row;
};
Form.prototype.select = function (key, label, options) {
  var sel = el("select");
  this.inputs[key] = sel;
  this.setOptions(key, options);
  var row = el("div", { class: "row" }, [el("label", { text: label }), sel]);
  this.container.appendChild(row);
  return row;
};
Form.prototype.setOptions = function (key, options) {
  var sel = this.inputs[key], cur = this.values[key];
  sel.innerHTML = "";
  options.forEach(function (o) {
    var opt = Array.isArray(o) ? o : [o, o];
    sel.appendChild(el("option", { value: opt[0], text: opt[1] }));
  });
  sel.value = cur;
  if (sel.value !== String(cur) && options.length) {
    sel.selectedIndex = 0;
  }
};
Form.prototype.text = function (key, label, placeholder) {
  var inp = el("input", { type: "text", placeholder: placeholder || "" });
  inp.value = this.values[key] || "";
  this.inputs[key] = inp;
  var row = el("div", { class: "row wide" }, [el("label", { text: label }), inp]);
  this.container.appendChild(row);
  return row;
};
Form.prototype.area = function (key, placeholder) {
  var inp = el("textarea", { placeholder: placeholder || "" });
  inp.value = this.values[key] || "";
  this.inputs[key] = inp;
  this.container.appendChild(inp);
};
Form.prototype.file = function (key, label, filter, folder) {
  var form = this;
  var row = this.text(key, label);
  row.appendChild(el("button", {
    class: "small", text: "...", onclick: function () {
      var r = folder ? window.cep.fs.showOpenDialogEx(false, true, label, form.inputs[key].value || "")
        : window.cep.fs.showOpenDialogEx(false, false, label, form.inputs[key].value || "", filter || []);
      if (r && r.data && r.data.length) form.inputs[key].value = r.data[0];
    }
  }));
};
Form.prototype.go = function (label, fn) {
  var b = el("button", { class: "go", text: label, onclick: function () { runTool(fn); } });
  this.container.appendChild(b);
};

function runTool(fn) {
  if (ui.busy) return;
  ui.status("Working...");
  ui.setBusy(true);
  Promise.resolve().then(fn).then(function (msg) {
    ui.setBusy(false);
    if (msg) ui.status(msg);
  }, function (err) {
    ui.setBusy(false);
    ui.status((err && err.message) || String(err), true);
  });
}

document.getElementById("cancel").addEventListener("click", function () {
  if (ui.cancelFn) ui.cancelFn();
});

function fmtTime(s) {
  s = Math.max(0, Math.round(s));
  var h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), x = s % 60;
  return (h ? h + ":" + String(m).padStart(2, "0") : m) + ":" + String(x).padStart(2, "0");
}

function trackLabel(t, kind) { return (kind || "V") + (t.index + 1) + (t.name ? " - " + t.name : ""); }

function sourceSize(clip) {
  if (clip.media && clip.media.w > 0) return Promise.resolve(clip.media);
  return M.probeVideoSize(M.findFfmpeg(), clip.path);
}

// ================================================================ Face Track 9x16

function buildFaceTrack(page) {
  var f = new Form("FaceTrack", {
    deadzone: 50, react: 0.3, recenter: 100, minMove: 0.35, maxMove: 1.2, sampleFps: 8
  }, page);
  f.help("Select one clip that already shows your 9:16 framing (a vertical sequence with the clip scaled up, " +
    "or a Crop box). The framing size stays; only its position follows your face, holding still until you clearly move.");
  f.number("deadzone", "Deadzone (% of the window)", 10, 90, 5);
  f.number("react", "Wait before moving (s)", 0, 3, 0.05);
  f.number("recenter", "Recenter amount (%)", 10, 100, 5);
  f.number("minMove", "Shortest move (s)", 0.1, 3, 0.05);
  f.number("maxMove", "Longest move (s)", 0.2, 5, 0.1);
  f.number("sampleFps", "Face checks per second", 2, 30, 1);
  f.go("Track face", function () { return runFaceTrack(f.read()); });
}

function runFaceTrack(s) {
  var helper = M.findFacetrack();
  if (!helper) throw new Error("Face tracking helper not found. Expected:\n" + path.join(M.TOOLS_DIR, "FaceTrack", "facetrack.exe") + "\n\nRe-run the Benny's VEGAS Tools installer.");
  var seq, sel, clip, src, motion, win, base;
  return host("getSequence", { video: true, selectedOnly: true, noAudioClips: true }).then(function (r) {
    seq = r.seq;
    sel = [];
    seq.video.forEach(function (t) { t.clips.forEach(function (c) { sel.push({ track: t.index, clip: c }); }); });
    if (sel.length !== 1) throw new Error("Select exactly one video clip first (the one with your 9:16 framing). Selected: " + sel.length + ".");
    clip = sel[0].clip;
    if (!clip.path || !M.exists(clip.path)) throw new Error("Can't find the media file for \"" + clip.name + "\".");
    motion = clip.motion;
    if (!motion) throw new Error("\"" + clip.name + "\" has no Motion settings.");
    if (Math.abs(motion.rotation || 0) > 0.01) throw new Error("The clip is rotated. Set Motion > Rotation to 0 and try again.");
    if (motion.uniform === false && Math.abs((motion.scaleWidth || 100) - 100) > 0.01) throw new Error("Turn on Motion > Uniform Scale and try again.");
    return sourceSize(clip);
  }).then(function (size) {
    if (!size) throw new Error("Couldn't read the video size of \"" + clip.name + "\".");
    src = size;
    var seqSize = { w: seq.w, h: seq.h };
    var cur = F.currentWindow(src, seqSize, motion, clip.crop);
    win = cur.box;
    if (win.w >= src.w - 1 && win.h >= src.h - 1)
      throw new Error("The clip shows its whole frame, so there is nothing to move.\nScale it up in a vertical sequence (or add a Crop box) to set your 9:16 framing, then run this again.");
    base = { win: win, scale: motion.scale, position: motion.position, crop: cur.fromCrop ? clip.crop : null };

    var winW = Math.min(win.w, src.w), winH = Math.min(win.h, src.h);
    var icx = win.x + win.w / 2, icy = win.y + win.h / 2;
    var args = ["--input", clip.path, "--out", M.tempFile("facetrack.json"),
      "--start", clip.inPoint.toFixed(4), "--end", clip.outPoint.toFixed(4),
      "--frame-w", String(src.w), "--frame-h", String(src.h),
      "--win-w", winW.toFixed(2), "--win-h", winH.toFixed(2),
      "--init-cx", icx.toFixed(2), "--init-cy", icy.toFixed(2),
      "--sample-fps", String(s.sampleFps), "--deadzone", String(s.deadzone / 100), "--react", String(s.react),
      "--recenter", String(s.recenter / 100), "--min-move", String(s.minMove), "--max-move", String(s.maxMove)];
    var kfs = [], summary = "", error = null;
    ui.status("Finding your face in \"" + clip.name + "\"...");
    var h = M.run(helper, args, function (line) {
      if (line.indexOf("PROGRESS ") === 0) ui.progress(parseFloat(line.substring(9)));
      else if (line.indexOf("KF ") === 0) {
        var p = line.split(" ");
        kfs.push({ t: +p[1], cx: +p[2], cy: +p[3], type: p[4] });
      } else if (line.indexOf("DONE ") === 0) summary = line.substring(5);
      else if (line.indexOf("ERROR ") === 0) error = line.substring(6);
    });
    ui.setBusy(true, function () { h.cancel(); });
    return h.promise.then(function (r) {
      if (error || r.code !== 0) throw new Error("Face tracking failed:\n" + (error || r.tail));
      if (!kfs.length) throw new Error("The helper returned no keyframes.");
      return { kfs: kfs, summary: summary };
    });
  }).then(function (res) {
    ui.setBusy(true);
    ui.status("Writing keyframes...");
    var speed = clip.speed || 1;
    var keys = [];
    res.kfs.forEach(function (k) {
      var t = clip.start + (k.t - clip.inPoint) / speed;   // media time -> sequence time
      if (t > clip.end + 1e-6) return;
      t = Math.max(clip.start, t);
      var fr = F.trackedFraming(src, { w: seq.w, h: seq.h }, base, [k.cx, k.cy]);
      keys.push({ t: t, position: fr.position, crop: fr.crop, interp: k.type === "smooth" ? "bezier" : "hold" });
    });
    return host("applyFraming", { track: sel[0].track, clip: clip.index, keys: keys, interp: "hold", forceKey: true }).then(function () {
      return res.summary + "\nWrote " + keys.length + " keyframes on \"" + clip.name + "\". To go back, use Edit > Undo (one step per setting) or delete the keyframes.";
    });
  });
}

// ================================================================ Facecam Layout

var LAYOUTS = [["stack", "Vertical stack (9:16)"], ["split", "Side split (16:9)"], ["corner", "Corner cam (16:9)"]];
var POSITIONS = {
  corner: [["0", "Top left"], ["1", "Top right"], ["2", "Bottom left"], ["3", "Bottom right"]],
  split: [["0", "Cam on the left"], ["1", "Cam on the right"]],
  stack: [["0", "Cam on top"], ["1", "Cam at the bottom"]]
};

function buildLayout(page) {
  var f = new Form("FacecamLayout", {
    camTrack: "", gameTracks: "", layout: "stack", position: "0", cornerSize: 28, splitSize: 35, stackSize: 40,
    shape: "0", margin: 30, fill: "fill", keepZoom: true, camZoom: 100, setSize: true
  }, page);
  f.help("Put the facecam on its own video track above the gameplay. Wherever the facecam track has no clip, " +
    "the gameplay goes full screen. Re-running rebuilds the layout.");
  var camRow = f.select("camTrack", "Facecam track", []);
  page.appendChild(el("h3", { text: "Gameplay / other angles" }));
  var gameBox = el("div");
  page.appendChild(gameBox);
  var refresh = el("button", { class: "small", text: "Refresh tracks" });
  page.appendChild(el("div", { class: "row buttons" }, [refresh]));
  f.heading("Layout");
  f.select("layout", "Layout", LAYOUTS);
  f.select("position", "Cam position", POSITIONS[f.values.layout] || POSITIONS.stack);
  f.number("cornerSize", "Corner cam width (% of frame)", 10, 70);
  f.number("splitSize", "Cam column width (%)", 10, 70);
  f.number("stackSize", "Cam height (%)", 10, 70);
  f.select("shape", "Corner cam shape", F.SHAPES.map(function (s, i) { return [String(i), s]; }));
  f.number("margin", "Corner gap from edge (px)", 0, 400);
  f.select("fill", "Gameplay in its slot", [["fill", "Fill (crop the sides)"], ["fit", "Fit (show it all)"]]);
  f.check("keepZoom", "Keep my facecam zoom if I already framed it");
  f.number("camZoom", "Otherwise zoom the facecam in (%)", 100, 400, 10);
  f.check("setSize", "Set the sequence to 1080x1920 / 1920x1080");
  f.inputs.layout.addEventListener("change", function () {
    f.values.layout = f.inputs.layout.value;
    f.setOptions("position", POSITIONS[f.values.layout]);
  });

  var gameChecks = [];
  function load() {
    host("getSequence", { noAudioClips: true }).then(function (r) {
      var tracks = r.seq.video;
      f.setOptions("camTrack", [["", "(none: this video has no facecam)"]].concat(tracks.map(function (t) { return [String(t.index), trackLabel(t)]; })));
      if (f.values.camTrack === "" && tracks.length) {
        var guess = tracks.filter(function (t) { return /cam|face/i.test(t.name); })[0];
        if (guess) f.inputs.camTrack.value = String(guess.index);
      }
      var saved = String(f.values.gameTracks || "").split(",");
      gameBox.innerHTML = "";
      gameChecks = tracks.map(function (t) {
        var cb = el("input", { type: "checkbox" });
        cb.checked = saved.indexOf(String(t.index)) >= 0 || (!f.values.gameTracks && String(t.index) !== f.inputs.camTrack.value);
        cb.dataset.index = t.index;
        gameBox.appendChild(el("label", { class: "check" }, [cb, trackLabel(t)]));
        return cb;
      });
    }, function (e) { ui.status(e.message, true); });
  }
  refresh.addEventListener("click", load);
  page.addEventListener("bvt-show", load);
  f.go("Build layout", function () {
    var v = f.read();
    v.gameTracks = gameChecks.filter(function (c) { return c.checked; }).map(function (c) { return c.dataset.index; }).join(",");
    f.save();
    return runLayout(v);
  });
}

function runLayout(s) {
  var camTrack = s.camTrack === "" ? -1 : +s.camTrack;
  var gameTracks = String(s.gameTracks || "").split(",").filter(function (x) { return x !== ""; }).map(Number)
    .filter(function (x) { return x !== camTrack; });
  if (camTrack < 0 && gameTracks.length === 0) throw new Error("Pick a facecam track or at least one gameplay track.");
  var layout = { layout: s.layout, position: +s.position, shape: +s.shape, margin: +s.margin,
    size: s.layout === "corner" ? s.cornerSize : s.layout === "split" ? s.splitSize : s.stackSize };
  var vertical = s.layout === "stack";
  var notes = [];
  var chain = Promise.resolve();
  if (s.setSize) {
    var w = vertical ? 1080 : 1920, h = vertical ? 1920 : 1080;
    chain = host("setFrameSize", { w: w, h: h }).then(function (r) {
      if (r.changed) notes.push("Sequence frame size set to " + w + "x" + h + ".");
    });
  }
  var seq, plan, spans = [], changes = [], tol;
  return chain.then(function () {
    return host("getSequence", { video: true, noAudioClips: true });
  }).then(function (r) {
    seq = r.seq;
    var W = seq.w, H = seq.h;
    plan = F.makePlan(layout, W, H);
    tol = 0.5 / (seq.fps || 30);
    var jobs = [];
    var camClips = 0, gameClips = 0, skipped = 0, animatedGame = 0;
    if (camTrack >= 0) {
      var ct = seq.video[camTrack];
      if (!ct) throw new Error("The facecam track no longer exists. Press Refresh tracks.");
      ct.clips.forEach(function (c) { if (!c.disabled) spans.push([c.start, c.end]); });
      spans = F.mergeSpans(spans, tol);
      ct.clips.forEach(function (c) { jobs.push({ kind: "cam", track: camTrack, clip: c }); });
      var above = gameTracks.filter(function (g) { return g > camTrack; });
      if (above.length)
        notes.push("V" + (above[0] + 1) + " is above the facecam track, so it will cover the cam. Move the facecam to the top video track.");
    }
    changes = F.changePoints(spans);
    if (plan.touchGameplay) {
      gameTracks.forEach(function (g) {
        var gt = seq.video[g];
        if (!gt) return;
        gt.clips.forEach(function (c) {
          if (c.motion && c.motion.animated) animatedGame++;
          jobs.push({ kind: "game", track: g, clip: c });
        });
      });
    }
    if (animatedGame > 0 && !window.confirm(animatedGame + " gameplay clip(s) have Position/Scale animation. The layout replaces it with the slot framing.\n\nContinue?"))
      throw new Error("Cancelled. Nothing was changed" + (notes.length ? " except: " + notes.join(" ") : "."));

    var i = 0;
    function next() {
      if (i >= jobs.length) return Promise.resolve();
      var job = jobs[i++];
      ui.progress(i / jobs.length);
      ui.status("Framing " + job.kind + " clip " + i + " of " + jobs.length + "...");
      return frameClip(job, seq, plan, s, spans, changes, tol).then(function (done) {
        if (!done) skipped++;
        else if (job.kind === "cam") camClips++;
        else gameClips++;
        return next();
      });
    }
    return next().then(function () {
      var msg = "Layout done.\n";
      msg += camTrack >= 0 ? "Facecam: " + camClips + " clip(s) framed, showing for " + fmtTime(spans.reduce(function (a, x) { return a + x[1] - x[0]; }, 0)) + ".\n"
        : "No facecam: gameplay is full screen.\n";
      msg += plan.touchGameplay ? "Gameplay: " + gameClips + " clip(s) " + (s.fill === "fill" ? "cropped to fill" : "fitted") + " their slot.\n"
        : "Gameplay left as it was (full screen under the corner cam).\n";
      if (skipped) msg += skipped + " clip(s) skipped (no video size, or rotated).\n";
      notes.forEach(function (n) { msg += "\n" + n; });
      return msg + "\n\nTip: run Face Track on a facecam clip afterwards to keep the crop on your face.";
    });
  });
}

function frameClip(job, seq, plan, s, spans, changes, tol) {
  var c = job.clip;
  if (!c.motion || Math.abs(c.motion.rotation || 0) > 0.01 || c.isSequence) return Promise.resolve(false);
  var seqSize = { w: seq.w, h: seq.h };
  return sourceSize(c).then(function (src) {
    if (!src) return false;
    var cur = F.currentWindow(src, seqSize, c.motion, c.crop).box;
    // Keep only the part that is actually inside the source.
    var x0 = Math.max(0, cur.x), y0 = Math.max(0, cur.y);
    var x1 = Math.min(src.w, cur.x + cur.w), y1 = Math.min(src.h, cur.y + cur.h);
    var current = x1 > x0 && y1 > y0 ? F.box(x0, y0, x1 - x0, y1 - y0) : null;
    var keys = [], needCrop;
    if (job.kind === "cam") {
      var win = F.camWindow(src, current, plan.camSlot.w / plan.camSlot.h, s.keepZoom, s.camZoom);
      var pl = F.placeWindow(src, win, plan.camSlot, seqSize);
      keys.push({ t: c.start, scale: pl.scale, position: pl.position, crop: pl.crop });
      needCrop = true;
    } else {
      var fill = s.fill === "fill";
      var times = [c.start];
      changes.forEach(function (t) { if (t > c.start + tol && t < c.end - tol) times.push(t); });
      times.sort(function (a, b) { return a - b; });
      times.forEach(function (t) {
        var slot = F.camAt(spans, t + tol) ? plan.gameWithCam : plan.gameNoCam;
        var w = F.gameWindow(src, current, slot, fill);
        var p = F.placeWindow(src, w, slot, seqSize);
        var k = { t: t, scale: p.scale, position: p.position, interp: "hold" };
        if (fill || c.crop) k.crop = p.crop;
        keys.push(k);
      });
      needCrop = fill;
    }
    return host("applyFraming", { track: job.track, clip: c.index, keys: keys, interp: "hold", needCrop: needCrop }).then(function () { return true; });
  });
}

// ================================================================ Auto Switch Multicam

function buildSwitcher(page) {
  var d = S.BUILT_IN_PRESETS[0];
  var f = new Form("AutoSwitchMulticam", {
    preset: "Default", window: d.window, hysteresis: d.hysteresis, minHold: d.minHold, lead: d.lead,
    silenceFloor: d.silenceFloor, sustain: d.sustain, balance: true, splitSeconds: 1.0, range: "all",
    mapping: "", userPresets: []
  }, page);
  f.help("Stack your synced cameras on their own video tracks (V1, V2, ...). For each camera, pick the audio track " +
    "with that person's mic. The tool cuts the camera tracks at every switch and disables the clips that shouldn't show, " +
    "so you can re-enable or trim any cut by hand. Where people talk over each other, it goes split screen.");
  var camTable = el("table", { class: "cams" });
  page.appendChild(camTable);
  var refresh = el("button", { class: "small", text: "Refresh tracks" });
  page.appendChild(el("div", { class: "row buttons" }, [refresh]));

  f.heading("Tuning");
  var presetRow = f.select("preset", "Preset", []);
  var saveAs = el("button", { class: "small", text: "Save as" }), del = el("button", { class: "small", text: "Delete" });
  presetRow.appendChild(saveAs); presetRow.appendChild(del);
  f.number("window", "Analysis window (s)", 0.05, 2, 0.05);
  f.number("hysteresis", "Switch threshold (dB)", 0, 20, 0.5);
  f.number("minHold", "Min hold time (s)", 0.1, 10, 0.1);
  f.number("lead", "Pre-roll / lead (s)", 0, 2, 0.05);
  f.number("silenceFloor", "Silence floor (dBFS)", -90, -10, 1);
  f.number("sustain", "Click/keystroke guard (s)", 0, 2, 0.05);
  f.check("balance", "Balance mic levels (recommended)");
  f.number("splitSeconds", "Split screen on overlap (s, 0 = off)", 0, 10, 0.5);
  f.select("range", "Range", [["all", "Whole sequence"], ["inout", "Sequence In to Out"]]);

  function presets() { return S.BUILT_IN_PRESETS.concat(f.values.userPresets || []); }
  function fillPresets() { f.setOptions("preset", presets().map(function (p) { return [p.name, p.name + (p.builtIn ? "" : " (mine)")]; })); }
  fillPresets();
  f.inputs.preset.addEventListener("change", function () {
    var p = presets().filter(function (x) { return x.name === f.inputs.preset.value; })[0];
    if (!p) return;
    ["window", "hysteresis", "minHold", "lead", "silenceFloor", "sustain"].forEach(function (k) { f.inputs[k].value = p[k]; });
  });
  saveAs.addEventListener("click", function () {
    var name = window.prompt("Name for this preset:", "");
    if (!name) return;
    var v = f.read();
    var p = { name: name, window: v.window, hysteresis: v.hysteresis, minHold: v.minHold, lead: v.lead, silenceFloor: v.silenceFloor, sustain: v.sustain };
    f.values.userPresets = (f.values.userPresets || []).filter(function (x) { return x.name !== name; }).concat([p]);
    f.values.preset = name;
    fillPresets(); f.save();
  });
  del.addEventListener("click", function () {
    var name = f.inputs.preset.value;
    if (S.BUILT_IN_PRESETS.some(function (p) { return p.name === name; })) { ui.status("Built-in presets can't be deleted."); return; }
    f.values.userPresets = (f.values.userPresets || []).filter(function (x) { return x.name !== name; });
    f.values.preset = "Default";
    fillPresets(); f.save();
  });

  var rows = [];
  function load() {
    host("getSequence", { noAudioClips: true }).then(function (r) {
      var saved = {};
      String(f.values.mapping || "").split(";").forEach(function (pair) { var p = pair.split("="); if (p.length === 2) saved[p[0]] = p[1]; });
      camTable.innerHTML = "";
      camTable.appendChild(el("tr", {}, [el("td", { text: "Camera track" }), el("td", { text: "Mic (audio track)" })]));
      rows = r.seq.video.map(function (t) {
        var sel = el("select");
        sel.appendChild(el("option", { value: "", text: "(not a camera)" }));
        r.seq.audio.forEach(function (a) { sel.appendChild(el("option", { value: String(a.index), text: trackLabel(a, "A") })); });
        sel.value = saved[t.index] !== undefined ? saved[t.index] : (t.index < r.seq.audio.length ? String(t.index) : "");
        camTable.appendChild(el("tr", {}, [el("td", { text: trackLabel(t) }), el("td", {}, [sel])]));
        return { video: t.index, sel: sel };
      });
    }, function (e) { ui.status(e.message, true); });
  }
  refresh.addEventListener("click", load);
  page.addEventListener("bvt-show", load);

  f.go("Switch cameras", function () {
    var v = f.read();
    var map = rows.filter(function (r) { return r.sel.value !== ""; }).map(function (r) { return { video: r.video, audio: +r.sel.value }; });
    v.mapping = rows.map(function (r) { return r.video + "=" + r.sel.value; }).join(";");
    f.save();
    return runSwitcher(v, map);
  });
}

function runSwitcher(s, map) {
  if (map.length < 2) throw new Error("Pick a mic for at least two camera tracks.");
  var ffmpeg = M.findFfmpeg();
  if (!ffmpeg) throw new Error("ffmpeg wasn't found. It comes with Auto Switch Multicam in the Benny's VEGAS Tools installer:\n" + path.join(M.TOOLS_DIR, "AutoSwitchMulticam", "ffmpeg.exe"));
  var win = s.window;
  var seq, rs, re, dbByCam = {}, notes = [];
  var cancel = { cancelled: false, onCancel: null };
  ui.setBusy(true, function () { cancel.cancelled = true; if (cancel.onCancel) cancel.onCancel(); });

  return host("getSequence", {}).then(function (r) {
    seq = r.seq;
    // Range: where the camera clips are (like the VEGAS multicam track), optionally limited to In/Out.
    rs = Infinity; re = 0;
    map.forEach(function (m) { seq.video[m.video].clips.forEach(function (c) { rs = Math.min(rs, c.start); re = Math.max(re, c.end); }); });
    if (!isFinite(rs) || re <= rs) throw new Error("The camera tracks have no clips.");
    if (s.range === "inout") {
      if (!(seq.outPoint > seq.inPoint)) throw new Error("Set an In and Out point on the sequence, or pick Whole sequence.");
      rs = Math.max(rs, seq.inPoint); re = Math.min(re, seq.outPoint);
      if (re <= rs) throw new Error("The In/Out range doesn't overlap the camera clips.");
    }
    var i = 0;
    function next() {
      if (i >= map.length) return Promise.resolve();
      var m = map[i++];
      if (cancel.cancelled) throw new Error("Cancelled. Nothing was changed.");
      ui.status("Reading mic " + i + " of " + map.length + " (A" + (m.audio + 1) + ")...");
      ui.progress((i - 1) / map.length);
      return M.trackLevels(ffmpeg, seq.audio[m.audio].clips, rs, re, win, cancel).then(function (res) {
        if (!res.pieces) throw new Error("Audio track A" + (m.audio + 1) + " has no clips in the range.");
        res.problems.forEach(function (p) { notes.push("A" + (m.audio + 1) + ": " + p + "."); });
        dbByCam[i - 1] = res.db;
        return next();
      });
    }
    return next();
  }).then(function () {
    ui.setBusy(true);
    ui.status("Deciding cuts...");
    var balanced = S.balanceAndSmooth(dbByCam, win, s.silenceFloor);
    var levels = s.balance ? balanced : dbByCam;
    var floor = s.balance ? S.SILENT_LEVEL + 1 : s.silenceFloor;
    var n = Infinity;
    Object.keys(dbByCam).forEach(function (k) { n = Math.min(n, dbByCam[k].length); });
    var total = n * win;
    var switches = S.decideSwitches(levels, win, s.hysteresis, s.minHold, floor, s.lead, s.sustain);
    var splits = s.splitSeconds > 0 ? S.findOverlaps(balanced, win, s.splitSeconds, s.lead, total) : [];
    var pieces = S.planPieces(switches, splits, total);
    // Make the last piece run to the end of the range (analysis stops at a whole window).
    if (pieces.length) pieces[pieces.length - 1].end = re - rs;
    var fps = seq.fps || 30;
    function snap(t) { return Math.round(t * fps) / fps; }
    var cuts = [];
    pieces.forEach(function (p, idx) { if (idx > 0) cuts.push(snap(rs + p.start)); });
    if (rs > 0.0001) cuts.push(snap(rs));
    if (re < seq.end - 0.0001) cuts.push(snap(re));
    ui.status("Cutting " + map.length + " camera tracks at " + cuts.length + " points...");
    return host("razor", { tracks: map.map(function (m) { return m.video; }), times: cuts }).then(function () {
      return { switches: switches, splits: splits, pieces: pieces };
    });
  }).then(function (plan) {
    return host("getSequence", { video: true, noAudioClips: true }).then(function (r) {
      var seq2 = r.seq;
      var changes = [], framing = [];
      function pieceAt(t) {
        for (var i = 0; i < plan.pieces.length; i++) if (t >= plan.pieces[i].start && t < plan.pieces[i].end) return plan.pieces[i];
        return plan.pieces[plan.pieces.length - 1];
      }
      map.forEach(function (m, cam) {
        seq2.video[m.video].clips.forEach(function (c) {
          var mid = (c.start + c.end) / 2;
          if (mid < rs || mid > re) return;
          var p = pieceAt(mid - rs);
          var on = p.cams.indexOf(cam) >= 0;
          changes.push({ track: m.video, clip: c.index, disabled: !on });
          if (on && p.split) framing.push({ track: m.video, clip: c, slot: p.cams.indexOf(cam), k: p.cams.length });
        });
      });
      ui.status("Switching " + changes.length + " clips...");
      return host("setEnabled", { changes: changes }).then(function (res) {
        if (res.audioRestored) notes.push("Re-enabled " + res.audioRestored + " linked audio clip(s) so every mic keeps playing.");
        var i = 0;
        function next() {
          if (i >= framing.length) return Promise.resolve();
          var job = framing[i++];
          ui.status("Framing split screen " + i + " of " + framing.length + "...");
          return sourceSize(job.clip).then(function (src) {
            if (!src) return next();
            var slot = S.splitSlots(job.k, seq2.w, seq2.h)[job.slot];
            var pl = F.placeWindow(src, F.splitWindow(src, slot), slot, { w: seq2.w, h: seq2.h });
            return host("applyFraming", { track: job.track, clip: job.clip.index, keys: [{ t: job.clip.start, scale: pl.scale, position: pl.position, crop: pl.crop }], needCrop: true }).then(next);
          });
        }
        return next();
      }).then(function () {
        var nSplit = plan.splits.length;
        return "Done. " + plan.switches.length + " camera switches over " + fmtTime(re - rs) + ".\n" +
          "Split screens: " + nSplit + (nSplit ? " (where people talked over each other)" : "") + ".\n" +
          "Disabled clips are the cameras that are not showing; re-enable one (Shift+E) to change a cut." +
          (notes.length ? "\n\n" + notes.join("\n") : "");
      });
    });
  });
}

// ================================================================ Auto Captions

var LANGS = ["Auto-detect", "English (en)", "Spanish (es)", "French (fr)", "German (de)", "Italian (it)", "Portuguese (pt)",
  "Dutch (nl)", "Polish (pl)", "Russian (ru)", "Ukrainian (uk)", "Turkish (tr)", "Arabic (ar)", "Hindi (hi)",
  "Japanese (ja)", "Korean (ko)", "Chinese (zh)"];

function buildCaptions(page) {
  var f = new Form("AutoCaptions", {
    source: "mix", range: "all", language: "Auto-detect", model: "small", device: "auto", prompt: "", python: "", transcript: "",
    maxChars: 42, maxLines: 2, maxDuration: 6, minDuration: 1, pauseSplit: 0.7, holdAfter: 0.3,
    dropFillers: false, allCaps: false, autoCapitalize: true,
    timeShift: 0, maxCps: 0, minConfidence: 0, findReplace: "",
    output: "captions", mogrt: "", mogrtParam: "", mogrtTrack: 0, outputDir: ""
  }, page);
  f.help("Transcribes locally with Whisper (needs Python 3 once; it offers to install faster-whisper). " +
    "Captions go on a Premiere caption track, or onto your own styled Motion Graphics template.");
  f.heading("Source");
  f.select("source", "Audio", [["mix", "All unmuted audio tracks"]]);
  f.select("range", "Range", [["all", "Whole sequence"], ["inout", "Sequence In to Out"]]);
  f.select("language", "Language", LANGS);
  f.select("model", "Model", ["tiny", "base", "small", "medium", "large-v3", "turbo"]);
  f.select("device", "Device", [["auto", "auto"], ["cpu", "cpu"], ["cuda", "cuda (NVIDIA GPU)"]]);
  f.text("prompt", "Names / jargon", "Claude, VEGAS Pro, multicam");
  f.file("python", "Python (blank = auto)", ["exe"]);
  f.file("transcript", "Existing _words.tsv", ["tsv"]);
  f.help("Point \"Existing _words.tsv\" at a transcript from an earlier run to rebuild captions instantly without transcribing again.");

  f.heading("Captions");
  f.number("maxChars", "Max characters per line", 10, 80);
  f.number("maxLines", "Max lines", 1, 4);
  f.number("maxDuration", "Longest caption (s)", 1, 15, 0.5);
  f.number("minDuration", "Shortest caption (s)", 0.2, 5, 0.1);
  f.number("pauseSplit", "Pause that starts a new caption (s)", 0.1, 3, 0.1);
  f.number("holdAfter", "Hold after speech (s)", 0, 2, 0.05);
  f.check("dropFillers", "Drop filler words (um, uh, hmm...)");
  f.check("allCaps", "ALL CAPS");
  f.check("autoCapitalize", "Capitalize the first letter of each caption");

  f.heading("Advanced");
  f.number("timeShift", "Time shift (s, + later)", -5, 5, 0.05);
  f.number("maxCps", "Max reading speed (chars/s, 0 = off)", 0, 40, 1);
  f.number("minConfidence", "Min word confidence (0-1)", 0, 1, 0.05);
  page.appendChild(el("p", { class: "help", text: "Find & replace, one per line:  chatgpt=>ChatGPT" }));
  f.area("findReplace", "old=>new");

  f.heading("Output");
  f.select("output", "Put captions on", [["captions", "A Premiere caption track"], ["mogrt", "Motion Graphics template clips"], ["none", "Nothing (just save the .srt)"]]);
  f.file("mogrt", "Template (.mogrt)", ["mogrt"]);
  f.text("mogrtParam", "Text field name (blank = auto)");
  f.number("mogrtTrack", "Template track (V number)", 1, 99);
  f.file("outputDir", "Save .srt / transcript in", null, true);
  f.help("For a styled look: style one text graphic, right-click it > Export As Motion Graphics Template, and pick that .mogrt here. " +
    "With a caption track, style it once in the Essential Graphics panel (Track Style) and every caption follows.");

  function load() {
    host("getSequence", { noAudioClips: true }).then(function (r) {
      f.setOptions("source", [["mix", "All unmuted audio tracks"]].concat(r.seq.audio.map(function (a) { return [String(a.index), trackLabel(a, "A")]; })));
      if (!f.values.mogrtTrack) f.inputs.mogrtTrack.value = r.seq.video.length + 1;
    }, function (e) { ui.status(e.message, true); });
  }
  page.addEventListener("bvt-show", load);
  f.go("Generate captions", function () { return runCaptions(f.read()); });
}

function runCaptions(s) {
  var seq, rs, re, words, langCode = C.parseLanguageCode(s.language), sourceName = "mix";
  var cancel = { cancelled: false, onCancel: null };
  var outDir, base, tsvOut;
  return host("getSequence", {}).then(function (r) {
    seq = r.seq;
    rs = 0; re = seq.end;
    if (s.range === "inout") {
      if (!(seq.outPoint > seq.inPoint)) throw new Error("Set an In and Out point on the sequence, or pick Whole sequence.");
      rs = seq.inPoint; re = seq.outPoint;
    }
    if (re <= rs) throw new Error("The sequence is empty.");
    var tracks = s.source === "mix" ? seq.audio.filter(function (a) { return !a.muted; }) : [seq.audio[+s.source]].filter(Boolean);
    if (!tracks.length) throw new Error("No audio track to transcribe.");
    if (s.source !== "mix") sourceName = tracks[0].name || "A" + (tracks[0].index + 1);
    outDir = s.outputDir || path.join(require("os").homedir(), "Documents", "Benny's Captions");
    fs.mkdirSync(outDir, { recursive: true });
    base = (seq.name + "_" + sourceName).replace(/[\\/:*?"<>|]/g, "_");
    tsvOut = path.join(outDir, base + "_words.tsv");

    if (s.transcript) {
      if (!M.exists(s.transcript)) throw new Error("Transcript not found: " + s.transcript);
      words = C.parseWordsTsv(fs.readFileSync(s.transcript, "utf8"));
      return null;
    }
    var ffmpeg = M.findFfmpeg();
    if (!ffmpeg) throw new Error("ffmpeg wasn't found. It comes with Auto Switch Multicam in the Benny's VEGAS Tools installer.");
    var py = M.findPython(s.python);
    if (!py) throw new Error("Python 3 wasn't found. Install it from python.org with \"Add python.exe to PATH\" ticked, or set its path in Source.");
    var script = path.join(ROOT, "helper", "transcribe_words.py");
    if (!M.exists(script)) throw new Error("The transcription helper is missing:\n" + script + "\n\nRe-run the Benny's VEGAS Tools installer.");
    var wav = M.tempFile("captions.wav");
    ui.setBusy(true, function () { cancel.cancelled = true; if (cancel.onCancel) cancel.onCancel(); });
    ui.status("Reading audio...");
    return M.renderMixWav(ffmpeg, tracks.map(function (t) { return t.clips; }), rs, re, wav, cancel, function (f) { ui.progress(f * 0.1); })
      .then(function () {
        ui.status("Checking for faster-whisper...");
        return M.run(py.exe, py.prefix.concat([script, "--check"]), null).promise;
      }).then(function (r) {
        if (r.code === 0) return null;
        if (!window.confirm("The transcription engine (faster-whisper) isn't installed yet.\n\nInstall it now? This runs:\n    python -m pip install faster-whisper\n\nIt downloads roughly 100 MB, once."))
          throw new Error("faster-whisper is required. Install it with:\n    python -m pip install faster-whisper");
        ui.status("Installing faster-whisper (a few minutes)...");
        var h = M.run(py.exe, py.prefix.concat(["-m", "pip", "install", "--upgrade", "faster-whisper"]), function (l) { ui.status("Installing faster-whisper...\n" + l.slice(0, 120)); });
        ui.setBusy(true, function () { h.cancel(); });
        return h.promise.then(function (r2) {
          if (r2.code !== 0) throw new Error("Installing faster-whisper failed:\n" + r2.tail);
        });
      }).then(function () {
        var args = py.prefix.concat([script, "--audio", wav, "--out", tsvOut, "--model", s.model, "--language", langCode, "--device", s.device]);
        if (s.prompt && s.prompt.trim()) {
          var pf = M.tempFile("prompt.txt");
          fs.writeFileSync(pf, s.prompt, "utf8");
          args.push("--prompt-file", pf);
        }
        var err = null;
        ui.status("Starting transcription...");
        var h = M.run(py.exe, args, function (line) {
          if (line.indexOf("PROGRESS ") === 0) { ui.progress(0.1 + 0.9 * parseInt(line.substring(9), 10) / 100); ui.status("Transcribing..."); }
          else if (line.indexOf("STATUS ") === 0) ui.status(line.substring(7));
          else if (line.indexOf("LANGUAGE ") === 0) { var code = line.substring(9).split(" ")[0]; if (langCode === "auto" && code) langCode = code; }
          else if (line.indexOf("ERROR ") === 0) err = line.substring(6);
        });
        ui.setBusy(true, function () { h.cancel(); });
        return h.promise.then(function (r) {
          try { fs.unlinkSync(wav); } catch (e) { /* temp */ }
          if (r.code !== 0) throw new Error("Transcription failed" + (err ? ": " + err : "") + "\n\n" + r.tail.split("\n").slice(-8).join("\n"));
          words = C.parseWordsTsv(fs.readFileSync(tsvOut, "utf8"));
        });
      });
  }).then(function () {
    ui.setBusy(true);
    if (!words || !words.length) throw new Error("No words were found. Check the right audio is chosen and isn't silent.");
    var caps = C.build(words, {
      maxCharsPerLine: s.maxChars, maxLines: s.maxLines, maxDuration: s.maxDuration, minDuration: s.minDuration,
      pauseSplit: s.pauseSplit, holdAfter: s.holdAfter, dropFillers: s.dropFillers, allCaps: s.allCaps,
      spaceSeparated: !C.isUnspacedLanguage(langCode), maxCharsPerSecond: s.maxCps, minWordConfidence: s.minConfidence,
      autoCapitalize: s.autoCapitalize, findReplace: C.parseFindReplace(s.findReplace)
    });
    if (s.timeShift) C.applyTimeShift(caps, s.timeShift);
    var srt = path.join(outDir, base + ".srt");
    fs.writeFileSync(srt, C.buildSrt(caps, rs), "utf8");
    var done = caps.length + " captions from " + words.length + " words.\nSaved " + srt +
      (s.transcript ? "" : "\nTranscript (reuse it to re-style instantly): " + tsvOut);
    if (s.output === "captions") {
      ui.status("Adding the caption track...");
      return host("addCaptionTrack", { srt: srt, start: 0 }).then(function () {
        return done + "\n\nAdded a caption track. Style it in Essential Graphics (Track Style) to change every caption at once.";
      });
    }
    if (s.output === "mogrt") {
      if (!s.mogrt || !M.exists(s.mogrt)) throw new Error("Pick your .mogrt template in Output (the .srt was saved).");
      ui.status("Placing " + caps.length + " captions...");
      return host("addMogrtCaptions", {
        mogrt: s.mogrt, track: Math.max(0, (s.mogrtTrack | 0) - 1), paramName: s.mogrtParam || "",
        captions: caps.map(function (c) { return { start: c.start + rs, end: c.end + rs, text: c.lines.join("\r") }; })
      }).then(function (r) {
        return done + "\n\nPlaced " + r.made + " template clips on V" + (s.mogrtTrack | 0) + "." +
          (r.problems ? "\n" + r.problems + " had trouble setting text (" + r.lastError + "). Try typing the template's text field name." : "");
      });
    }
    return done;
  });
}

// ================================================================ tabs

var TABS = [
  ["Face Track", buildFaceTrack],
  ["Layout", buildLayout],
  ["Auto Switch", buildSwitcher],
  ["Captions", buildCaptions]
];

(function init() {
  var nav = document.getElementById("tabs"), pages = document.getElementById("pages");
  var saved = M.loadSettings("Panel", { tab: 0 });
  var buttons = [], divs = [];
  TABS.forEach(function (t, i) {
    var page = el("section", { class: "page" });
    pages.appendChild(page);
    try { t[1](page); } catch (e) { page.appendChild(el("p", { class: "help", text: "Couldn't build this tab: " + e.message })); }
    var b = el("button", { text: t[0], onclick: function () { show(i); } });
    nav.appendChild(b);
    buttons.push(b); divs.push(page);
  });
  function show(i) {
    buttons.forEach(function (b, j) { b.className = j === i ? "on" : ""; });
    divs.forEach(function (d, j) { d.className = j === i ? "page on" : "page"; });
    divs[i].dispatchEvent(new Event("bvt-show"));
    M.saveSettings("Panel", { tab: i });
  }
  show(Math.min(TABS.length - 1, saved.tab | 0));
})();
