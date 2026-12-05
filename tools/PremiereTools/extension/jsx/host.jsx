// Benny's Premiere Tools - ExtendScript side.
// The panel (js/main.js) does the analysis in JavaScript/Node and calls these
// small functions to read the sequence and to change it. Every function takes
// one JSON-literal argument and returns a JSON string: {ok:true, ...} or {ok:false, error}.
// ExtendScript is ES3: no JSON object, no Array.forEach, no let/const.

var BVT = (function () {
    var TICKS = 254016000000;

    // ------------------------------------------------------------ JSON out
    function q(s) {
        s = String(s);
        var out = '"';
        for (var i = 0; i < s.length; i++) {
            var c = s.charAt(i), code = s.charCodeAt(i);
            if (c === '"' || c === '\\') out += '\\' + c;
            else if (code < 32 || code === 0x2028 || code === 0x2029) {
                var h = code.toString(16);
                while (h.length < 4) h = '0' + h;
                out += '\\u' + h;
            } else out += c;
        }
        return out + '"';
    }
    function json(v) {
        if (v === null || v === undefined) return 'null';
        var t = typeof v;
        if (t === 'number') return isFinite(v) ? String(v) : 'null';
        if (t === 'boolean') return v ? 'true' : 'false';
        if (t === 'string') return q(v);
        if (v instanceof Array) {
            var a = [];
            for (var i = 0; i < v.length; i++) a.push(json(v[i]));
            return '[' + a.join(',') + ']';
        }
        var parts = [];
        for (var k in v) if (v.hasOwnProperty(k)) parts.push(q(k) + ':' + json(v[k]));
        return '{' + parts.join(',') + '}';
    }
    function ok(o) { o = o || {}; o.ok = true; return json(o); }
    function fail(e) { return json({ ok: false, error: String(e && e.message ? e.message : e), line: e && e.line ? e.line : null }); }
    function wrap(fn) {
        return function (arg) {
            try { return fn(arg); } catch (e) { return fail(e); }
        };
    }

    // ------------------------------------------------------------ basics
    function seq() {
        var s = app.project.activeSequence;
        if (!s) throw new Error('Open a sequence first.');
        return s;
    }
    function T(seconds) { var t = new Time(); t.seconds = seconds; return t; }
    function fps(s) {
        var tb = Number(s.timebase);
        return tb > 0 ? TICKS / tb : 30;
    }
    function frameSize(s) {
        var w = s.frameSizeHorizontal, h = s.frameSizeVertical;
        if (!w || !h) { var st = s.getSettings(); w = st.videoFrameWidth; h = st.videoFrameHeight; }
        return { w: Number(w), h: Number(h) };
    }
    function clipAt(trackType, ti, ci) {
        var s = seq();
        var tracks = trackType === 'audio' ? s.audioTracks : s.videoTracks;
        if (ti < 0 || ti >= tracks.numTracks) throw new Error('Track ' + (ti + 1) + ' no longer exists.');
        var clips = tracks[ti].clips;
        if (ci < 0 || ci >= clips.numItems) throw new Error('A clip moved while the tool was working. Run it again.');
        return clips[ci];
    }

    // ------------------------------------------------------------ components
    var MOTION = 'AE.ADBE Motion', CROP = 'AE.ADBE Crop';
    var MOTION_PARAMS = { position: ['Position', 0], scale: ['Scale', 1], scaleWidth: ['Scale Width', 2], uniform: ['Uniform Scale', 3], rotation: ['Rotation', 4], anchor: ['Anchor Point', 5] };
    var CROP_PARAMS = { left: ['Left', 0], top: ['Top', 1], right: ['Right', 2], bottom: ['Bottom', 3] };

    function component(clip, matchName) {
        var comps = clip.components;
        for (var i = 0; i < comps.numItems; i++) {
            var c = comps[i];
            if (c.matchName === matchName) return c;
        }
        // Fallback by display name (English Premiere) in case the match name differs.
        var dn = matchName === MOTION ? 'Motion' : matchName === CROP ? 'Crop' : '';
        for (i = 0; i < comps.numItems; i++) if (comps[i].displayName === dn) return comps[i];
        return null;
    }
    function param(comp, spec) {
        var props = comp.properties;
        for (var i = 0; i < props.numItems; i++) if (props[i].displayName === spec[0]) return props[i];
        return spec[1] < props.numItems ? props[spec[1]] : null;   // localized Premiere: by position
    }
    function firstKeyTime(p) {
        try {
            var keys = p.getKeys();
            if (keys && keys.length) return keys[0];
        } catch (e) { /* not keyframed */ }
        return null;
    }
    function readParam(p) {
        if (!p) return null;
        if (p.isTimeVarying()) {
            var k = firstKeyTime(p);
            if (k) return p.getValueAtKey(k);
        }
        return p.getValue();
    }

    function motionInfo(clip) {
        var m = component(clip, MOTION);
        if (!m) return null;
        var out = { animated: false };
        for (var k in MOTION_PARAMS) {
            if (!MOTION_PARAMS.hasOwnProperty(k)) continue;
            var p = param(m, MOTION_PARAMS[k]);
            if (!p) continue;
            var v = readParam(p);
            if (k === 'position' || k === 'anchor') out[k] = [Number(v[0]), Number(v[1])];
            else if (k === 'uniform') out[k] = !!v;
            else out[k] = Number(v);
            if ((k === 'position' || k === 'scale') && p.isTimeVarying()) out.animated = true;
        }
        return out;
    }
    function cropInfo(clip) {
        var c = component(clip, CROP);
        if (!c) return null;
        var out = { animated: false };
        for (var k in CROP_PARAMS) {
            if (!CROP_PARAMS.hasOwnProperty(k)) continue;
            var p = param(c, CROP_PARAMS[k]);
            out[k] = p ? Number(readParam(p)) : 0;
            if (p && p.isTimeVarying()) out.animated = true;
        }
        return out;
    }

    // Source frame size from Premiere's own metadata ("1920 x 1080 (1.0)").
    function mediaSize(item) {
        try {
            var md = item.getProjectMetadata();
            var m = /VideoInfo>\s*(\d+)\s*x\s*(\d+)/.exec(md);
            if (m) return { w: Number(m[1]), h: Number(m[2]) };
        } catch (e) { /* no metadata */ }
        return null;
    }

    function clipInfo(clip, index, withVideo) {
        var item = clip.projectItem;
        var info = {
            index: index,
            name: clip.name,
            start: clip.start.seconds,
            end: clip.end.seconds,
            inPoint: clip.inPoint.seconds,
            outPoint: clip.outPoint.seconds,
            speed: 1,
            disabled: false,
            selected: false,
            path: '',
            isSequence: false
        };
        try { info.speed = clip.getSpeed(); } catch (e1) { /* older Premiere */ }
        try { info.disabled = !!clip.disabled; } catch (e2) { /* older Premiere */ }
        try { info.selected = !!clip.isSelected(); } catch (e3) { /* older Premiere */ }
        if (item) {
            try { info.path = item.getMediaPath() || ''; } catch (e4) { /* no media path */ }
            try { info.isSequence = !!item.isSequence(); } catch (e5) { /* old */ }
            try { info.isMogrt = !!clip.isMGT && clip.isMGT(); } catch (e6) { /* old */ }
            if (withVideo) info.media = mediaSize(item);
        }
        if (withVideo) {
            info.motion = motionInfo(clip);
            info.crop = cropInfo(clip);
        }
        return info;
    }

    // ------------------------------------------------------------ read
    // arg: {video: bool (include motion/crop), selectedOnly: bool}
    var getSequence = wrap(function (arg) {
        arg = arg || {};
        var s = seq();
        var size = frameSize(s);
        var out = { name: s.name, id: s.sequenceID, w: size.w, h: size.h, fps: fps(s), end: s.end ? Number(s.end) / TICKS : 0, video: [], audio: [] };
        try {
            out.inPoint = s.getInPointAsTime().seconds;
            out.outPoint = s.getOutPointAsTime().seconds;
        } catch (e) { out.inPoint = 0; out.outPoint = 0; }
        var i, j, tr;
        for (i = 0; i < s.videoTracks.numTracks; i++) {
            tr = s.videoTracks[i];
            var vt = { index: i, name: tr.name, muted: false, clips: [] };
            try { vt.muted = tr.isMuted(); } catch (e2) { /* old */ }
            for (j = 0; j < tr.clips.numItems; j++) {
                var c = tr.clips[j];
                if (arg.selectedOnly && !c.isSelected()) continue;
                vt.clips.push(clipInfo(c, j, !!arg.video));
            }
            out.video.push(vt);
        }
        for (i = 0; i < s.audioTracks.numTracks; i++) {
            tr = s.audioTracks[i];
            var at = { index: i, name: tr.name, muted: false, clips: [] };
            try { at.muted = tr.isMuted(); } catch (e3) { /* old */ }
            if (!arg.noAudioClips) for (j = 0; j < tr.clips.numItems; j++) at.clips.push(clipInfo(tr.clips[j], j, false));
            out.audio.push(at);
        }
        return ok({ seq: out });
    });

    // ------------------------------------------------------------ write: framing
    function ensureCrop(clip, trackIndex) {
        var c = component(clip, CROP);
        if (c) return c;
        app.enableQE();
        var qeSeq = qe.project.getActiveSequence();
        var qeTrack = qeSeq.getVideoTrackAt(trackIndex);
        var effect = qe.project.getVideoEffectByName('Crop');
        if (!effect) throw new Error('Could not find Premiere\'s Crop effect. Add Crop to the clip by hand once, then run again.');
        var start = clip.start.seconds, found = null;
        for (var i = 0; i < qeTrack.numItems; i++) {
            var it = qeTrack.getItemAt(i);
            if (!it || it.type === 'Empty') continue;
            var st = qeStart(it);
            if (st !== null && Math.abs(st - start) < 0.002 && it.name === clip.name) { found = it; break; }
        }
        if (!found) throw new Error('Could not add Crop to "' + clip.name + '". Add Crop to it by hand and run again.');
        found.addVideoEffect(effect);
        c = component(clip, CROP);
        if (!c) throw new Error('Crop was added to "' + clip.name + '" but could not be read back.');
        return c;
    }
    function qeStart(it) {
        try {
            if (it.start && it.start.secs !== undefined) return Number(it.start.secs);
            if (it.start && it.start.ticks !== undefined) return Number(it.start.ticks) / TICKS;
        } catch (e) { /* unknown QE shape */ }
        return null;
    }

    // Keyframe time for a sequence time. Clip keyframes live on the clip's source-media
    // timeline (the same clock as inPoint), so speed changes are taken into account.
    function keyTime(clip, seqSeconds) {
        var sp = 1;
        try { sp = clip.getSpeed() || 1; } catch (e) { /* old */ }
        return clip.inPoint.seconds + (seqSeconds - clip.start.seconds) * sp;
    }

    // keys: [{t: sequence seconds, v: value}], interp: 'hold' | 'bezier' | 'linear' (per key optional)
    function setParamKeys(p, clip, keys, defaultInterp) {
        if (!p || !keys || !keys.length) return;
        if (keys.length === 1 && !keys[0].forceKey) {
            if (p.isTimeVarying()) p.setTimeVarying(false);
            p.setValue(keys[0].v, 1);
            return;
        }
        if (p.isTimeVarying()) p.setTimeVarying(false);   // clears old keyframes
        p.setTimeVarying(true);
        for (var i = 0; i < keys.length; i++) {
            var t = T(keyTime(clip, keys[i].t));
            p.addKey(t);
            p.setValueAtKey(t, keys[i].v, i === keys.length - 1 ? 1 : 0);
        }
        for (i = 0; i < keys.length; i++) {
            var mode = keys[i].interp || defaultInterp;
            var code = mode === 'hold' ? 4 : mode === 'linear' ? 0 : 5;
            try { p.setInterpolationTypeAtKey(T(keyTime(clip, keys[i].t)), code, i === keys.length - 1); } catch (e) { /* keep default */ }
        }
    }

    // arg: {track, clip, keys:[{t, scale?, position?, crop?{left,top,right,bottom}, interp?}], interp, needCrop, removeCrop}
    var applyFraming = wrap(function (arg) {
        var clip = clipAt('video', arg.track, arg.clip);
        var m = component(clip, MOTION);
        if (!m) throw new Error('"' + clip.name + '" has no Motion effect.');
        var keys = arg.keys;
        function series(name, getter) {
            var out = [];
            for (var i = 0; i < keys.length; i++) {
                var v = getter(keys[i]);
                if (v === undefined || v === null) return null;
                out.push({ t: keys[i].t, v: v, interp: keys[i].interp, forceKey: !!arg.forceKey });
            }
            return out;
        }
        var pos = series('position', function (k) { return k.position; });
        var sc = series('scale', function (k) { return k.scale; });
        if (sc) {
            var uni = param(m, MOTION_PARAMS.uniform);
            try { if (uni && !uni.getValue()) uni.setValue(true, 1); } catch (e) { /* fine */ }
            setParamKeys(param(m, MOTION_PARAMS.scale), clip, sc, arg.interp);
        }
        if (pos) setParamKeys(param(m, MOTION_PARAMS.position), clip, pos, arg.interp);
        var hasCrop = keys.length && keys[0].crop;
        if (hasCrop) {
            var c = arg.needCrop ? ensureCrop(clip, arg.track) : component(clip, CROP);
            if (c) {
                var names = ['left', 'top', 'right', 'bottom'];
                for (var n = 0; n < names.length; n++) {
                    var nm = names[n];
                    setParamKeys(param(c, CROP_PARAMS[nm]), clip, series(nm, function (k) { return k.crop[nm]; }), arg.interp);
                }
            }
        }
        return ok({});
    });

    var setFrameSize = wrap(function (arg) {
        var s = seq();
        var st = s.getSettings();
        if (Number(st.videoFrameWidth) === arg.w && Number(st.videoFrameHeight) === arg.h) return ok({ changed: false });
        st.videoFrameWidth = arg.w;
        st.videoFrameHeight = arg.h;
        s.setSettings(st);
        var now = frameSize(s);
        if (now.w !== arg.w || now.h !== arg.h) throw new Error('Premiere did not accept the new frame size. Change it in Sequence > Sequence Settings.');
        return ok({ changed: true });
    });

    // ------------------------------------------------------------ write: cuts
    // arg: {tracks:[videoTrackIndex...], times:[seconds...]}  (times already on frame boundaries)
    var razor = wrap(function (arg) {
        var s = seq();
        app.enableQE();
        var qeSeq = qe.project.getActiveSequence();
        var st = s.getSettings();
        var made = 0;
        for (var i = 0; i < arg.tracks.length; i++) {
            var qt = qeSeq.getVideoTrackAt(arg.tracks[i]);
            for (var j = 0; j < arg.times.length; j++) {
                var tc = T(arg.times[j]).getFormatted(st.videoFrameRate, s.videoDisplayFormat);
                qt.razor(tc);
                made++;
            }
        }
        return ok({ cuts: made });
    });

    // arg: {changes:[{track, clip, disabled}]}  plus a guard that re-enables audio that got
    // disabled along with linked video (only the cameras' pictures should change).
    var setEnabled = wrap(function (arg) {
        var s = seq(), i, j;
        var audioBefore = [];
        for (i = 0; i < s.audioTracks.numTracks; i++) {
            var tr = s.audioTracks[i];
            for (j = 0; j < tr.clips.numItems; j++) if (tr.clips[j].disabled) audioBefore.push([i, tr.clips[j].start.seconds, tr.clips[j].end.seconds]);
        }
        var changed = 0;
        for (i = 0; i < arg.changes.length; i++) {
            var ch = arg.changes[i];
            var clip = clipAt('video', ch.track, ch.clip);
            if (!!clip.disabled !== !!ch.disabled) { clip.disabled = !!ch.disabled; changed++; }
        }
        var restored = 0;
        for (i = 0; i < s.audioTracks.numTracks; i++) {
            var at = s.audioTracks[i];
            for (j = 0; j < at.clips.numItems; j++) {
                var ac = at.clips[j];
                if (!ac.disabled) continue;
                var was = false;
                for (var k = 0; k < audioBefore.length; k++) {
                    var b = audioBefore[k];
                    if (b[0] === i && ac.start.seconds >= b[1] - 0.001 && ac.end.seconds <= b[2] + 0.001) { was = true; break; }
                }
                if (!was) { ac.disabled = false; restored++; }
            }
        }
        return ok({ changed: changed, audioRestored: restored });
    });

    // ------------------------------------------------------------ captions
    function findItemByPath(folder, p) {
        var norm = String(p).replace(/\\/g, '/').toLowerCase();
        for (var i = 0; i < folder.children.numItems; i++) {
            var it = folder.children[i];
            if (it.type === ProjectItemType.BIN) {
                var r = findItemByPath(it, p);
                if (r) return r;
            } else {
                var mp = '';
                try { mp = it.getMediaPath(); } catch (e) { /* not media */ }
                if (mp && String(mp).replace(/\\/g, '/').toLowerCase() === norm) return it;
            }
        }
        return null;
    }

    // arg: {srt, start}
    var addCaptionTrack = wrap(function (arg) {
        var s = seq();
        if (!app.project.importFiles([arg.srt], true, app.project.getInsertionBin(), false))
            throw new Error('Premiere could not import ' + arg.srt);
        var item = findItemByPath(app.project.rootItem, arg.srt);
        if (!item) throw new Error('Imported the captions file but could not find it in the project.');
        if (!s.createCaptionTrack(item, arg.start || 0, Sequence.CAPTION_FORMAT_SUBTITLE))
            throw new Error('Premiere could not make a caption track from the .srt.');
        return ok({});
    });

    function setMogrtText(trackItem, text, paramName) {
        var mgt = trackItem.getMGTComponent();
        if (!mgt) return 'no-mgt';
        var props = mgt.properties, target = null, i;
        if (paramName) for (i = 0; i < props.numItems; i++) if (props[i].displayName === paramName) { target = props[i]; break; }
        if (!target) {
            for (i = 0; i < props.numItems; i++) {
                var v = null;
                try { v = props[i].getValue(); } catch (e) { continue; }
                if (typeof v === 'string' && (v.indexOf('textEditValue') >= 0 || /text/i.test(props[i].displayName))) { target = props[i]; break; }
            }
        }
        if (!target) return 'no-text-param';
        var cur = target.getValue();
        if (typeof cur === 'string' && cur.indexOf('textEditValue') >= 0) {
            // Premiere-authored text: a JSON document. Replace just the text; keep fonts/styles.
            var obj = eval('(' + cur + ')');
            obj.textEditValue = text;
            if (obj.fontTextRunLength) obj.fontTextRunLength = [text.length];
            target.setValue(json(obj), 1);
        } else {
            target.setValue(text, 1);
        }
        return 'ok';
    }

    // arg: {mogrt, track (video index), paramName, captions:[{start, end, text}]}
    var addMogrtCaptions = wrap(function (arg) {
        var s = seq();
        var made = 0, problems = 0, lastErr = '';
        while (s.videoTracks.numTracks <= arg.track) {
            app.enableQE();
            qe.project.getActiveSequence().addTracks(1, s.videoTracks.numTracks, 0);
            if (s.videoTracks.numTracks <= arg.track) break;
        }
        for (var i = 0; i < arg.captions.length; i++) {
            var c = arg.captions[i];
            var ticks = String(Math.round(c.start * TICKS));
            var ti = s.importMGT(arg.mogrt, ticks, arg.track, 0);
            if (!ti) { problems++; lastErr = 'importMGT returned nothing'; continue; }
            try { ti.end = T(c.end); } catch (e1) { /* keep template length */ }
            var r = setMogrtText(ti, c.text, arg.paramName);
            if (r !== 'ok') { problems++; lastErr = r; }
            made++;
        }
        return ok({ made: made, problems: problems, lastError: lastErr });
    });

    var info = wrap(function () {
        return ok({ version: app.version, build: app.build, project: app.project ? app.project.path : '' });
    });

    return {
        info: info,
        getSequence: getSequence,
        applyFraming: applyFraming,
        setFrameSize: setFrameSize,
        razor: razor,
        setEnabled: setEnabled,
        addCaptionTrack: addCaptionTrack,
        addMogrtCaptions: addMogrtCaptions
    };
})();
