//! Background-noise removal with DeepFilterNet3 (48 kHz, 10 ms frames).
use deep_filter_rt::tract::{DfParams, DfTract, RuntimeParams};
use ndarray::Array2;
use std::collections::VecDeque;

pub struct Denoiser {
    df: DfTract,
    ch: usize,
    hop: usize,
    inbuf: Array2<f32>,
    outbuf: Array2<f32>,
    fill: usize,
    queues: Vec<VecDeque<f32>>,
    atten_db: f32,
    pub enabled: bool,
}

impl Denoiser {
    pub const SAMPLE_RATE: f64 = 48000.0;

    pub fn new(channels: usize, atten_db: f32) -> anyhow::Result<Self> {
        let rp = RuntimeParams::default_with_ch(channels).with_atten_lim(atten_db);
        let df = DfTract::new(DfParams::default(), &rp)?;
        let hop = df.hop_size;
        let mut d = Self {
            ch: channels,
            hop,
            inbuf: Array2::zeros((channels, hop)),
            outbuf: Array2::zeros((channels, hop)),
            fill: 0,
            queues: vec![VecDeque::new(); channels],
            atten_db,
            enabled: true,
            df,
        };
        d.reset_queues();
        Ok(d)
    }

    fn reset_queues(&mut self) {
        for q in &mut self.queues {
            q.clear();
            q.extend(std::iter::repeat_n(0.0, self.hop));
        }
        self.fill = 0;
    }

    /// Total delay of the output against the input, in samples.
    pub fn latency(&self) -> usize {
        self.hop + self.df.delay()
    }

    /// Noise reduction amount in dB (0 = off; the audio still gets the same delay).
    pub fn set_atten_db(&mut self, db: f32) {
        let db = if self.enabled { db.max(0.0) } else { 0.0 };
        if (db - self.atten_db).abs() > 0.05 {
            self.atten_db = db;
            self.df.set_atten_lim(db);
        }
    }

    pub fn set_enabled(&mut self, on: bool) {
        self.enabled = on;
        let db = self.atten_db;
        self.atten_db = -1.0;
        self.set_atten_db(if on { db.max(0.0) } else { 0.0 });
    }

    pub fn reset(&mut self) {
        let db = self.atten_db.max(0.0);
        if let Ok(d) = Self::new(self.ch, db) {
            let en = self.enabled;
            *self = d;
            self.set_enabled(en);
        } else {
            self.reset_queues();
        }
    }

    /// One multichannel frame in/out (frame.len() == channels).
    pub fn process_frame(&mut self, frame: &mut [f32]) {
        for (c, s) in frame.iter().enumerate().take(self.ch) {
            self.inbuf[[c, self.fill]] = *s;
        }
        self.fill += 1;
        if self.fill == self.hop {
            self.fill = 0;
            if self.df.process(self.inbuf.view(), self.outbuf.view_mut()).is_err() {
                self.outbuf.fill(0.0);
            }
            for c in 0..self.ch {
                self.queues[c].extend(self.outbuf.row(c).iter().copied());
            }
        }
        for (c, s) in frame.iter_mut().enumerate().take(self.ch) {
            *s = self.queues[c].pop_front().unwrap_or(0.0);
        }
    }
}
