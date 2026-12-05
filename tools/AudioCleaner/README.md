# Benny's Audio Cleaner (for Adobe Audition)

A VST3 effect that removes mouth clicks, lip smacks and other short clicks, plus optional
AI background-noise removal. It ships in the Benny's VEGAS Tools installer.

## Installing into Audition / Premiere

Adobe apps only look for VST3 plug-ins in the system folder `C:\Program Files\Common Files\VST3`
(their custom plug-in folders are VST2-only, see
[Adobe's docs](https://helpx.adobe.com/audition/using/adding-third-party-plug-ins.html)).
That folder needs admin rights, so:

- The installer has a checkbox, **Install the Audition/Premiere audio plug-in**. Leave it ticked
  and approve the admin prompt.
- After an update, or if you skipped it, the Benny's VEGAS Tools app shows a blue
  **Install plug-in** banner. Click it and approve the admin prompt.
- Uninstalling Benny's VEGAS Tools removes it again (one more admin prompt).

Then restart Audition. If the effect doesn't show up, open **Effects > Audio Plug-In Manager**
and click **Scan for Plug-Ins**. It appears under **Effects > Restoration** (or **Effects > VST3**)
as **Benny's Audio Cleaner**.

A copy of the plug-in also stays in `%LOCALAPPDATA%\BennysVegasTools\AudioCleaner\VST3\`, which is
what the app copies from.

## Using it

Open the voice clip in the Waveform editor, select the part to clean (or nothing for the whole
file), open the effect, preview, then press **Apply**.

| Setting | What it does |
|---|---|
| De-click | On by default. |
| Click Sensitivity | 50 % is the starting point. Raise it if clicks are left behind, lower it if speech sounds touched (listen to the S, T and K sounds). |
| Listen | Set it to **What gets removed** while you tune. You should hear only clicks and noise, never words. If you hear bits of words, lower the sensitivity or the noise amount. |
| Noise Removal | Off by default. Removes steady background noise (fans, hiss, room tone) with DeepFilterNet3. Works only on 48 kHz audio. |
| Noise Reduction Amount | How far noise is pushed down, in dB. 10 to 20 dB keeps the voice natural, and 40 dB removes nearly all of it. |

## Why it sounds better than the old declicker

The old script found clicks by looking for big jumps between samples and replaced them with a
straight line. S and T sounds also have big jumps, so they got flattened, and a straight line
across a click leaves a dull gap.

This one predicts each sample from the audio around it (a linear-prediction model). Speech is
predictable and clicks are not, so S and T sounds stay untouched. Each click is then rebuilt so
the waveform carries on naturally from both sides, instead of being muted or smoothed.

## Batch / command line

`bclean_cli.exe in.wav out.wav [sensitivity] [--denoise 15] [--delta] [--no-declick]`
writes a 32-bit float WAV. `--delta` writes only what was removed.

## Building

`build.ps1` (run by the release workflow) needs Rust. Source is in `src/`:
`core` (DSP), `plugin` (VST3 via nih-plug), `cli`, `xtask` (bundler).

License note: the VST3 bindings that nih-plug uses are GPLv3, so the plugin is GPLv3.
DeepFilterNet3 (through the `deep-filter-rt` crate) is MIT/Apache-2.0.
