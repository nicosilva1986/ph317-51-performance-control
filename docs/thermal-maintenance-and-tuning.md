# Thermal Maintenance, Power Plan, and Next Tuning Steps (PH317-51)

Follow-up notes derived from the 19.6 h live field run
([`2026-12-30-multistage-19h-field-run.json`](../evidence/benchmarks/2026-12-30-multistage-19h-field-run.json)).

## 1. Physical cooling headroom (highest ROI)

During sustained combined CPU+GPU load (`1617 / 1759` samples in `MAX_100`
with active dGPU), both fans held **6122 RPM** continuously while CPU averaged
**91.6 °C** (p95 **97 °C**, max **99 °C**) and `sysC` averaged **67.8 °C**
(max **76 °C**).

Software curves cannot exceed mechanical fan speed (6122 RPM). If the laptop
has not been opened recently, **dust cleaning and repasting** CPU/GPU will
likely recover far more thermal headroom than further fan-curve tweaks.

## 2. Preventive CPU+GPU ramp (next controller experiment)

Now that `telemetry.jsonl` logs `cpuLoadPct` (via Win32 `GetSystemTimes`) and
`gpuC`, we can gather enough data to test a preventive trigger:

- If `gpuC > 0` **and** `cpuLoadPct >= 75` for several consecutive samples,
  step directly to `CUSTOM_80` or `MAX_100` slightly earlier (before hitting
  `criticalTempC = 83 °C`) to shave thermal overshoot peaks.
- Do not enable blindly before measuring actual overshoot with the new v2
  telemetry fields.

## 3. Asymmetric CPU / GPU fan sweep (controlled idle window)

The PH317-51 shares heatpipes, so symmetric curves (`60/60`, `70/70`, `80/80`)
are the safe default. When the laptop is idle (do **not** run during active
heavy load), test asymmetric pairs such as:

- `CPU 65% / GPU 50%` vs `60% / 60%` when dGPU is asleep (`gpuC = 0`).
- Measure steady-state `cpuC`, `sysC`, RPM, and subjective noise before
  changing the controller.

## 4. Windows power plan

The reference machine was observed on **High Performance**. Evaluating
**Balanced** for everyday non-gaming use can lower idle/light-load heat and
reduce unnecessary entries into `CUSTOM_60`.

## 5. Re-evaluating exit rebound guards

After several days on v2 (`62d54b5`), run:

```powershell
node src/csharp/AcerFanTrigger/analyze-telemetry.mjs --since 2026-12-30T13:35:00Z
```

Check:
- `retriggerGapLe60s` (target: `0`)
- `cyclesLe60s` (target: `0`)
- `telemetryByStage.*.cpuLoadPct` to verify cooling effectiveness per stage under
  comparable load.
