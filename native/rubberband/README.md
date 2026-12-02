# Rubber Band (live pitch/formant shifter) for Girl Voice

`rbwrap.dll` is a small C wrapper (`rbwrap.cpp`) around **Rubber Band Library v4.0.0**'s `RubberBandLiveShifter`,
built from the upstream source with `build.ps1` (x64, static C runtime, no other dependencies).

- Upstream: https://github.com/breakfastquay/rubberband (tag `v4.0.0`)
- Rubber Band is Copyright 2007-2024 Particular Programs Ltd. and is licensed **GPL v2 or later**
  (or under a commercial licence from the copyright holders).
- **Personal use on your own PC is fine. If you ever share or distribute SheikzAmpMod to other people**, the app
  must then be released under GPL-compatible terms (with source), or you must buy a commercial Rubber Band licence.
  Check this before distributing.

Rebuild: `powershell -ExecutionPolicy Bypass -File native\rubberband\build.ps1` (needs git and Visual Studio 2022 C++ tools).
