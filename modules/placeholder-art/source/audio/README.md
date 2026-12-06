# Placeholder-Art Procedural Audio Source

`generate_audio.py` synthesizes the deterministic 22.05 kHz 16-bit mono WAV clips
shipped under `modules/placeholder-art/sounds/` for combat SFX, randomized sound
banks, UI cues, area ambient beds, and spatial 3D emitters.

## Regenerating Runtime Files

From the repository root:

```bash
python3 modules/placeholder-art/source/audio/generate_audio.py
```

All outputs are deterministic (fixed seeds) and loop-crossfaded for seamless
ambient/spatial playback.
