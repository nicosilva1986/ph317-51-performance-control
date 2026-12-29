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
- **Thermal slope guard**: suppresses non-critical step-ups while temperature is actively falling (`slopeCps <= coolingSlopeSuppressCps`).
- **Immediate critical bypass**: raw `peak >= criticalTempC` (default `83 °C`) bypasses EMA, slope guard, and debounce directly to `MAX 100%`.
- **EC quirk mitigation**: preloads a low fan speed (`preloadPercentOnAuto`, default `50%`) before switching back from `CUSTOM` to `AUTO` so the next `AUTO → CUSTOM` entry does not briefly spike to the last high register value.
- **Chassis thermal soak awareness**: widens the return-to-`AUTO` exit threshold downward by `sysWarmExitOffsetC` when `sysTempC >= sysWarmTempC`.
- **External override guard**: reasserts `CUSTOM` mode/speed or `MAX` mode if another tool (e.g., PredatorSense) modifies the EC state.
- **Periodic telemetry**: writes rotating `telemetry.jsonl` (`5 s` active / `30 s` idle) alongside `transitions.jsonl` and `status.json` so real-world °C/min cooling effectiveness per stage can be measured.
- **Fail-closed safety**: sensor failures escalate to `MAX 100%` after `sensorFailLimit` samples; service stop/suspend restores `AUTO`.
