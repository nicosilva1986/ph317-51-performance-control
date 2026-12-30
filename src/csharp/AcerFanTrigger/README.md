# AcerFanTrigger (C# Lightweight Multi-Stage Service)

Lightweight `.NET Framework 4.x` Windows service (`LocalSystem`) providing graduated `AUTO` / `CUSTOM` / `MAX` fan control for the Acer Predator PH317-51 via `root\wmi:AcerGamingFunction`.

## Build

Compiles directly with the inbox Windows C# 5 compiler:

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:exe /out:AcerFanTrigger.exe /r:System.Management.dll /r:System.ServiceProcess.dll AcerFanTrigger.cs
```

## Self-test

```powershell
.\AcerFanTrigger.exe --self-test
```

## Key features

- **5-stage curve** (`AUTO` → `CUSTOM 60%` → `CUSTOM 70%` → `CUSTOM 80%` → `MAX 100%`) configured via `config.json`.
- **Separated polling vs actuation**: samples every `1 s` (~8 ms WMI cost for CPU+GPU) while smoothing normal transitions with an exponential moving average (`emaTauSeconds`) and step-down hysteresis (`minHoldSeconds` + `exitSamples`).
- **Thermal slope guards (both directions)**:
  - Suppresses non-critical step-ups while temperature is actively falling (`slopeCps <= coolingSlopeSuppressCps`, default `-0.35 °C/s`).
  - Suppresses step-downs while temperature is actively rising (`slopeCps > warmingSlopeExitSuppressCps`, default `0.25 °C/s`) or when raw peak still exceeds `effectiveExit + exitMaxRawAboveOffsetC` (default `+3 °C`), eliminating early returns to `AUTO` followed by immediate rebounds.
- **Immediate critical bypass**: raw `peak >= criticalTempC` (default `83 °C`) bypasses EMA, slope guard, and debounce directly to `MAX 100%`.
- **EC quirk mitigation**: preloads a low fan speed (`preloadPercentOnAuto`, default `50%`) before switching back from `CUSTOM` to `AUTO` so the next `AUTO → CUSTOM` entry does not briefly spike to the last high register value.
- **Chassis thermal soak awareness**: widens the return-to-`AUTO` exit threshold downward by `sysWarmExitOffsetC` when `sysTempC >= sysWarmTempC`.
- **External override guard**: reasserts `CUSTOM` mode/speed or `MAX` mode if another tool (e.g., PredatorSense) modifies the EC state.
- **Periodic telemetry**: writes rotating `telemetry.jsonl` (`5 s` active / `30 s` idle) alongside `transitions.jsonl` and `status.json` including `cpuC`, `gpuC`, `sysC`, `emaC`, `slopeCps`, `cpuRpm`, `gpuRpm`, `firmwareMode`, `targetCpuPct`, `targetGpuPct`, and `cpuLoadPct` (via Win32 `GetSystemTimes`).
- **Fail-closed safety**: sensor failures escalate to `MAX 100%` after `sensorFailLimit` samples; service stop/suspend restores `AUTO`.

## Field evidence

- Custom `% → RPM` sweep & 32-day binary baseline: [`evidence/benchmarks/2026-12-29-custom-fan-curve-sweep.json`](../../../evidence/benchmarks/2026-12-29-custom-fan-curve-sweep.json)
- 19.6 h multi-stage live field run: [`evidence/benchmarks/2026-12-30-multistage-19h-field-run.json`](../../../evidence/benchmarks/2026-12-30-multistage-19h-field-run.json)
- Maintenance, power plan, and next tuning steps: [`docs/thermal-maintenance-and-tuning.md`](../../../docs/thermal-maintenance-and-tuning.md)

## Telemetry analysis

```powershell
node src/csharp/AcerFanTrigger/analyze-telemetry.mjs --since 2026-12-30T13:35:00Z
```
