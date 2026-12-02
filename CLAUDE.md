# SheikzAmpMod — Project Brief

This file holds the full plan agreed with the owner before development. Read it at the start of every session and keep it updated when decisions change.

## What the app is

**SheikzAmpMod** is a Windows desktop app (a from-scratch rebuild of the owner's older app "SheikzAmp"). It has two independent voice features:

1. **Amplifier**: makes the voice (and Voicemod soundboard audio) as loud as digitally possible while staying clear and intelligible.
2. **Girl Voice**: changes the voice to a girl voice using classic DSP (pitch + formant shifting). **No AI voice conversion in this app** (that will be a separate app later).

The processed audio is sent to other apps (Discord, games) as a microphone through VB-Cable.

## Owner's hardware and audio chain

- Windows PC, NVIDIA RTX 4050 (not needed for this app; everything here runs on CPU).
- Mic: headphone mic → **Voicemod** (voice effects + soundboard) → SheikzAmpMod → **VB-Cable**.

Signal flow:

1. Capture from the selected input device (normally "Microphone (Voicemod Virtual Audio Device)").
2. Process according to the toggles:
   - Amplifier only → amplified voice
   - Girl Voice only → girl voice at normal loudness
   - Both on → Girl Voice first, then Amplifier
   - Both off → clean passthrough
3. Render to **CABLE Input** (VB-Cable playback device).
4. Other apps use **CABLE Output** (VB-Cable recording device) as their mic.
5. Optional self-hear: the final processed signal is also played to the selected headphones.

## Features

### Auto mic switching
- On **Start**: read the current Windows default recording device (both the Console/Multimedia role and the Communications role), save their IDs, then set **CABLE Output** as default for both roles.
- On **Stop**: restore the saved devices. The owner does **not** want to pick a mic; it is fully automatic.
- On app close, and after a crash: always restore. Write a small state file while running; if the app starts and finds that file, restore the saved defaults before doing anything else.
- Windows has no official public API for this; use the undocumented `IPolicyConfig` COM interface (same approach as SoundVolumeView / AudioDeviceCmdlets).

### Self-hear
- Dropdown to choose the output device + on/off toggle.
- Plays exactly the final signal that goes into VB-Cable, so the owner hears what others hear.
- Goes only to the headphones, never back into the cable.
- **Separate volume cap** (default around -12 dB relative to the cable output) because the amplified signal can damage hearing at full level.

### Amplifier card
- On/off toggle + one intensity slider. **No "Max Loud" or "Radio Tone" options.**
- Goal: a quiet voice should come out massive on the receiver side, and every word must stay understandable ("I am happy" must still clearly sound like "I am happy"). Some background noise is acceptable.
- Must handle Voicemod soundboard audio (music, effects) without cutting or distorting it. The old app failed here because it used fixed gain, so already-loud soundboard clips clipped hard.

Processing chain (slider controls how hard stages 3–5 push):
1. **Low-cut** around 60–80 Hz (rumble/hum only; keep it full-range so soundboard music and bass survive).
2. **Gentle gate/expander**: threshold low, slow release (~200–400 ms), so fades and soundboard tails are never chopped. Only closes in real silence.
3. **Adaptive gain / upward leveling**: bring every input up to near full scale. A quiet voice gets a huge boost; an already-loud soundboard clip gets little. Never multiply everything by one fixed gain.
4. **Loudness focus**: gentle presence boost around 2–4 kHz (ears are most sensitive there, and speech clarity lives there). Keep it moderate so music doesn't turn thin.
5. **Multiband soft saturation** for an aggressive "unreal" edge without turning consonants into crackle.
6. **Lookahead limiter** (a few ms), ceiling about -0.3 dBFS, so peaks like explosions never hard-clip.

Physics notes the owner has accepted:
- Digital audio has a hard ceiling; "infinite amplification" means maximizing loudness under that ceiling. More gain past it only adds distortion.
- The receiver's volume slider is applied on their device; no signal can override it.

### Girl Voice card
- On/off toggle + slider (subtle → full).
- Classic DSP: pitch shift + formant shift + tone shaping. Raising pitch alone sounds like a chipmunk; the formant shift is what makes it read as female.
- The owner's natural pitch is around **98 Hz** (deep), so the target is roughly 2.5–3.1× pitch.
- The sound will be fine-tuned **by hand after the app is built**, while testing live.

Starting presets (tested offline with the WORLD vocoder on the owner's voice note; the owner said this set was okay). Realtime results will differ, so treat these as a starting point:

| Preset | Pitch ratio | Approx. pitch | Formant scale | Intonation expand | Breathiness (>3 kHz) | Low cut | Chest cut (~350 Hz) | Presence 2.5–5 kHz | Air 7–11 kHz |
|---|---|---|---|---|---|---|---|---|---|
| A young woman | 2.5 | 246 Hz | 1.30 | 1.25 | +0.05 | 200 Hz | -5 dB | +4 dB | +3 dB |
| B cute girl | 2.8 | 275 Hz | 1.40 | 1.40 | +0.10 | 220 Hz | -6 dB | +5 dB | +4 dB |
| C anime cute | 3.1 | 305 Hz | 1.50 | 1.50 | +0.12 | 250 Hz | -7 dB | +6 dB | +5 dB |
| D soft breathy | 2.7 | 265 Hz | 1.38 | 1.30 | +0.20 | 220 Hz | -6 dB | +3 dB | +6 dB |

Notes:
- "Intonation expand" means `new_f0 = median * ratio * (f0 / median) ^ expand`, which makes the voice bouncier. Optional in realtime if pitch tracking is too costly.
- Suggested slider mapping: 0 = off-ish, middle ≈ A/B, 100 ≈ C. Expose the preset values in a config file so they can be tuned without rebuilding.
- Decided: Girl Voice processes Voicemod's mixed output as-is, so soundboard sounds also get pitch-shifted when it's on. The owner is fine with this; no separate raw-mic input is needed.
- Light noise reduction **before** pitch shifting helped offline (otherwise office noise gets pitched into whistly hiss).

### Both toggles
- Independent and manual. Turning one on never turns the other off.

### Start / Stop and status bar
- Big Start button (switches mic + starts audio); becomes Stop while running.
- Status bar shows running state and the active system mic (e.g. "RUNNING · MIC: VB-CABLE"), plus any error (device missing, VB-Cable not installed, etc.).

## UI

- Name: **SheikzAmpMod** (title bar, logo, taskbar).
- **Cyan and black** finish: black/near-black background, cyan neon glow and accents.
- Same layout style as the old SheikzAmp app (screenshot: `docs/old-ui.png` if the owner adds it): logo at the top with side taglines, decorative side artwork, stacked rounded cards, big glowing Start button, status bar at the bottom, version and "MADE BY SHEIKZ" footer.
- Cards, top to bottom: Input Microphone, Self-Hear Speaker (with toggle), Amplification (toggle + slider, big cyan value on the right), Girl Voice (same style as Amplification), Start button, status bar.
- Tighten spacing so everything fits without scrolling at the default size.
- Standard window features: title bar with icon and name, minimize, maximize, close, resizable and draggable, layout adapts to size, taskbar icon, Alt+Tab.
- Suggested (not yet confirmed by owner): remember device choices, slider values and window size between launches.

## Suggested tech stack

- **C# / .NET 8, WPF** for the UI (good for the neon styling and native Windows behavior).
- **NAudio** with **WASAPI shared mode** for capture/render, small buffers (~10 ms), 48 kHz throughout, clean resampling if a device differs.
- `IPolicyConfig` COM interop for default device switching.
- Girl voice realtime pitch + formant shift: **Rubber Band Library v3** (realtime mode, `setPitchScale` + `setFormantScale`) via P/Invoke is the quickest route. Note it is GPL (fine for personal use; check before distributing). Alternative: custom PSOLA/phase vocoder with cepstral envelope warping.
- Amplifier DSP written in C#.

Stack confirmed by the owner: C# / .NET 8 WPF + NAudio. Source lives in `src/SheikzAmpMod/`. Build: `dotnet build` in that folder (.NET 8 SDK installed 2026-11-30; open a new terminal or use `C:\Program Files\dotnet\dotnet.exe` if `dotnet` isn't on PATH).

## Progress

- Step 1 done: WPF shell (theme in `Theme.xaml`, layout in `MainWindow.xaml`), builds and runs, matches old UI style. Controls are not wired to audio yet (device combos hold placeholder entries; Start only flips the status text).
- Step 2 done: real device lists (`Audio/DeviceCatalog.cs`; input list hides CABLE Output, self-hear list hides CABLE Input to avoid loops), and passthrough input → CABLE Input (`Audio/AudioEngine.cs`: WASAPI shared, 10 ms buffers with fallback, 80 ms max ring buffer in `Audio/AudioRing.cs`, converts to 48 kHz stereo float). Start/Stop is wired; errors show in the status bar and are logged to `%LOCALAPPDATA%\SheikzAmpMod\log.txt`. Verified with an injected test tone: 0.3 peak arrived on CABLE Output cleanly. End-to-end latency not measured yet.
- Gotcha: NAudio's `SampleToWaveProvider` passes a byte[] reinterpreted as float[]; custom `ISampleProvider.Read` must use element loops, not `Array.Copy`/`Array.Clear`.
- Not yet done: self-hear output (combo is listed but not wired), saved settings, default-mic switching.
- Step 3 done: auto default-mic switching (`Audio/PolicyConfig.cs` = IPolicyConfig COM interop, `Audio/DefaultMicManager.cs`). Start: audio starts first, then CABLE Output becomes default for Console + Multimedia + Communications. State file `%LOCALAPPDATA%\SheikzAmpMod\mic-state.json` is written BEFORE changing anything. Restore happens on Stop, window close, audio fault, unhandled exceptions, session end, and at next startup if the state file is found (crash/kill). A role is only restored if it still points at the cable (a manual change by the user is respected); the cable is never recorded as the "original" mic. Verified on the owner's PC: normal stop, window close while running, and hard kill + relaunch all restored Voicemod.
- Step 4 done: self-hear. `TapSampleProvider` (last stage, copies exactly what goes to the cable into its own ring) → `GainSampleProvider` (volume cap, -40..0 dB, default -12 dB, never above the cable level) → separate WASAPI output on the chosen headphones (`Audio/SelfHearProviders.cs`, self-hear section in `Audio/AudioEngine.cs`). Toggle, device and volume apply live while running; any VB-Cable endpoint is refused/hidden; a self-hear failure turns the toggle off and shows an error but the cable output keeps running. Volume slider added to the Self-Hear card (UI polish still pending). Verified in-app: -12/-24/0 dB gave exactly 0.0502/0.0126/0.2 for a 0.2 tone. Note: a Windows loopback probe on the Realtek headphones read higher than expected (driver effects / other audio), so don't trust loopback peaks for level checks.
- Test tip: temporary tone injection (an env var that feeds a sine into the capture ring and ignores the mic) was the way to test without speaking; it has been removed from the code.
- Step 5 done: Amplifier (`Audio/Dsp/Biquad.cs`, `Audio/Dsp/AmplifierProcessor.cs`; all non-slider constants live in `AmplifierSettings`). Chain: low-cut 70 Hz → gentle gate (open -56 dB / close -62 dB, 120 ms hold, -30 dB depth, ~130 ms release) → adaptive gain (RMS leveling, gain 0..+12..48 dB by slider, never turns material down, boost tapers near the gate threshold so fades still fade, gain relaxes in silence instead of pumping noise) → presence +1..+5 dB @ 3 kHz → 3-band (250 Hz / 3 kHz, LR4) tanh saturation that only engages in proportion to how much boost was needed (loud soundboard stays clean; consonant band gets half the drive) → 3 ms lookahead limiter, ceiling -0.3 dBFS. Slider = one intensity value (0..1). Sits after the 48 kHz stereo conform and before the self-hear tap, so self-hear hears it. Runs continuously; the on/off toggle crossfades to a delay-matched dry copy (bit-exact bypass, +3 ms latency even when off). Offline results (synthetic): quiet speech -40 dBFS RMS → -31 / -21 / -13 dBFS at 0 / 50 / 100 %; loud music-like clip within ±1 dB of input; THD of loud tones ≈ none; silence stays < -87 dBFS; peaks exactly at the ceiling; ~1.8% of one core. NOT yet judged by ear on real voice/soundboard: expect to tune `AmplifierSettings` and the slider mapping (target level, max gain, drive) in `Read()` by hand.
- AMP RETUNE (owner feedback: "doesn't amplify, we are badly shouting, no limitation, no cap"): the slider now maps to brutal loudness; this SUPERSEDES the step 5 numbers above where they conflict. In `AmplifierProcessor.Read`: max gain 24..80 dB, leveling target -20..-3 dB (mean-square), peak overdrive into the saturator 6..26 dB, saturation drive 1.5..10 with an always-on floor (0.9·s²) so even loud input gets crushed at high settings, presence +2..+8 dB, limiter ceiling -0.1 dBFS / 50 ms release. Offline: any voice (-30/-20/-12 dBFS in) → ≈ -5.8 dBFS RMS with peaks at the ceiling at 100 %; 50 % → -9..-12. THD at 100 % ≈ -11 dB (deliberately crushed). Owner's priority is loudness over cleanliness; the "clean soundboard" behaviour now only holds at low slider values.
- AMP RETUNE 2 (owner: "increase the amplification again"): slider curve s = amount^0.7 (50 % acts like ~62 %), leveling target up to 0 dB mean-square, plus a "loudness maximizer" (full-band tanh clipper, drive 1..8, `Maximize()`) just before the limiter. Crunch stages (saturation + maximizer) are scaled by gate openness so pauses stay quiet. Offline: any voice → ≈ -4 dBFS RMS at 50 %, ≈ -0.8 dBFS RMS at 75–100 % (square-wave loud, peaks at -0.1 dBFS ceiling), pause noise < -90 dBFS, THD ≈ -7 dB at 100 %. This is the physical limit of digital audio; further loudness can only come from receiver-side volume.
- AMP RETUNE 3 (owner: "there is boom"): interpreted as low-end boom (owner's voice is ~98 Hz). Low-cut is now 4th-order and slider-dependent (70 Hz at 0 % → 170 Hz at 100 %), plus a peaking cut at 230 Hz (-1 → -7 dB), both BEFORE the gate/AGC so thumps/plosives don't drive the gain or the clipper; low-band saturation share 0.6 → 0.3. Offline: energy below 150 Hz went from ≈ -8..-11 dB to ≈ -18..-24 dB of total, loudness unchanged. If the owner meant something else by "boom" (limiter pumping, clipping thump, room echo), revisit: candidates are `LimiterReleaseMs`, `AgcAttackMs/ReleaseMs`, `Maximize` drive. The slider-dependent values live in `AmplifierProcessor.Read`.
- AMP NOISE FIX (owner: "noise has increased"; owner allowed fixing confirmed errors as long as loudness does not go down): root cause = the normalised-tanh saturator + maximizer had a small-signal gain up to ~10x EACH, boosting noise/word gaps as much as speech (plus gain crept up in pauses and the gate was weak: -30 dB, slow). Fixes in `AmplifierProcessor`: (1) `KneeClip` is now a level-aware "crush": unity gain below ~0.02 amplitude, ramping (smoothstep to 0.11) to q× gain, then tanh — speech is hit hard, noise-level signal untouched; (2) gate hold 120→40 ms, depth -30→-50 dB, release 130→60 ms, idle gain fraction 0.5→0.25; (3) AGC gain only CLIMBS while the level is > `ClimbAboveGateDb` (10) above the gate-close threshold; (4) leveling target is now -20 + 24·s dB to keep loudness. Offline loudness vs before the fix: equal within 0.2 dB for -30/-20/-12 dBFS voices at 25/50/75/100 % (-0.5..-0.6 dBFS RMS at 100 %); a very quiet -40 dBFS voice at 100 % is 0.6 dB lower. Pause noise with a -65 dBFS mic at 100 %: -11 → -39 dBFS (speech-to-noise 10 → 39 dB). KNOWN LIMIT: if the real mic noise sits above the gate threshold (about -56 dBFS) the gate never closes and noise is amplified with the speech (e.g. -60 dBFS noise at 100 % → pause noise -24 dBFS); a noise-floor-adaptive gate or a spectral noise suppressor would be the next step. The test harness used for all this lives only in the session scratchpad (synthetic voice/noise signals), not in the repo.
- NOISE CLEANER (owner: soundboard clips played through the mic can be noisy; "resolve that"): new first stage in the chain: conform → NoiseCleaner → Girl Voice → Amplifier → self-hear tap → cable. `Audio/Dsp/NoiseCleaner.cs`: 512-point STFT (75 % overlap), decision-directed Wiener gain, minimum-statistics noise floor (≈1.4 s memory) min-filtered across ±6 bins so narrow tonal peaks (sustained notes, horns) are never treated as noise; strength slider = max attenuation 6..24 dB (default 50 % → ~-15 dB cap, measured ≈ -9 dB real hiss reduction; 100 % ≈ -14 dB); +10.7 ms delay when on, true zero-delay passthrough when off (analysis keeps running so the estimate is warm; 25 ms crossfade). UI: "NOISE CLEANER" card (toggle + slider) below Girl Voice; its on/off AND slider ARE remembered (default on, 50 %). Key finding: the Amplifier's leveling used to boost hiss in clip gaps all the way to full scale (hiss -40 dBFS → -1 dBFS at 100 %), so the cleaner exposes `NoiseRmsOut` (calibrated noise RMS after cleaning, ±1 dB) and `AmplifierProcessor.NoiseFloorSource` uses it: gate opens at 8× / closes at 5.5× that noise RMS (never above -30 / -34 dBFS, static -56/-62 stay as minimum) and the boost tapers off toward it. Offline results (synthetic): clean speech/music/sustained tones unchanged (≤0.1 dB); speech with hiss unchanged level (-0.0..-0.5 dB); noisy clip at Amplifier 100 %: gap hiss -1 dBFS → -36 (adaptive gate only) → -83 dBFS (with cleaner), music stays -0.3 dBFS; voice loudness through the whole chain equal or higher with the cleaner on. LIMITS: only steady/broadband noise (hiss, fan, tape); crackle/clicks/wind bursts are NOT removed; in SHORT pauses between words the gate has not closed yet, so some noise remains at Amplifier 100 %; a very noisy mic (above ~-30 dBFS) can be treated as signal. Test harnesses are in the session scratchpad only.
- GIRL VOICE FIX (owner: "robotic / metallic / chipmunk"): two confirmed bugs fixed, found by measurement. (1) FORMANT SETTING WAS IGNORED: Rubber Band's live shifter only applies `setFormantScale` when the shifter is created with `OptionFormantPreserved`; without it the formants simply followed the pitch (spectral centroid identical for formant 1.0/1.3/1.5) = chipmunk. Now created with `OptionFormantPreserved` and `RubberBandLive.SetScales(pitch, formantNet)` passes `formant/pitch` (Rubber Band's net formant shift = scale × pitch ratio; verified: centroid ×1.25 for formant 1.3 at pitch 1.0 and 2.0, formants stay put at pitch ×2 / formant 1.0). So `formantScale` in girlvoice.json now means the NET formant ratio vs the original voice (1.3 = formants 30 % higher). (2) BREATHINESS WAS ~10 dB TOO LOUD: noise was scaled by the whole-voice level, so the >3 kHz band became mostly noise (harmonic clarity 49 → 24 dB). Now the added noise has `breathiness` × the POWER of the voice's own >3 kHz band (calibrated: +0.21/+0.42/+0.80 dB at 0.05/0.10/0.20; clarity ≈ 35 dB at 0.10). Also: air boost trimmed (A 3→1.5, B 4→2, C 5→2.5, D 6→3 dB). `girlvoice.json` now has a `version` (2); an older file is backed up as `girlvoice.json.old` and replaced by the new defaults. Unchanged: pitch accuracy exact (98 → 244.9/274.3/303.8 Hz), latency 55–84 ms, no toggle clicks, ~3.5 % of a core. Window short vs medium made no measurable difference (medium only adds ~10 ms). NOT verified by ear. If it is still robotic, likely remaining causes: the high pitch ratios themselves (2.5–3.1×; try lower values in the json curve), the Noise Cleaner or the Amplifier crush stacked on top (turn them off to compare), or unvoiced sounds (S/T) being shifted.
- GIRL SINGER MODE (owner: "robotic feel is there... make it like girl singers, they use multiple pitches"): the monotone constant-ratio shift was the robotic part, so Girl Voice now follows the speaker's pitch live and adds singer features. New files: `Audio/Dsp/PitchTracker.cs` (YIN on a 12 kHz copy, 70–420 Hz, median-of-3; exact on steady pitches, follows 90→180 Hz/s glides, no octave errors, ~0.1–1 % CPU; gives up in heavy noise → falls back to plain shifting), `Audio/Dsp/Reverb.cs` (Freeverb-style), and `GirlVoiceProcessor` rebuilt: stereo, several Rubber Band voices. (1) INTONATION EXPAND (was "reserved" before) is now real: f0_out = avg·ratio·(f0/avg)^expand with the preset's `intonationExpand` (avg = slow running median of the speaker's log-f0; deviations clamped 0.6–1.7×); measured pitch-swing ratio 1.24 with Singer off (preset A expand 1.25), 1.47 with Singer on. (2) SINGER switch on the Girl Voice card (default ON, remembered in settings.json as `GirlSinger`; engine `SetGirlSinger`): extra expansion (`ExpandBoost` 1.4× on (expand-1)), VIBRATO ±35 cents @ 5.6 Hz only on held sounds (starts after 250 ms, ramps in 350 ms; measured ≈28 cents), LAYERED VOICES from `Singer.Voices` in girlvoice.json (defaults: double -12 cents/-8 dB/14 ms hard-left, double +12 cents/-8 dB/22 ms hard-right, backing voice -5 semitones/-14 dB/9 ms centre; each can be disabled or edited; power-normalised so level changes only -0.2 dB; L/R correlation 0.80), and REVERB (`ReverbMix` 0.08, room 0.75, damp 0.45; tail < 1 s). Singer features fade in/out over ~100 ms without clicks. Config `version` is now 3 (older file backed up as `girlvoice.json.old`). Cost: each Rubber Band voice ≈ 6 % of a core; live app with noise cleaner + Girl Voice (singer, 4 voices) + Amplifier ≈ 34 % of one core (16 % with Singer off). If the render thread ever glitches on a busy PC: disable voices in `Singer.Voices` (`"enabled": false`). NOT verified by ear. Levers if it sounds wrong: `expandBoost`/`intonationExpand` (too wild/too flat), `vibratoCents` (0 = none), voices' `gainDb`/`cents`, `reverbMix` (0 = dry).
- ECHO MODE for the Amplifier (owner: "additional mode for the amplifier that is echo ... to increase irritation, use it with amp so the sound is heard everywhere"): `Audio/Dsp/EchoProcessor.cs` (+ `EchoSettings`), a separate stage AFTER the Amplifier (chain: conform → NoiseCleaner → Girl Voice → Amplifier → Echo → self-hear tap → cable), so echoes are as loud as the amplified voice. Loud stereo PING-PONG echo (280 ms, feedback 0.35→0.68 by strength, low/high-passed in the loop) + two early slaps (90/170 ms) + a long Freeverb wash (room 0.95), echo level 0.45→0.95 of the dry voice, all scaled by the AMPLIFICATION slider (no separate slider). UI: "ECHO" switch next to AMPLIFICATION on the Amplification card (tooltip), NOT remembered (always starts off); works with the Amplifier on or off. Key finding: adding anything to the brick-walled amplifier output and clipping the sum lowers the voice's own level (a disturbed near-square wave clips back asymmetrically): ~-0.9 dB with light ducking. So the echo is DUCKED hard (`DuckAmount` 0.9) while the dry voice is hot (it swells into word gaps and pauses): voice level change -0.2…-0.4 dB, peaks still -0.1 dBFS; the echo is only soft-clipped (knee 0.95) so it can never exceed full scale. Offline (Amplifier 100 %, 3 s of speech then silence): tail after the voice stops ≈ -2 dBFS at 0.5 s, -15 dBFS at 2 s, -40 dBFS at ~4.5 s; tail L/R correlation 0.76; off = bit-exact passthrough, tail fades in ~0.35 s after switching off; no clicks; ~0.3 % of a core (app total with Amp 100 % + echo ≈ 6 %). Lever: `EchoSettings` constants (delay, feedback, mix, wash, duck). NOT verified by ear.
- Step 6 done: Girl Voice. Rubber Band v4.0.0 `RubberBandLiveShifter` (GPL v2+, see `native/rubberband/README.md`) wrapped by our own `native/rubberband/rbwrap.cpp` → `rbwrap.dll` (x64, static CRT; rebuild with `native/rubberband/build.ps1`; csproj copies the DLL to the output). C# side: `Audio/Dsp/RubberBandLive.cs` (P/Invoke), `Audio/Dsp/GirlVoiceConfig.cs` (presets + slider curve), `Audio/Dsp/GirlVoiceProcessor.cs`. Chain order in `AudioEngine.Start`: conform → Girl Voice → Amplifier → self-hear tap → cable. Processes the mono mix at 48 kHz, 512-frame blocks, explicit formant scale; then tone shaping (low-cut, chest cut 350 Hz, presence 3.5 kHz, air 9 kHz, breathiness = noise >3 kHz riding the voice envelope). **Tuning without rebuilding: `girlvoice.json` next to the exe (`bin/.../girlvoice.json`, written on first run; read at each Start).** It holds the presets A/B/C/D (+ `neutral`) and the slider `curve` (default: 0 = neutral, 35 % = A, 70 % = B, 100 % = C; 50 % sits between A and B; to try D put it in the curve). Off = true passthrough, zero added delay; on = crossfade (≈25 ms) after the shifter primes. Measured: output pitch exact (98 Hz → 244.9 / 274.3 / 303.8 Hz), shifter ≈ 5 % of a core, whole chain ≈ 6.5 % of a core in the app, **added latency while on ≈ 55–85 ms** (shifter start delay grows with pitch ratio; `WindowMedium` in the json adds ~10 ms more). No clicks at toggles. If `rbwrap.dll` is missing the toggle switches itself off with an error and everything else keeps working.
- Not implemented from the Girl Voice notes: light noise reduction BEFORE the pitch shift (the owner's Voicemod mic is digitally quiet, about -84 dBFS, so skipped for now; add if office noise gets pitched into hiss) and `intonationExpand` (kept in the json, ignored). NOT yet judged by ear: all values are starting points to be tuned live.
- Step 7 done (partly): settings are remembered in `%LOCALAPPDATA%\SheikzAmpMod\settings.json` (`AppSettings.cs`): input/self-hear devices, self-hear on/off + volume, Amplifier and Girl Voice SLIDER positions, window size/position/maximized. Amplifier and Girl Voice ON/OFF are intentionally NOT remembered (always start off). Published build: `dist\SheikzAmpMod\SheikzAmpMod.exe` (self-contained win-x64, ~160 MB folder, includes `rbwrap.dll`; re-create with `dotnet publish src\SheikzAmpMod\SheikzAmpMod.csproj -c Release -r win-x64 --self-contained true -o dist\SheikzAmpMod`). `dist/` is git-ignored.
- Still open: real artwork (UI uses vector stand-ins; owner can drop images in), tuning by ear (Amplifier `AmplifierSettings`/slider mapping, `girlvoice.json`), light noise reduction before Girl Voice, commit to git (nothing committed yet), installer/distribution (GPL!).

## External settings (set manually by the owner, not changed by the app)

Windows (Sound control panel):
- Headphone mic, Voicemod mic, CABLE Output, CABLE Input: same format, 48000 Hz.
- "Allow applications to take exclusive control": off on those devices.
- Communications tab: "Do nothing".

Voicemod (owner's current setup):
- Mic input 200 (lower to ~170–180 if the meter hits the top; the voice note showed slight clipping).
- Background Noise Reduction off, Noise Gate off.
- Bypass System Audio Processing **off** (turning it on added noise on the owner's mic).
- Voices → Voicemod 100, Sounds → Voicemod 100 (drop Sounds to 80 if clips sound crunchy).

Discord:
- Input device: Default. Input volume 100%.
- Noise Suppression: None (Krisp off). Echo Cancellation off. Automatic Gain Control off.
- Push to Talk preferred.

## Out of scope for this app

- AI voice conversion (separate future app).
- Max Loud / Radio Tone.
- Automatically changing Windows, Voicemod or Discord settings (the owner chose to set these once by hand).

## Open questions

- Whether Voicemod stays in the chain long-term.
- Final tech stack confirmation.

## Suggested build order

1. Project setup, WPF window with the cyan/black shell.
2. Device listing + plain passthrough (input → CABLE Input) with low latency.
3. Auto default-mic switching with save/restore and crash recovery.
4. Self-hear output with volume cap.
5. Amplifier chain + slider, tested with voice and soundboard audio.
6. Girl Voice with presets + slider.
7. Full UI polish to match the old app's look.
