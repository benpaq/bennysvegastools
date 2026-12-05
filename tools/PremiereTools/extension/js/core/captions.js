// Caption building for Auto Captions (Premiere).
// A line-for-line port of CaptionBuilder / SrtWriter from the VEGAS AutoCaptions.cs,
// so both versions break lines and time captions the same way.
// Pure JavaScript, no Premiere or Node APIs: tests/test_captions.js runs it directly.
"use strict";

var SENTENCE_BREAK_MIN_CHARS = 15;
var FILLERS = { um: 1, umm: 1, uh: 1, uhh: 1, er: 1, erm: 1, hmm: 1, hm: 1, mm: 1, mmm: 1, mhm: 1 };
var ABBREVIATIONS = { "mr.": 1, "mrs.": 1, "ms.": 1, "dr.": 1, "prof.": 1, "sr.": 1, "jr.": 1, "st.": 1, "vs.": 1, "e.g.": 1, "i.e.": 1 };

var LETTER = /\p{L}/u;
var LETTER_OR_DIGIT = /[\p{L}\p{Nd}]/u;
var DIGIT = /\p{Nd}/u;

function defaultOptions() {
  return {
    maxCharsPerLine: 42,
    maxLines: 2,
    maxDuration: 6.0,   // longest a caption's speech may span
    minDuration: 1.0,   // shortest on-screen time (if there is room)
    pauseSplit: 0.7,    // a silence this long starts a new caption
    holdAfter: 0.3,     // keep the caption up this long after the last word
    leadIn: 0.1,        // show the caption slightly before the first word
    minGap: 0.04,       // minimum gap between consecutive captions
    dropFillers: false,
    allCaps: false,
    spaceSeparated: true,
    maxCharsPerSecond: 0,
    minWordConfidence: 0,
    autoCapitalize: false,
    findReplace: []     // [[find, replace], ...]
  };
}

function withDefaults(o) {
  var d = defaultOptions();
  if (o) for (var k in o) if (Object.prototype.hasOwnProperty.call(o, k) && o[k] !== undefined) d[k] = o[k];
  return d;
}

// ---------- preparation ----------

function lettersOnly(s) {
  var out = "";
  for (var ch of s) if (LETTER.test(ch)) out += ch.toLowerCase();
  return out;
}

function applyFindReplace(text, pairs) {
  if (!pairs || pairs.length === 0) return text;
  var chars = Array.from(text);
  var a = 0;
  while (a < chars.length && !LETTER_OR_DIGIT.test(chars[a])) a++;
  var b = chars.length;
  while (b > a && !LETTER_OR_DIGIT.test(chars[b - 1])) b--;
  if (a >= b) return text;
  var prefix = chars.slice(0, a).join(""), core = chars.slice(a, b).join(""), suffix = chars.slice(b).join("");
  var lc = core.toLowerCase();
  for (var i = 0; i < pairs.length; i++) {
    if (lc === String(pairs[i][0]).toLowerCase()) return prefix + pairs[i][1] + suffix;
  }
  return text;
}

function prepare(input, o) {
  var result = [];
  var prevEnd = 0.0;
  for (var i = 0; i < input.length; i++) {
    var w = input[i];
    var text = (w.text || "").trim();
    if (text.length === 0) continue;
    var conf = w.confidence === undefined ? 1.0 : w.confidence;
    if (o.minWordConfidence > 0 && conf < o.minWordConfidence) continue;
    if (o.dropFillers) {
      var lo = lettersOnly(text);
      if (lo.length > 0 && FILLERS[lo]) continue;
    }
    text = applyFindReplace(text, o.findReplace);
    var start = w.start, end = w.end;
    if (start < prevEnd) start = prevEnd;
    if (end < start) end = start;
    result.push({ start: start, end: end, text: text, confidence: conf });
    prevEnd = end;
  }
  return result;
}

// ---------- text measurement ----------
// Lengths count UTF-16 code units, like C# string.Length, so both versions agree.

function sepLen(o) { return o.spaceSeparated ? 1 : 0; }

function textLength(words, o) {
  var total = 0;
  for (var i = 0; i < words.length; i++) {
    if (i > 0) total += sepLen(o);
    total += words[i].text.length;
  }
  return total;
}

function countLines(words, extra, o) {
  var lines = 1, len = 0;
  var count = words.length + (extra ? 1 : 0);
  for (var i = 0; i < count; i++) {
    var t = i < words.length ? words[i].text : extra.text;
    if (len === 0) len = t.length;
    else if (len + sepLen(o) + t.length <= o.maxCharsPerLine) len += sepLen(o) + t.length;
    else { lines++; len = t.length; }
  }
  return lines;
}

function fitsLines(cur, extra, o) { return countLines(cur, extra, o) <= o.maxLines; }

function stripClosers(s) { return s.replace(/["')\]}”’»]+$/, ""); }

function endsSentence(word) {
  var t = stripClosers(word);
  if (t.length === 0) return false;
  var c = t[t.length - 1];
  if (c === "?" || c === "!" || c === "…" || c === "。" || c === "！" || c === "？") return true;
  if (c === ".") return !ABBREVIATIONS[t.toLowerCase()];
  return false;
}

function endsClause(word) {
  var t = stripClosers(word);
  if (t.length === 0) return false;
  var c = t[t.length - 1];
  return c === "," || c === ";" || c === ":" || c === "—" || c === "–" || c === "，" || c === "、";
}

// ---------- grouping ----------

function group(words, o) {
  var groups = [], cur = [];
  var capacity = o.maxLines * o.maxCharsPerLine;
  for (var i = 0; i < words.length; i++) {
    var w = words[i];
    if (cur.length > 0) {
      var prev = cur[cur.length - 1];
      var brk = false;
      if (w.start - prev.end > o.pauseSplit) brk = true;
      else if ((w.end - cur[0].start) > o.maxDuration) brk = true;
      else if (!fitsLines(cur, w, o)) brk = true;
      else if (endsSentence(prev.text) && textLength(cur, o) >= SENTENCE_BREAK_MIN_CHARS) brk = true;
      else if (endsClause(prev.text) && textLength(cur, o) >= capacity * 0.6) brk = true;
      if (brk) { groups.push(cur); cur = []; }
    }
    cur.push(w);
  }
  if (cur.length > 0) groups.push(cur);
  return groups;
}

function rebalance(groups, o) {
  for (var i = 1; i < groups.length; i++) {
    var g = groups[i], p = groups[i - 1];
    if (g.length !== 1 || p.length < 3) continue;
    var prevLast = p[p.length - 1];
    if (endsSentence(prevLast.text)) continue;
    if (g[0].start - prevLast.end > o.pauseSplit) continue;
    if (countLines([prevLast, g[0]], null, o) > o.maxLines) continue;
    if (g[0].end - prevLast.start > o.maxDuration) continue;
    p.pop();
    g.unshift(prevLast);
  }
}

// ---------- caption construction ----------

function capitalizeFirst(s) {
  for (var i = 0; i < s.length; i++) {
    var ch = s[i];
    if (LETTER.test(ch)) {
      if (ch !== ch.toLowerCase() || ch === ch.toUpperCase()) return s; // already upper (or caseless)
      return s.substring(0, i) + ch.toUpperCase() + s.substring(i + 1);
    }
    if (DIGIT.test(ch)) return s;
  }
  return s;
}

function joinWords(words, from, to, o) {
  var out = "";
  for (var i = from; i < to; i++) {
    if (i > from && o.spaceSeparated) out += " ";
    out += words[i].text;
  }
  return out;
}

function wrapLines(words, o) {
  var lines = [];
  var n = words.length;
  var total = textLength(words, o);
  if (o.maxLines <= 1 || total <= o.maxCharsPerLine) {
    lines.push(joinWords(words, 0, n, o));
    return lines;
  }
  var greedyLines = countLines(words, null, o);
  if (greedyLines === 2 && n >= 2) {
    var bestSplit = -1, bestCost = Infinity;
    for (var s = 1; s < n; s++) {
      var l1 = textLength(words.slice(0, s), o);
      var l2 = textLength(words.slice(s), o);
      if (l1 > o.maxCharsPerLine || l2 > o.maxCharsPerLine) continue;
      var cost = Math.abs(l1 - l2) + (l1 > l2 ? 1 : 0);
      if (endsClause(words[s - 1].text) || endsSentence(words[s - 1].text)) cost -= 8;
      if (cost < bestCost) { bestCost = cost; bestSplit = s; }
    }
    if (bestSplit > 0) {
      lines.push(joinWords(words, 0, bestSplit, o));
      lines.push(joinWords(words, bestSplit, n, o));
      return lines;
    }
  }
  var lineStart = 0, len = 0;
  for (var i = 0; i < n; i++) {
    var t = words[i].text.length;
    if (i === lineStart) { len = t; continue; }
    if (len + sepLen(o) + t <= o.maxCharsPerLine) len += sepLen(o) + t;
    else { lines.push(joinWords(words, lineStart, i, o)); lineStart = i; len = t; }
  }
  lines.push(joinWords(words, lineStart, n, o));
  return lines;
}

function makeCaption(g, o) {
  var c = { start: g[0].start, end: g[g.length - 1].end, wordCount: g.length, lines: wrapLines(g, o) };
  if (o.autoCapitalize && c.lines.length > 0) c.lines[0] = capitalizeFirst(c.lines[0]);
  if (o.allCaps) c.lines = c.lines.map(function (l) { return l.toUpperCase(); });
  return c;
}

// ---------- timing ----------

function applyTiming(caps, o) {
  var n = caps.length;
  var rawStart = caps.map(function (c) { return c.start; });
  var rawEnd = caps.map(function (c) { return c.end; });
  for (var i = 0; i < n; i++) {
    var s = rawStart[i] - o.leadIn;
    var floor = i > 0 ? rawEnd[i - 1] : 0.0;
    if (s < floor) s = floor;
    if (s < 0) s = 0;
    if (s > rawStart[i]) s = rawStart[i];
    caps[i].start = s;
  }
  for (var j = 0; j < n; j++) {
    var limit = j + 1 < n ? caps[j + 1].start - o.minGap : Infinity;
    var minDur = o.minDuration;
    if (o.maxCharsPerSecond > 0) {
      var chars = 0;
      caps[j].lines.forEach(function (l) { chars += l.length; });
      var readingFloor = chars / o.maxCharsPerSecond;
      if (readingFloor > minDur) minDur = readingFloor;
    }
    var end = Math.max(rawEnd[j] + o.holdAfter, caps[j].start + minDur);
    if (end > limit) end = limit;
    if (end < rawEnd[j]) end = rawEnd[j];
    if (end <= caps[j].start) end = caps[j].start + 0.05;
    caps[j].end = end;
  }
}

function build(input, options) {
  var o = withDefaults(options);
  var words = prepare(input, o);
  var groups = group(words, o);
  rebalance(groups, o);
  var caps = groups.map(function (g) { return makeCaption(g, o); });
  applyTiming(caps, o);
  return caps;
}

function applyTimeShift(caps, shift) {
  var i;
  for (i = 0; i < caps.length; i++) {
    caps[i].start += shift;
    caps[i].end += shift;
    if (caps[i].start < 0) caps[i].start = 0;
  }
  for (i = 0; i < caps.length; i++) {
    if (caps[i].end < caps[i].start) caps[i].end = caps[i].start + 0.05;
    if (i + 1 < caps.length && caps[i].end > caps[i + 1].start) caps[i].end = caps[i + 1].start;
  }
  return caps;
}

// ---------- files ----------

function formatSrtTime(seconds) {
  var ms = Math.round(seconds * 1000);
  if (ms < 0) ms = 0;
  var h = Math.floor(ms / 3600000); ms -= h * 3600000;
  var m = Math.floor(ms / 60000); ms -= m * 60000;
  var s = Math.floor(ms / 1000); ms -= s * 1000;
  function p(v, n) { v = String(v); while (v.length < n) v = "0" + v; return v; }
  return p(h, 2) + ":" + p(m, 2) + ":" + p(s, 2) + "," + p(ms, 3);
}

function buildSrt(caps, offsetSeconds) {
  var out = "";
  offsetSeconds = offsetSeconds || 0;
  for (var i = 0; i < caps.length; i++) {
    out += (i + 1) + "\r\n";
    out += formatSrtTime(caps[i].start + offsetSeconds) + " --> " + formatSrtTime(caps[i].end + offsetSeconds) + "\r\n";
    caps[i].lines.forEach(function (l) { out += l + "\r\n"; });
    out += "\r\n";
  }
  return out;
}

// start\tend\tconfidence\ttext (current) or start\tend\ttext (older transcripts)
function parseWordsTsv(text) {
  var list = [];
  text.replace(/^﻿/, "").split("\n").forEach(function (raw) {
    var line = raw.replace(/\r$/, "");
    if (line.length === 0 || line[0] === "#") return;
    var parts = line.split("\t");
    if (parts.length < 3) return;
    var s = parseFloat(parts[0]), e = parseFloat(parts[1]);
    if (!isFinite(s) || !isFinite(e)) return;
    var confidence = 1.0, textStart = 2;
    if (parts.length >= 4 && /^\s*[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?\s*$/.test(parts[2])) {
      confidence = parseFloat(parts[2]);
      textStart = 3;
    }
    list.push({ start: s, end: e, text: parts.slice(textStart).join(" "), confidence: confidence });
  });
  return list;
}

function parseFindReplace(text) {
  var pairs = [];
  if (!text) return pairs;
  text.replace(/\r\n/g, "\n").split("\n").forEach(function (raw) {
    var line = raw.trim();
    if (!line) return;
    var idx = line.indexOf("=>");
    if (idx < 0) return;
    var find = line.substring(0, idx).trim();
    if (!find) return;
    pairs.push([find, line.substring(idx + 2).trim()]);
  });
  return pairs;
}

function parseLanguageCode(text) {
  var t = (text || "").trim().toLowerCase();
  if (!t || t.indexOf("auto") === 0) return "auto";
  var open = t.indexOf("("), close = t.indexOf(")");
  if (open >= 0 && close > open) return t.substring(open + 1, close).trim();
  return t;
}

function isUnspacedLanguage(code) {
  return ["zh", "ja", "th", "lo", "my", "km", "yue"].indexOf(code) >= 0;
}

module.exports = {
  defaultOptions: defaultOptions,
  build: build,
  applyTimeShift: applyTimeShift,
  buildSrt: buildSrt,
  formatSrtTime: formatSrtTime,
  parseWordsTsv: parseWordsTsv,
  parseFindReplace: parseFindReplace,
  parseLanguageCode: parseLanguageCode,
  isUnspacedLanguage: isUnspacedLanguage,
  _internal: { applyFindReplace: applyFindReplace, endsSentence: endsSentence, endsClause: endsClause, capitalizeFirst: capitalizeFirst }
};
