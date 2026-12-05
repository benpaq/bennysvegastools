//! Benny's Audio Cleaner: de-click engine.
//!
//! Method (per channel, streaming with fixed latency):
//! 1. Fit a short-term linear-prediction (AR) model to the surrounding audio.
//! 2. Compute the two-sided prediction error. Speech is predictable, clicks are not.
//! 3. Flag samples whose error is far above the local (median) error level.
//!    Flagged samples are excluded from the AR fit and the detection is re-run,
//!    so a loud click in silence cannot "teach" the model to predict itself.
//! 4. Short flagged runs are rebuilt with least-squares AR interpolation (LSAR),
//!    i.e. the missing samples are chosen so they continue the speech on both
//!    sides as naturally as possible. Nothing is muted or low-passed.

mod linalg;
pub mod denoise;
use linalg::{cholesky_solve, levinson};

#[derive(Clone, Copy, Debug)]
pub struct DeclickParams {
    /// 0..100. Higher finds quieter clicks (and risks touching speech).
    pub sensitivity: f64,
    /// Longest event (ms) that is treated as a click and rebuilt.
    pub max_click_ms: f64,
}

impl Default for DeclickParams {
    fn default() -> Self {
        Self { sensitivity: 50.0, max_click_ms: 6.0 }
    }
}

impl DeclickParams {
    /// Threshold multiple of the local robust error scale.
    fn k(&self) -> f64 {
        10.0 * 2f64.powf((50.0 - self.sensitivity.clamp(0.0, 100.0)) / 25.0)
    }
}

struct Geometry {
    p: usize,     // AR order
    hop: usize,   // detection region size
    frame: usize, // AR analysis frame (2 * hop)
    half_scale: usize,
    sub: usize,
    dil: usize,
    max_len: usize,
    past: usize,
    future: usize,
}

impl Geometry {
    fn new(sr: f64, max_click_ms: f64) -> Self {
        let s = |sec: f64| ((sec * sr).round() as usize).max(1);
        let p = ((32.0 * sr / 48000.0).round() as usize).clamp(12, 48);
        let hop = s(0.010);
        let frame = 2 * hop;
        let max_len = s(max_click_ms.clamp(0.5, 20.0) * 1e-3);
        let half_scale = s(0.020);
        let dil = s(0.0005);
        let ctx = (4 * p).max(3 * max_len);
        let past = (2 * frame).max(half_scale + hop).max(ctx + p);
        let future = (2 * frame).max(half_scale + hop).max(max_len + dil + ctx + p) + frame;
        Self { p, hop, frame, half_scale, sub: (hop / 4).max(1), dil, max_len, past, future }
    }
}

/// Streaming de-clicker for one channel. Output is delayed by `latency()` samples.
pub struct Declicker {
    g: Geometry,
    params: DeclickParams,
    /// Repaired signal (absolute index = base + i).
    buf: Vec<f64>,
    /// Original signal, for "listen to removed" mode.
    orig: Vec<f64>,
    base: usize,
    written: usize,
    next_region: usize,
    out_pos: usize,
    latency: usize,
    pending_silence: usize,
    enabled: bool,
    pub stats_clicks: usize,
    pub stats_samples: usize,
}

impl Declicker {
    pub fn new(sample_rate: f64, params: DeclickParams) -> Self {
        let g = Geometry::new(sample_rate, params.max_click_ms);
        let latency = g.hop + g.future;
        let mut d = Self {
            g,
            params,
            buf: Vec::new(),
            orig: Vec::new(),
            base: 0,
            written: 0,
            next_region: 0,
            out_pos: 0,
            latency,
            pending_silence: 0,
            enabled: true,
            stats_clicks: 0,
            stats_samples: 0,
        };
        d.reset();
        d
    }

    pub fn latency(&self) -> usize {
        self.latency
    }

    pub fn set_sensitivity(&mut self, s: f64) {
        self.params.sensitivity = s;
    }

    /// When disabled the audio passes through unchanged (still delayed by `latency()`).
    pub fn set_enabled(&mut self, on: bool) {
        self.enabled = on;
    }

    pub fn reset(&mut self) {
        // Pre-fill with `past` zeros so the first region has context.
        let pre = self.g.past;
        self.buf = vec![0.0; pre];
        self.orig = vec![0.0; pre];
        self.base = 0;
        self.written = pre;
        self.next_region = pre;
        self.out_pos = pre;
        self.stats_clicks = 0;
        self.stats_samples = 0;
        // Emit `latency` samples of silence first.
        self.out_pos = pre;
        self.pending_silence = self.latency;
    }

    /// Push one input sample, get one output sample (repaired, or removed part if `delta`).
    #[inline]
    pub fn process_sample(&mut self, x: f32, delta: bool) -> f32 {
        let (clean, orig) = self.process(x);
        if delta { orig - clean } else { clean }
    }

    /// Push one input sample; returns (repaired, original), both delayed by `latency()`.
    pub fn process(&mut self, x: f32) -> (f32, f32) {
        self.buf.push(x as f64);
        self.orig.push(x as f64);
        self.written += 1;
        while self.next_region + self.g.hop + self.g.future <= self.written {
            let r = self.next_region;
            self.process_region(r);
            self.next_region += self.g.hop;
        }
        if self.pending_silence > 0 {
            self.pending_silence -= 1;
            return (0.0, 0.0);
        }
        let i = self.out_pos - self.base;
        let y = (self.buf[i] as f32, self.orig[i] as f32);
        self.out_pos += 1;
        self.compact();
        y
    }

    fn compact(&mut self) {
        // Keep `past` samples behind the oldest index still needed.
        let keep_from = self.out_pos.min(self.next_region).saturating_sub(self.g.past);
        if keep_from > self.base + 65536 {
            let cut = keep_from - self.base;
            self.buf.drain(..cut);
            self.orig.drain(..cut);
            self.base = keep_from;
        }
    }

    fn process_region(&mut self, r: usize) {
        if !self.enabled {
            return;
        }
        let g = &self.g;
        let p = g.p;
        let s0 = r - g.past; // absolute
        let s1 = r + g.hop + g.future - g.frame; // keep one frame of slack for the AR frames
        let off = s0 - self.base;
        let n = s1 - s0;
        let x: Vec<f64> = self.buf[off..off + n].to_vec();
        let k = self.params.k();

        // Iterative detection.
        let mut bad = vec![false; n];
        let mut det = vec![false; n];
        for _it in 0..3 {
            let e = residual(&x, &bad, g.hop, g.frame, p);
            let scale = local_scale(&e, g.sub, g.half_scale);
            let mut raw = vec![false; n];
            let mut any = false;
            for i in 0..n {
                if e[i] > k * scale[i / g.sub] {
                    raw[i] = true;
                    any = true;
                }
            }
            if !any {
                det = raw;
                break;
            }
            det = dilate(&raw, g.dil);
            if det == bad {
                break;
            }
            bad = det.clone();
        }

        // Runs that start inside this region and are short enough get rebuilt.
        let reg_a = r - s0;
        let reg_b = reg_a + g.hop;
        let runs = runs_of(&det);
        let mut fill_mask = vec![false; n];
        for &(a, b) in &runs {
            if b - a <= g.max_len {
                fill_mask[a..b].fill(true);
            }
        }
        for &(a, b) in &runs {
            if a < reg_a || a >= reg_b || b - a > g.max_len {
                continue;
            }
            // Never rebuild samples that were already output.
            if s0 + a < self.out_pos {
                continue;
            }
            let ctx = (4 * p).max(3 * (b - a));
            let w0 = a.saturating_sub(ctx);
            let w1 = (b + ctx).min(n);
            let seg = &x[w0..w1];
            let mut miss: Vec<bool> = fill_mask[w0..w1].to_vec();
            // Only unknowns at/after this run (earlier ones are already repaired in buf).
            for (j, m) in miss.iter_mut().enumerate() {
                if w0 + j < a {
                    *m = false;
                }
            }
            if let Some(filled) = lsar_fill(seg, &miss, p) {
                for j in (a - w0)..(b - w0) {
                    self.buf[off + w0 + j] = filled[j];
                }
                self.stats_clicks += 1;
                self.stats_samples += b - a;
            }
        }
    }
}

/// Two-sided AR prediction error, frame by frame (frames of `frame` centred on each hop).
fn residual(x: &[f64], bad: &[bool], hop: usize, frame: usize, p: usize) -> Vec<f64> {
    let n = x.len();
    let mut e = vec![0.0; n];
    let pad = (frame - hop) / 2;
    let mut s = 0;
    while s < n {
        let a0 = s.saturating_sub(pad);
        let a1 = (s + hop + pad).min(n);
        let fr = &x[a0..a1];
        let fb = &bad[a0..a1];
        let a = ar_fit_masked(fr, fb, p);
        let l = fr.len();
        for i in s..(s + hop).min(n) {
            let j = i - a0;
            let ef = if j >= p { Some(dot_back(&a, fr, j)) } else { None };
            let eb = if j + p < l { Some(dot_fwd(&a, fr, j)) } else { None };
            e[i] = match (ef, eb) {
                (Some(f), Some(b)) => (f * b).abs().sqrt(),
                (Some(f), None) => f.abs(),
                (None, Some(b)) => b.abs(),
                _ => 0.0,
            };
        }
        s += hop;
    }
    e
}

#[inline]
fn dot_back(a: &[f64], x: &[f64], j: usize) -> f64 {
    let mut s = 0.0;
    for (k, ak) in a.iter().enumerate() {
        s += ak * x[j - k];
    }
    s
}
#[inline]
fn dot_fwd(a: &[f64], x: &[f64], j: usize) -> f64 {
    let mut s = 0.0;
    for (k, ak) in a.iter().enumerate() {
        s += ak * x[j + k];
    }
    s
}

/// Robust scale per sub-block: median(|e|) over +-half samples, / 0.6745.
fn local_scale(e: &[f64], sub: usize, half: usize) -> Vec<f64> {
    let n = e.len();
    let nb = n.div_ceil(sub);
    let mut out = Vec::with_capacity(nb);
    let mut tmp: Vec<f64> = Vec::new();
    for b in 0..nb {
        let c = b * sub + sub / 2;
        let lo = c.saturating_sub(half);
        let hi = (c + half).min(n);
        tmp.clear();
        tmp.extend_from_slice(&e[lo..hi]);
        let m = tmp.len() / 2;
        let med = if tmp.is_empty() {
            0.0
        } else {
            *tmp.select_nth_unstable_by(m, |a, b| a.total_cmp(b)).1
        };
        out.push(med / 0.6745 + 1e-7);
    }
    out
}

fn dilate(m: &[bool], r: usize) -> Vec<bool> {
    let n = m.len();
    let mut out = vec![false; n];
    for (i, &v) in m.iter().enumerate() {
        if v {
            let a = i.saturating_sub(r);
            let b = (i + r + 1).min(n);
            out[a..b].fill(true);
        }
    }
    out
}

fn runs_of(m: &[bool]) -> Vec<(usize, usize)> {
    let mut runs = Vec::new();
    let mut i = 0;
    while i < m.len() {
        if m[i] {
            let a = i;
            while i < m.len() && m[i] {
                i += 1;
            }
            runs.push((a, i));
        } else {
            i += 1;
        }
    }
    runs
}

/// AR coefficients a (a[0] = 1). Uses the autocorrelation method when nothing is flagged,
/// otherwise the covariance method on rows that avoid flagged samples.
pub fn ar_fit_masked(x: &[f64], bad: &[bool], p: usize) -> Vec<f64> {
    let n = x.len();
    if !bad.iter().any(|&b| b) || n <= p {
        return ar_autocorr(x, p);
    }
    let mut gm = vec![0.0; p * p];
    let mut gv = vec![0.0; p];
    let mut rows = 0;
    let mut last_bad: isize = -1;
    for i in 0..n {
        if bad[i] {
            last_bad = i as isize;
        }
        if i < p || (i as isize - last_bad) <= p as isize {
            continue;
        }
        rows += 1;
        let y = x[i];
        for r in 0..p {
            let xr = x[i - 1 - r];
            gv[r] += xr * y;
            for c in 0..=r {
                gm[r * p + c] += xr * x[i - 1 - c];
            }
        }
    }
    if rows < 3 * p {
        let z: Vec<f64> = x.iter().zip(bad).map(|(&v, &b)| if b { 0.0 } else { v }).collect();
        return ar_autocorr(&z, p);
    }
    let mut tr = 0.0;
    for r in 0..p {
        for c in 0..r {
            gm[c * p + r] = gm[r * p + c];
        }
        tr += gm[r * p + r];
    }
    let ridge = 1e-3 * tr / p as f64 + 1e-12;
    for r in 0..p {
        gm[r * p + r] += ridge;
    }
    match cholesky_solve(&mut gm, &mut gv, p) {
        true => {
            let mut a = vec![1.0];
            a.extend(gv.iter().map(|c| -c));
            a
        }
        false => ar_autocorr(x, p),
    }
}

fn ar_autocorr(x: &[f64], p: usize) -> Vec<f64> {
    let n = x.len();
    let w: Vec<f64> = (0..n)
        .map(|i| {
            let h = 0.5 - 0.5 * (2.0 * std::f64::consts::PI * (i as f64 + 0.5) / n as f64).cos();
            x[i] * h
        })
        .collect();
    let mut r = vec![0.0; p + 1];
    for lag in 0..=p.min(n.saturating_sub(1)) {
        let mut s = 0.0;
        for i in lag..n {
            s += w[i] * w[i - lag];
        }
        r[lag] = s;
    }
    r[0] = r[0] * 1.0001 + 1e-12;
    levinson(&r, p)
}

/// Least-squares AR interpolation of the samples marked in `miss`.
/// Returns the segment with the missing samples replaced.
pub fn lsar_fill(seg: &[f64], miss: &[bool], p: usize) -> Option<Vec<f64>> {
    let n = seg.len();
    let unk: Vec<usize> = (0..n).filter(|&i| miss[i]).collect();
    let nu = unk.len();
    if nu == 0 || n < 2 * p + nu {
        return None;
    }
    let a = ar_fit_masked(seg, miss, p);
    // Autocorrelation of the AR filter.
    let mut ra = vec![0.0; p + 1];
    for lag in 0..=p {
        for k in lag..=p {
            ra[lag] += a[k] * a[k - lag];
        }
    }
    // Residual of the known part (unknowns set to zero).
    let xk: Vec<f64> = (0..n).map(|i| if miss[i] { 0.0 } else { seg[i] }).collect();
    let ek = |m: usize| -> f64 {
        // residual at time m (requires m >= p)
        let mut s = 0.0;
        for k in 0..=p {
            s += a[k] * xk[m - k];
        }
        s
    };
    // Regularisation: prediction-error variance over signal variance (Bayesian prior).
    let mut se = 0.0;
    let mut cnt = 0usize;
    let mut last_m: isize = -(p as isize) - 1;
    for m in 0..n {
        if miss[m] {
            last_m = m as isize;
        }
        if m >= p && (m as isize - last_m) > p as isize {
            let v = ek(m);
            se += v * v;
            cnt += 1;
        }
    }
    let known: Vec<f64> = (0..n).filter(|&i| !miss[i]).map(|i| seg[i]).collect();
    let sx = known.iter().map(|v| v * v).sum::<f64>() / known.len().max(1) as f64 + 1e-12;
    let lam = (se / cnt.max(1) as f64 + 1e-12) / sx;

    let mut mtx = vec![0.0; nu * nu];
    let mut rhs = vec![0.0; nu];
    for i in 0..nu {
        for j in 0..=i {
            let d = unk[i] - unk[j];
            if d <= p {
                let v = ra[d];
                mtx[i * nu + j] = v;
                mtx[j * nu + i] = v;
            }
        }
        mtx[i * nu + i] += lam;
        // b_i = -sum_m a[m-u_i] * ek(m), m in [u_i, u_i+p], m in [p, n)
        let u = unk[i];
        let mut b = 0.0;
        for m in u..(u + p + 1).min(n) {
            if m >= p {
                b += a[m - u] * ek(m);
            }
        }
        rhs[i] = -b;
    }
    if !cholesky_solve(&mut mtx, &mut rhs, nu) {
        return None;
    }
    let mut out = seg.to_vec();
    for (i, &u) in unk.iter().enumerate() {
        out[u] = rhs[i];
    }
    Some(out)
}
