use bclean_core::{denoise::Denoiser, DeclickParams, Declicker};
use std::time::Instant;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 3 {
        eprintln!("usage: bclean_cli in.wav out.wav [sensitivity 0-100] [--delta]");
        std::process::exit(2);
    }
    let sens: f64 = args.get(3).and_then(|s| s.parse().ok()).unwrap_or(50.0);
    let delta = args.iter().any(|a| a == "--delta");
    let dn_db: Option<f32> = args.iter().position(|a| a == "--denoise").and_then(|i| args.get(i + 1)).and_then(|s| s.parse().ok());
    let no_declick = args.iter().any(|a| a == "--no-declick");
    let mut rd = hound::WavReader::open(&args[1]).expect("open input");
    let spec = rd.spec();
    let ch = spec.channels as usize;
    let samples: Vec<f32> = match spec.sample_format {
        hound::SampleFormat::Float => rd.samples::<f32>().map(|s| s.unwrap()).collect(),
        hound::SampleFormat::Int => {
            let sc = (1i64 << (spec.bits_per_sample - 1)) as f32;
            rd.samples::<i32>().map(|s| s.unwrap() as f32 / sc).collect()
        }
    };
    let frames = samples.len() / ch;
    let params = DeclickParams { sensitivity: sens, ..Default::default() };
    let mut dc: Vec<Declicker> = (0..ch).map(|_| Declicker::new(spec.sample_rate as f64, params)).collect();
    for d in &mut dc { d.set_enabled(!no_declick); }
    let mut dn = dn_db.map(|db| Denoiser::new(ch, db).expect("model"));
    let lat = dc[0].latency() + dn.as_ref().map(|d| d.latency()).unwrap_or(0);
    let t = Instant::now();
    let mut out = vec![0f32; samples.len()];
    for f in 0..frames + lat {
        let mut fr = vec![0f32; ch];
        for c in 0..ch {
            let x = if f < frames { samples[f * ch + c] } else { 0.0 };
            fr[c] = dc[c].process_sample(x, delta);
        }
        if let Some(d) = dn.as_mut() { d.process_frame(&mut fr); }
        if f >= lat {
            for c in 0..ch { out[(f - lat) * ch + c] = fr[c]; }
        }
    }
    let el = t.elapsed().as_secs_f64();
    let dur = frames as f64 / spec.sample_rate as f64;
    eprintln!(
        "{:.1}s audio in {:.2}s ({:.0}x realtime), latency {} samples, clicks repaired: {:?}",
        dur, el, dur / el, lat,
        dc.iter().map(|d| d.stats_clicks).collect::<Vec<_>>()
    );
    let os = hound::WavSpec { channels: spec.channels, sample_rate: spec.sample_rate, bits_per_sample: 32, sample_format: hound::SampleFormat::Float };
    let mut w = hound::WavWriter::create(&args[2], os).unwrap();
    for s in out {
        w.write_sample(s).unwrap();
    }
    w.finalize().unwrap();
}
