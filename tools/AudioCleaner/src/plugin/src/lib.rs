use bclean_core::{denoise::Denoiser, DeclickParams, Declicker};
use nih_plug::prelude::*;
use std::num::NonZeroU32;
use std::sync::Arc;

#[derive(Enum, Debug, PartialEq, Eq, Clone, Copy)]
enum Listen {
    #[name = "Cleaned audio"]
    Cleaned,
    #[name = "What gets removed"]
    Removed,
}

#[derive(Params)]
struct CleanerParams {
    #[id = "sens"]
    sensitivity: FloatParam,
    #[id = "declick"]
    declick: BoolParam,
    #[id = "listen"]
    listen: EnumParam<Listen>,
    #[id = "denoise"]
    denoise: BoolParam,
    #[id = "nr_db"]
    noise_db: FloatParam,
}

impl Default for CleanerParams {
    fn default() -> Self {
        Self {
            sensitivity: FloatParam::new("Click Sensitivity", 50.0, FloatRange::Linear { min: 0.0, max: 100.0 })
                .with_step_size(1.0)
                .with_unit(" %"),
            declick: BoolParam::new("De-click", true),
            listen: EnumParam::new("Listen", Listen::Cleaned),
            denoise: BoolParam::new("Noise Removal (48 kHz only)", false),
            noise_db: FloatParam::new("Noise Reduction Amount", 15.0, FloatRange::Linear { min: 0.0, max: 40.0 })
                .with_step_size(0.5)
                .with_unit(" dB"),
        }
    }
}

struct BennysCleaner {
    params: Arc<CleanerParams>,
    chans: Vec<Declicker>,
    dn: Option<Denoiser>,
    frame: Vec<f32>,
    dry: Vec<std::collections::VecDeque<f32>>,
    sr: f32,
}

impl Default for BennysCleaner {
    fn default() -> Self {
        Self { params: Arc::new(CleanerParams::default()), chans: Vec::new(), dn: None, frame: Vec::new(), dry: Vec::new(), sr: 48000.0 }
    }
}

impl Plugin for BennysCleaner {
    const NAME: &'static str = "Benny's Audio Cleaner";
    const VENDOR: &'static str = "Benny's Vegas Tools";
    const URL: &'static str = "";
    const EMAIL: &'static str = "";
    const VERSION: &'static str = env!("CARGO_PKG_VERSION");

    const AUDIO_IO_LAYOUTS: &'static [AudioIOLayout] = &[
        AudioIOLayout {
            main_input_channels: NonZeroU32::new(2),
            main_output_channels: NonZeroU32::new(2),
            ..AudioIOLayout::const_default()
        },
        AudioIOLayout {
            main_input_channels: NonZeroU32::new(1),
            main_output_channels: NonZeroU32::new(1),
            ..AudioIOLayout::const_default()
        },
    ];

    type SysExMessage = ();
    type BackgroundTask = ();

    fn params(&self) -> Arc<dyn Params> {
        self.params.clone()
    }

    fn initialize(
        &mut self,
        layout: &AudioIOLayout,
        buffer_config: &BufferConfig,
        context: &mut impl InitContext<Self>,
    ) -> bool {
        self.sr = buffer_config.sample_rate;
        let n = layout.main_output_channels.map(|c| c.get()).unwrap_or(2) as usize;
        let p = DeclickParams { sensitivity: self.params.sensitivity.value() as f64, ..Default::default() };
        self.chans = (0..n).map(|_| Declicker::new(self.sr as f64, p)).collect();
        self.frame = vec![0.0; n];
        // The noise model only runs at 48 kHz; at other rates the audio still gets the same
        // delay so the reported latency stays correct.
        self.dn = if (self.sr as f64 - Denoiser::SAMPLE_RATE).abs() < 1.0 {
            Denoiser::new(n, self.params.noise_db.value()).ok()
        } else {
            None
        };
        let dn_lat = self.dn.as_ref().map(|d| d.latency()).unwrap_or(0);
        let total = self.chans[0].latency() + dn_lat;
        // Delay line for "removed only" listening with noise removal on.
        self.dry = vec![std::collections::VecDeque::from(vec![0.0; dn_lat]); n];
        context.set_latency_samples(total as u32);
        true
    }

    fn reset(&mut self) {
        for c in &mut self.chans {
            c.reset();
        }
        if let Some(d) = self.dn.as_mut() {
            d.reset();
        }
        for q in &mut self.dry {
            let l = q.len();
            q.clear();
            q.extend(std::iter::repeat_n(0.0, l));
        }
    }

    fn process(
        &mut self,
        buffer: &mut Buffer,
        _aux: &mut AuxiliaryBuffers,
        _context: &mut impl ProcessContext<Self>,
    ) -> ProcessStatus {
        let sens = self.params.sensitivity.value() as f64;
        let on = self.params.declick.value();
        let delta = self.params.listen.value() == Listen::Removed;
        for d in &mut self.chans {
            d.set_sensitivity(sens);
            d.set_enabled(on);
        }
        let dn_on = self.params.denoise.value();
        if let Some(d) = self.dn.as_mut() {
            d.set_enabled(dn_on);
            d.set_atten_db(self.params.noise_db.value());
        }
        let n = self.chans.len();
        for mut frame in buffer.iter_samples() {
            let mut origs = [0f32; 2];
            for (i, s) in frame.iter_mut().enumerate().take(n) {
                let (clean, orig) = self.chans[i].process(*s);
                self.frame[i] = clean;
                origs[i] = orig;
            }
            if let Some(d) = self.dn.as_mut() {
                d.process_frame(&mut self.frame);
                for i in 0..n {
                    self.dry[i].push_back(origs[i]);
                    origs[i] = self.dry[i].pop_front().unwrap_or(0.0);
                }
            }
            for (i, s) in frame.iter_mut().enumerate().take(n) {
                *s = if delta { origs[i] - self.frame[i] } else { self.frame[i] };
            }
        }
        ProcessStatus::Normal
    }
}

impl Vst3Plugin for BennysCleaner {
    const VST3_CLASS_ID: [u8; 16] = *b"BennyAudClean001";
    const VST3_SUBCATEGORIES: &'static [Vst3SubCategory] = &[Vst3SubCategory::Fx, Vst3SubCategory::Restoration];
}

nih_export_vst3!(BennysCleaner);
