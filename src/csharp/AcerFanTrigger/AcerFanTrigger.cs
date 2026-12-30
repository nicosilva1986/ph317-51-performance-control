using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AcerFanTrigger
{
    public sealed class FanStage
    {
        public string Name;
        public int Mode; // 2 = MAX, 3 = CUSTOM
        public int Percent;
        public int EnterTempC;
        public int ExitTempC;
        public int EnterSamples;

        public FanStage(string name, int mode, int percent, int enterTempC, int exitTempC, int enterSamples)
        {
            Name = name;
            Mode = mode;
            Percent = percent;
            EnterTempC = enterTempC;
            ExitTempC = exitTempC;
            EnterSamples = enterSamples;
        }
    }

    public sealed class FanConfig
    {
        public int PollSeconds = 1;
        public double EmaTauSeconds = 5.0;
        public double SlopeWindowSeconds = 8.0;
        public double CoolingSlopeSuppressCps = -0.35;
        public double WarmingSlopeExitSuppressCps = 0.25;
        public int ExitMaxRawAboveOffsetC = 3;
        public int EnterSamples = 3;
        public int ExitSamples = 4;
        public int MinHoldSeconds = 25;
        public int CriticalTempC = 83;
        public int SensorFailLimit = 3;
        public int PreloadPercentOnAuto = 50;
        public int SysWarmTempC = 63;
        public int SysWarmExitOffsetC = 2;
        public int TelemetryActiveSeconds = 5;
        public int TelemetryIdleSeconds = 30;
        public List<FanStage> Stages = DefaultStages();

        public static List<FanStage> DefaultStages()
        {
            return new List<FanStage>
            {
                new FanStage("CUSTOM_60", 3, 60, 73, 66, 3),
                new FanStage("CUSTOM_70", 3, 70, 77, 71, 2),
                new FanStage("CUSTOM_80", 3, 80, 80, 74, 2),
                new FanStage("MAX_100",   2, 100, 83, 77, 1)
            };
        }

        public static FanConfig Load(string path)
        {
            if (!File.Exists(path)) return new FanConfig();
            string txt = File.ReadAllText(path, Encoding.UTF8);
            return Parse(txt);
        }

        public static FanConfig Parse(string json)
        {
            var cfg = new FanConfig();
            if (string.IsNullOrEmpty(json)) return cfg;

            cfg.PollSeconds = ReadStrictInt(json, "pollSeconds", cfg.PollSeconds, 1, 15);
            cfg.EmaTauSeconds = ReadStrictDouble(json, "emaTauSeconds", cfg.EmaTauSeconds, 0.5, 60.0);
            cfg.SlopeWindowSeconds = ReadStrictDouble(json, "slopeWindowSeconds", cfg.SlopeWindowSeconds, 2.0, 60.0);
            cfg.CoolingSlopeSuppressCps = ReadStrictDouble(json, "coolingSlopeSuppressCps", cfg.CoolingSlopeSuppressCps, -10.0, 0.0);
            cfg.WarmingSlopeExitSuppressCps = ReadStrictDouble(json, "warmingSlopeExitSuppressCps", cfg.WarmingSlopeExitSuppressCps, 0.0, 10.0);
            cfg.ExitMaxRawAboveOffsetC = ReadStrictInt(json, "exitMaxRawAboveOffsetC", cfg.ExitMaxRawAboveOffsetC, 0, 15);
            cfg.EnterSamples = ReadStrictInt(json, "enterSamples", cfg.EnterSamples, 1, 20);
            cfg.ExitSamples = ReadStrictInt(json, "exitSamples", cfg.ExitSamples, 1, 30);
            cfg.MinHoldSeconds = ReadStrictInt(json, "minHoldSeconds", cfg.MinHoldSeconds, 5, 300);
            cfg.CriticalTempC = ReadStrictInt(json, "criticalTempC", cfg.CriticalTempC, 65, 100);
            cfg.SensorFailLimit = ReadStrictInt(json, "sensorFailLimit", cfg.SensorFailLimit, 1, 10);
            cfg.PreloadPercentOnAuto = ReadStrictInt(json, "preloadPercentOnAuto", cfg.PreloadPercentOnAuto, 30, 80);
            cfg.SysWarmTempC = ReadStrictInt(json, "sysWarmTempC", cfg.SysWarmTempC, 45, 90);
            cfg.SysWarmExitOffsetC = ReadStrictInt(json, "sysWarmExitOffsetC", cfg.SysWarmExitOffsetC, 0, 10);
            cfg.TelemetryActiveSeconds = ReadStrictInt(json, "telemetryActiveSeconds", cfg.TelemetryActiveSeconds, 1, 120);
            cfg.TelemetryIdleSeconds = ReadStrictInt(json, "telemetryIdleSeconds", cfg.TelemetryIdleSeconds, 5, 300);

            var parsedStages = ParseStages(json, cfg.EnterSamples);
            if (parsedStages != null && parsedStages.Count > 0)
            {
                cfg.Stages = parsedStages;
            }

            // Ensure hysteresis floor and monotonic critical ceiling
            for (int i = 0; i < cfg.Stages.Count; i++)
            {
                var st = cfg.Stages[i];
                if (st.ExitTempC > st.EnterTempC - 3) st.ExitTempC = st.EnterTempC - 3;
                if (st.Mode != 2 && st.Mode != 3) st.Mode = 3;
                if (st.Percent < 30) st.Percent = 30;
                if (st.Percent > 100) st.Percent = 100;
                if (st.Mode == 2) st.Percent = 100;
                if (st.EnterSamples < 1) st.EnterSamples = 1;
                if (st.EnterSamples > 20) st.EnterSamples = 20;
            }
            var last = cfg.Stages[cfg.Stages.Count - 1];
            if (last.Mode == 2 && cfg.CriticalTempC < last.EnterTempC)
            {
                cfg.CriticalTempC = last.EnterTempC;
            }
            return cfg;
        }

        private static List<FanStage> ParseStages(string json, int defaultEnterSamples)
        {
            var arrMatch = Regex.Match(json, "\"stages\"\\s*:\\s*\\[(.*?)\\]", RegexOptions.Singleline);
            if (!arrMatch.Success) return null;

            string body = arrMatch.Groups[1].Value;
            var objMatches = Regex.Matches(body, "\\{([^}]*)\\}", RegexOptions.Singleline);
            if (objMatches.Count == 0) return null;

            var list = new List<FanStage>();
            foreach (Match om in objMatches)
            {
                string obj = om.Groups[1].Value;
                var nameM = Regex.Match(obj, "\"name\"\\s*:\\s*\"([A-Za-z0-9_\\-]{1,24})\"");
                int mode = ReadStrictInt(obj, "mode", -1, 2, 3);
                int pct = ReadStrictInt(obj, "percent", -1, 30, 100);
                int enterT = ReadStrictInt(obj, "enterTempC", -1, 45, 98);
                int exitT = ReadStrictInt(obj, "exitTempC", -1, 35, 95);
                int enterS = ReadStrictInt(obj, "enterSamples", defaultEnterSamples, 1, 20);

                if (!nameM.Success || mode < 0 || pct < 0 || enterT < 0 || exitT < 0)
                {
                    return null;
                }
                list.Add(new FanStage(nameM.Groups[1].Value, mode, pct, enterT, exitT, enterS));
            }
            list.Sort(delegate(FanStage a, FanStage b)
            {
                int cmp = a.EnterTempC.CompareTo(b.EnterTempC);
                if (cmp != 0) return cmp;
                return a.Percent.CompareTo(b.Percent);
            });
            return list;
        }

        private static int ReadStrictInt(string json, string key, int defVal, int min, int max)
        {
            string pattern = "\"" + Regex.Escape(key) + "\"\\s*:\\s*(-?\\d+)(?=\\s*[,}\\]\\r\\n]|\\s*$)";
            var m = Regex.Match(json, pattern);
            if (!m.Success) return defVal;
            int v;
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return defVal;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static double ReadStrictDouble(string json, string key, double defVal, double min, double max)
        {
            string pattern = "\"" + Regex.Escape(key) + "\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)(?=\\s*[,}\\]\\r\\n]|\\s*$)";
            var m = Regex.Match(json, pattern);
            if (!m.Success) return defVal;
            double v;
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return defVal;
            if (double.IsNaN(v) || double.IsInfinity(v)) return defVal;
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        public string ToJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"pollSeconds\": {0},\n", PollSeconds);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"emaTauSeconds\": {0:0.##},\n", EmaTauSeconds);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"slopeWindowSeconds\": {0:0.##},\n", SlopeWindowSeconds);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"coolingSlopeSuppressCps\": {0:0.##},\n", CoolingSlopeSuppressCps);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"warmingSlopeExitSuppressCps\": {0:0.##},\n", WarmingSlopeExitSuppressCps);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"exitMaxRawAboveOffsetC\": {0},\n", ExitMaxRawAboveOffsetC);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"enterSamples\": {0},\n", EnterSamples);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"exitSamples\": {0},\n", ExitSamples);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"minHoldSeconds\": {0},\n", MinHoldSeconds);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"criticalTempC\": {0},\n", CriticalTempC);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"sensorFailLimit\": {0},\n", SensorFailLimit);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"preloadPercentOnAuto\": {0},\n", PreloadPercentOnAuto);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"sysWarmTempC\": {0},\n", SysWarmTempC);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"sysWarmExitOffsetC\": {0},\n", SysWarmExitOffsetC);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"telemetryActiveSeconds\": {0},\n", TelemetryActiveSeconds);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"telemetryIdleSeconds\": {0},\n", TelemetryIdleSeconds);
            sb.Append("  \"stages\": [\n");
            for (int i = 0; i < Stages.Count; i++)
            {
                var s = Stages[i];
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    {{ \"name\": \"{0}\", \"mode\": {1}, \"percent\": {2}, \"enterTempC\": {3}, \"exitTempC\": {4}, \"enterSamples\": {5} }}{6}\n",
                    s.Name, s.Mode, s.Percent, s.EnterTempC, s.ExitTempC, s.EnterSamples,
                    (i < Stages.Count - 1) ? "," : "");
            }
            sb.Append("  ]\n}\n");
            return sb.ToString();
        }
    }

    public struct SensorSample
    {
        public int CpuTempC;
        public int GpuTempC;
        public int SysTempC;
        public int CpuFanRpm;
        public int GpuFanRpm;
        public int FirmwareMode; // 1 = AUTO, 2 = MAX, 3 = CUSTOM
        public int TargetCpuPct;
        public int TargetGpuPct;
        public int CpuLoadPct;
        public double ReadMicroseconds;
        public bool Valid;

        public int PeakTempC
        {
            get { return CpuTempC >= GpuTempC ? CpuTempC : GpuTempC; }
        }
    }

    public enum TriggerAction { None, SetAuto, SetCustom, SetMax }

    public struct ControlDecision
    {
        public TriggerAction Action;
        public int StageIndex; // 0 = AUTO, 1..N = cfg.Stages[i-1]
        public string StageName;
        public int TargetPercent;
        public string Reason;
    }

    internal struct TempPoint
    {
        public double TSec;
        public double TempC;
        public TempPoint(double tSec, double tempC) { TSec = tSec; TempC = tempC; }
    }

    public sealed class StageController
    {
        private readonly FanConfig _cfg;
        private readonly Queue<TempPoint> _history = new Queue<TempPoint>();
        private int _stageIndex; // 0 = AUTO, 1..Stages.Count = active stage
        private int _failSamples;
        private int _hotSamples;
        private int _hotCandidateStage;
        private int _coolSamples;
        private double _stageEnteredAtSec;
        private double _lastSampleSec = -1.0;
        private bool _hasEma;
        private double _emaTempC;
        private double _slopeCps;

        public int CurrentStageIndex { get { return _stageIndex; } }
        public double EmaTempC { get { return _emaTempC; } }
        public double SlopeCps { get { return _slopeCps; } }

        public StageController(FanConfig cfg)
        {
            _cfg = cfg;
        }

        public string CurrentStageName
        {
            get
            {
                if (_stageIndex <= 0) return "AUTO";
                return _cfg.Stages[_stageIndex - 1].Name;
            }
        }

        public int CurrentTargetPercent
        {
            get
            {
                if (_stageIndex <= 0) return 0;
                return _cfg.Stages[_stageIndex - 1].Percent;
            }
        }

        public int MaxStageIndex { get { return _cfg.Stages.Count; } }

        private ControlDecision MakeDecision(TriggerAction action, int stageIndex, string reason)
        {
            var d = new ControlDecision();
            d.Action = action;
            d.StageIndex = stageIndex;
            d.Reason = reason;
            if (stageIndex <= 0)
            {
                d.StageName = "AUTO";
                d.TargetPercent = 0;
            }
            else
            {
                var st = _cfg.Stages[stageIndex - 1];
                d.StageName = st.Name;
                d.TargetPercent = st.Percent;
            }
            return d;
        }

        private void UpdateThermalMetrics(int peak, double nowSec)
        {
            if (!_hasEma)
            {
                _emaTempC = peak;
                _hasEma = true;
            }
            else
            {
                double dt = _lastSampleSec >= 0 ? (nowSec - _lastSampleSec) : _cfg.PollSeconds;
                if (dt < 0.05) dt = _cfg.PollSeconds;
                double alpha = 1.0 - Math.Exp(-dt / _cfg.EmaTauSeconds);
                _emaTempC = _emaTempC + alpha * (peak - _emaTempC);
            }
            _lastSampleSec = nowSec;

            _history.Enqueue(new TempPoint(nowSec, peak));
            double cutoff = nowSec - _cfg.SlopeWindowSeconds;
            while (_history.Count > 2 && _history.Peek().TSec < cutoff)
            {
                _history.Dequeue();
            }

            if (_history.Count >= 2)
            {
                TempPoint first = _history.Peek();
                double span = nowSec - first.TSec;
                if (span >= 2.0)
                {
                    _slopeCps = (peak - first.TempC) / span;
                }
                else
                {
                    _slopeCps = 0.0;
                }
            }
            else
            {
                _slopeCps = 0.0;
            }
        }

        public ControlDecision Step(SensorSample s, double nowSec)
        {
            if (!s.Valid)
            {
                _failSamples++;
                if (_failSamples >= _cfg.SensorFailLimit && _stageIndex < MaxStageIndex)
                {
                    _stageIndex = MaxStageIndex;
                    _stageEnteredAtSec = nowSec;
                    _hotSamples = 0;
                    _coolSamples = 0;
                    return MakeDecision(TriggerAction.SetMax, _stageIndex, "sensor_fail_safe");
                }
                return MakeDecision(TriggerAction.None, _stageIndex, "steady");
            }

            _failSamples = 0;
            int peak = s.PeakTempC;
            UpdateThermalMetrics(peak, nowSec);

            // 1. Immediate critical bypass on raw peak temperature
            if (peak >= _cfg.CriticalTempC)
            {
                if (_stageIndex < MaxStageIndex)
                {
                    _stageIndex = MaxStageIndex;
                    _stageEnteredAtSec = nowSec;
                    _hotSamples = 0;
                    _coolSamples = 0;
                    return MakeDecision(TriggerAction.SetMax, _stageIndex, "critical_temp_" + peak + "C");
                }
                else if (s.FirmwareMode != 0 && s.FirmwareMode != 2)
                {
                    return MakeDecision(TriggerAction.SetMax, _stageIndex, "reassert_max_mode_" + s.FirmwareMode);
                }
                return MakeDecision(TriggerAction.None, _stageIndex, "steady");
            }

            // 2. External override guard when active
            if (_stageIndex > 0)
            {
                var cur = _cfg.Stages[_stageIndex - 1];
                if (cur.Mode == 2)
                {
                    if (s.FirmwareMode != 0 && s.FirmwareMode != 2 && peak > cur.ExitTempC)
                    {
                        return MakeDecision(TriggerAction.SetMax, _stageIndex, "reassert_max_mode_" + s.FirmwareMode);
                    }
                }
                else if (cur.Mode == 3)
                {
                    bool modeMismatch = (s.FirmwareMode != 0 && s.FirmwareMode != 3);
                    bool speedMismatch = (s.TargetCpuPct > 0 && Math.Abs(s.TargetCpuPct - cur.Percent) >= 2)
                                      || (s.TargetGpuPct > 0 && Math.Abs(s.TargetGpuPct - cur.Percent) >= 2);
                    if ((modeMismatch || speedMismatch) && peak > cur.ExitTempC)
                    {
                        string reason = modeMismatch
                            ? ("reassert_custom_mode_" + s.FirmwareMode)
                            : ("reassert_custom_pct_" + s.TargetCpuPct + "_" + s.TargetGpuPct);
                        return MakeDecision(TriggerAction.SetCustom, _stageIndex, reason);
                    }
                }
            }

            // 3. Evaluate desired upward stage based on EMA peak (allow direct multi-stage jump)
            int desiredUp = _stageIndex;
            for (int i = _cfg.Stages.Count; i > _stageIndex; i--)
            {
                var st = _cfg.Stages[i - 1];
                if (_emaTempC >= st.EnterTempC)
                {
                    desiredUp = i;
                    break;
                }
            }

            if (desiredUp > _stageIndex)
            {
                _coolSamples = 0;
                // Suppress non-critical step-ups while actively cooling down
                if (_slopeCps <= _cfg.CoolingSlopeSuppressCps)
                {
                    _hotSamples = 0;
                    return MakeDecision(TriggerAction.None, _stageIndex, "steady_cooling_slope");
                }

                if (_hotCandidateStage != desiredUp)
                {
                    _hotCandidateStage = desiredUp;
                    _hotSamples = 1;
                }
                else
                {
                    _hotSamples++;
                }

                var targetStage = _cfg.Stages[desiredUp - 1];
                if (_hotSamples >= targetStage.EnterSamples)
                {
                    _stageIndex = desiredUp;
                    _stageEnteredAtSec = nowSec;
                    _hotSamples = 0;
                    _coolSamples = 0;
                    TriggerAction act = (targetStage.Mode == 2) ? TriggerAction.SetMax : TriggerAction.SetCustom;
                    return MakeDecision(act, _stageIndex,
                        "step_up_ema_" + _emaTempC.ToString("0.0", CultureInfo.InvariantCulture) + "C");
                }
                return MakeDecision(TriggerAction.None, _stageIndex, "steady");
            }
            else
            {
                _hotSamples = 0;
                _hotCandidateStage = 0;
            }

            // 4. Evaluate gentle asymmetric step-down (one stage at a time)
            if (_stageIndex > 0)
            {
                if ((nowSec - _stageEnteredAtSec) < _cfg.MinHoldSeconds)
                {
                    _coolSamples = 0;
                    return MakeDecision(TriggerAction.None, _stageIndex, "steady");
                }

                var cur = _cfg.Stages[_stageIndex - 1];
                int effectiveExit = cur.ExitTempC;
                if (_stageIndex == 1 && s.SysTempC >= _cfg.SysWarmTempC)
                {
                    effectiveExit -= _cfg.SysWarmExitOffsetC;
                }

                if (_emaTempC <= effectiveExit && (s.GpuTempC == 0 || s.GpuTempC <= effectiveExit))
                {
                    if (_slopeCps > _cfg.WarmingSlopeExitSuppressCps)
                    {
                        _coolSamples = 0;
                        return MakeDecision(TriggerAction.None, _stageIndex, "steady_warming_exit_slope");
                    }
                    if (peak > (effectiveExit + _cfg.ExitMaxRawAboveOffsetC))
                    {
                        _coolSamples = 0;
                        return MakeDecision(TriggerAction.None, _stageIndex, "steady_raw_above_exit");
                    }
                    _coolSamples++;
                    if (_coolSamples >= _cfg.ExitSamples)
                    {
                        _stageIndex--;
                        _stageEnteredAtSec = nowSec;
                        _coolSamples = 0;
                        if (_stageIndex == 0)
                        {
                            return MakeDecision(TriggerAction.SetAuto, 0,
                                "cooled_auto_ema_" + _emaTempC.ToString("0.0", CultureInfo.InvariantCulture) + "C");
                        }
                        var next = _cfg.Stages[_stageIndex - 1];
                        TriggerAction act = (next.Mode == 2) ? TriggerAction.SetMax : TriggerAction.SetCustom;
                        return MakeDecision(act, _stageIndex,
                            "step_down_ema_" + _emaTempC.ToString("0.0", CultureInfo.InvariantCulture) + "C");
                    }
                }
                else
                {
                    _coolSamples = 0;
                }
            }

            return MakeDecision(TriggerAction.None, _stageIndex, "steady");
        }

        public void ForceStage(int stageIndex, double nowSec)
        {
            if (stageIndex < 0) stageIndex = 0;
            if (stageIndex > MaxStageIndex) stageIndex = MaxStageIndex;
            _stageIndex = stageIndex;
            _stageEnteredAtSec = nowSec;
            _hotSamples = 0;
            _hotCandidateStage = 0;
            _coolSamples = 0;
            _failSamples = 0;
        }
    }

    public sealed class AcerWmiBridge : IDisposable
    {
        private ManagementObject _instance;
        private ManagementBaseObject _sysInfoIn;
        private ManagementBaseObject _fanBehGetIn;
        private ManagementBaseObject _fanBehSetIn;
        private ManagementBaseObject _fanSpdGetIn;
        private ManagementBaseObject _fanSpdSetIn;

        public void Connect()
        {
            Dispose();
            using (var cls = new ManagementClass(@"root\wmi", "AcerGamingFunction", null))
            {
                foreach (ManagementObject obj in cls.GetInstances())
                {
                    _instance = obj;
                    break;
                }
            }
            if (_instance == null)
                throw new InvalidOperationException(@"root\wmi:AcerGamingFunction instance not found.");

            _sysInfoIn = _instance.GetMethodParameters("GetGamingSysInfo");
            _fanBehGetIn = _instance.GetMethodParameters("GetGamingFanBehavior");
            _fanBehSetIn = _instance.GetMethodParameters("SetGamingFanBehavior");
            _fanSpdGetIn = _instance.GetMethodParameters("GetGamingFanSpeed");
            _fanSpdSetIn = _instance.GetMethodParameters("SetGamingFanSpeed");
        }

        private int ReadSysInfo(uint code)
        {
            _sysInfoIn["gmInput"] = code;
            using (var res = _instance.InvokeMethod("GetGamingSysInfo", _sysInfoIn, null))
            {
                ulong raw = Convert.ToUInt64(res["gmOutput"], CultureInfo.InvariantCulture);
                return (int)(raw >> 8);
            }
        }

        public int ReadFanMode()
        {
            _fanBehGetIn["gmInput"] = (uint)0x0009;
            using (var res = _instance.InvokeMethod("GetGamingFanBehavior", _fanBehGetIn, null))
            {
                uint raw = (uint)(Convert.ToUInt64(res["gmOutput"], CultureInfo.InvariantCulture) & 0xFFFFFFFFUL);
                return (int)((raw >> 8) & 3U);
            }
        }

        public int ReadFanSpeedPercent(uint fanId)
        {
            _fanSpdGetIn["gmInput"] = fanId;
            using (var res = _instance.InvokeMethod("GetGamingFanSpeed", _fanSpdGetIn, null))
            {
                ulong raw = Convert.ToUInt64(res["gmOutput"], CultureInfo.InvariantCulture);
                return (int)(raw >> 8);
            }
        }

        private static int ReadCpuLoadPctSafe()
        {
            try { return Program.SampleCpuLoadPct(); } catch { return -1; }
        }

        public SensorSample ReadFast(bool includeExtended)
        {
            if (_instance == null) Connect();
            long t0 = Stopwatch.GetTimestamp();
            int cpu = ReadSysInfo(0x0101U);
            int gpu = ReadSysInfo(0x0A01U);
            int sys = includeExtended ? ReadSysInfo(0x0301U) : 0;
            int crpm = includeExtended ? ReadSysInfo(0x0201U) : 0;
            int grpm = includeExtended ? ReadSysInfo(0x0601U) : 0;
            int mode = includeExtended ? ReadFanMode() : 0;
            int tcpu = includeExtended ? ReadFanSpeedPercent(0x01U) : 0;
            int tgpu = includeExtended ? ReadFanSpeedPercent(0x04U) : 0;
            int loadPct = includeExtended ? ReadCpuLoadPctSafe() : -1;
            long t1 = Stopwatch.GetTimestamp();

            var s = new SensorSample();
            s.CpuTempC = cpu;
            s.GpuTempC = gpu;
            s.SysTempC = sys;
            s.CpuFanRpm = crpm;
            s.GpuFanRpm = grpm;
            s.FirmwareMode = mode;
            s.TargetCpuPct = tcpu;
            s.TargetGpuPct = tgpu;
            s.CpuLoadPct = loadPct;
            s.ReadMicroseconds = ((t1 - t0) * 1000000.0) / Stopwatch.Frequency;
            s.Valid = (cpu >= 15 && cpu <= 110) && (gpu == 0 || (gpu >= 15 && gpu <= 110));
            return s;
        }

        public SensorSample ReadFastSafe(bool includeExtended)
        {
            try
            {
                return ReadFast(includeExtended);
            }
            catch
            {
                try { Connect(); } catch { }
                return new SensorSample { Valid = false };
            }
        }

        private void WriteFanSpeed(uint fanId, int percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            ulong payload = ((ulong)percent << 8) | fanId;
            _fanSpdSetIn["gmInput"] = payload;
            using (var res = _instance.InvokeMethod("SetGamingFanSpeed", _fanSpdSetIn, null))
            {
                if (Convert.ToUInt32(res["gmOutput"], CultureInfo.InvariantCulture) != 0U)
                    throw new IOException("SetGamingFanSpeed(" + fanId + ", " + percent + "%) rejected.");
            }
        }

        public void SetCustom(int percent)
        {
            if (_instance == null) Connect();
            _fanBehSetIn["gmInput"] = 0x00C30009UL;
            using (var r1 = _instance.InvokeMethod("SetGamingFanBehavior", _fanBehSetIn, null))
            {
                if (Convert.ToUInt32(r1["gmOutput"], CultureInfo.InvariantCulture) != 0U)
                    throw new IOException("SetGamingFanBehavior(CUSTOM) rejected.");
            }
            WriteFanSpeed(0x01U, percent);
            WriteFanSpeed(0x04U, percent);
        }

        public void SetMax100()
        {
            if (_instance == null) Connect();
            _fanBehSetIn["gmInput"] = 0x00820009UL;
            using (var r1 = _instance.InvokeMethod("SetGamingFanBehavior", _fanBehSetIn, null))
            {
                if (Convert.ToUInt32(r1["gmOutput"], CultureInfo.InvariantCulture) != 0U)
                    throw new IOException("SetGamingFanBehavior(MAX) rejected.");
            }
            WriteFanSpeed(0x01U, 100);
            WriteFanSpeed(0x04U, 100);
        }

        public void SetAuto(int preloadPercent)
        {
            if (_instance == null) Connect();
            // Preload low speed before leaving CUSTOM/MAX so next AUTO->CUSTOM does not spike to the stale register value.
            if (preloadPercent >= 30 && preloadPercent <= 80)
            {
                try
                {
                    WriteFanSpeed(0x01U, preloadPercent);
                    WriteFanSpeed(0x04U, preloadPercent);
                }
                catch { }
            }
            _fanBehSetIn["gmInput"] = 0x00410009UL;
            using (var r1 = _instance.InvokeMethod("SetGamingFanBehavior", _fanBehSetIn, null))
            {
                if (Convert.ToUInt32(r1["gmOutput"], CultureInfo.InvariantCulture) != 0U)
                    throw new IOException("SetGamingFanBehavior(AUTO) rejected.");
            }
        }

        public void Dispose()
        {
            if (_sysInfoIn != null) { _sysInfoIn.Dispose(); _sysInfoIn = null; }
            if (_fanBehGetIn != null) { _fanBehGetIn.Dispose(); _fanBehGetIn = null; }
            if (_fanBehSetIn != null) { _fanBehSetIn.Dispose(); _fanBehSetIn = null; }
            if (_fanSpdGetIn != null) { _fanSpdGetIn.Dispose(); _fanSpdGetIn = null; }
            if (_fanSpdSetIn != null) { _fanSpdSetIn.Dispose(); _fanSpdSetIn = null; }
            if (_instance != null) { _instance.Dispose(); _instance = null; }
        }
    }

    public sealed class FanTriggerService : ServiceBase
    {
        private readonly string _baseDir;
        private Thread _worker;
        private ManualResetEvent _stopEvt;
        private AutoResetEvent _wakeEvt;
        private volatile bool _suspended;

        public FanTriggerService(string baseDir)
        {
            ServiceName = "AcerFanTrigger";
            CanStop = true;
            CanShutdown = true;
            CanHandlePowerEvent = true;
            AutoLog = false;
            _baseDir = baseDir;
        }

        protected override void OnStart(string[] args)
        {
            Directory.CreateDirectory(_baseDir);
            string cfgPath = Path.Combine(_baseDir, "config.json");
            if (!File.Exists(cfgPath))
            {
                File.WriteAllText(cfgPath, new FanConfig().ToJson(), new UTF8Encoding(false));
            }
            _stopEvt = new ManualResetEvent(false);
            _wakeEvt = new AutoResetEvent(false);
            _worker = new Thread(RunLoop) { IsBackground = true, Name = "AcerFanLoop" };
            _worker.Start();
        }

        protected override void OnStop() { ShutdownCleanly(); }
        protected override void OnShutdown() { ShutdownCleanly(); }

        protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
        {
            if (powerStatus == PowerBroadcastStatus.Suspend)
            {
                _suspended = true;
                if (_wakeEvt != null) _wakeEvt.Set();
            }
            else if (powerStatus == PowerBroadcastStatus.ResumeAutomatic || powerStatus == PowerBroadcastStatus.ResumeSuspend)
            {
                _suspended = false;
                if (_wakeEvt != null) _wakeEvt.Set();
            }
            return true;
        }

        private void ShutdownCleanly()
        {
            if (_stopEvt != null) _stopEvt.Set();
            if (_worker != null && _worker.IsAlive) _worker.Join(4000);
        }

        private void RotateIfLarge(string path, long maxBytes)
        {
            if (File.Exists(path) && new FileInfo(path).Length > maxBytes)
            {
                string bak = path + ".1";
                if (File.Exists(bak)) File.Delete(bak);
                File.Move(path, bak);
            }
        }

        private void WriteTransition(string state, int targetPct, string reason, SensorSample s, double emaC, double slopeCps)
        {
            try
            {
                string statusPath = Path.Combine(_baseDir, "status.json");
                string logPath = Path.Combine(_baseDir, "transitions.jsonl");
                string line = Program.FormatTransitionLine(DateTimeOffset.UtcNow, state, targetPct, reason, s, emaC, slopeCps);
                File.WriteAllText(statusPath, line + "\n", new UTF8Encoding(false));
                RotateIfLarge(logPath, 262144);
                File.AppendAllText(logPath, line + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        private void WriteTelemetry(string state, int stageIndex, int targetPct, SensorSample s, double emaC, double slopeCps)
        {
            try
            {
                string telPath = Path.Combine(_baseDir, "telemetry.jsonl");
                string line = Program.FormatTelemetryLine(DateTimeOffset.UtcNow, state, stageIndex, targetPct, s, emaC, slopeCps);
                RotateIfLarge(telPath, 524288);
                File.AppendAllText(telPath, line + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        private void RunLoop()
        {
            string cfgPath = Path.Combine(_baseDir, "config.json");
            FanConfig cfg = FanConfig.Load(cfgPath);
            var ctrl = new StageController(cfg);
            var sw = Stopwatch.StartNew();
            WaitHandle[] handles = new WaitHandle[] { _stopEvt, _wakeEvt };
            double lastTelemetrySec = -999.0;

            using (var wmi = new AcerWmiBridge())
            {
                var initSample = wmi.ReadFastSafe(true);
                if (initSample.Valid)
                {
                    int peak = initSample.PeakTempC;
                    if (peak >= cfg.CriticalTempC)
                    {
                        try
                        {
                            wmi.SetMax100();
                            ctrl.ForceStage(ctrl.MaxStageIndex, sw.Elapsed.TotalSeconds);
                            initSample = wmi.ReadFastSafe(true);
                            WriteTransition(ctrl.CurrentStageName, 100, "hot_service_start_" + peak + "C", initSample, peak, 0.0);
                        }
                        catch { }
                    }
                    else if (initSample.FirmwareMode == 2 || initSample.FirmwareMode == 3)
                    {
                        try
                        {
                            wmi.SetAuto(cfg.PreloadPercentOnAuto);
                            initSample = wmi.ReadFastSafe(true);
                            WriteTransition("AUTO", 0, "restored_orphaned_mode_" + initSample.FirmwareMode, initSample, peak, 0.0);
                        }
                        catch { }
                    }
                    else
                    {
                        WriteTransition("AUTO", 0, "service_started", initSample, peak, 0.0);
                    }
                }
                else
                {
                    WriteTransition("AUTO", 0, "service_started_sensor_retry", initSample, 0.0, 0.0);
                }

                bool wasSuspended = false;
                while (true)
                {
                    int signaled = WaitHandle.WaitAny(handles, cfg.PollSeconds * 1000);
                    if (signaled == 0) break;

                    if (_suspended)
                    {
                        if (!wasSuspended && ctrl.CurrentStageIndex > 0)
                        {
                            try
                            {
                                wmi.SetAuto(cfg.PreloadPercentOnAuto);
                                ctrl.ForceStage(0, sw.Elapsed.TotalSeconds);
                                var suspSample = wmi.ReadFastSafe(true);
                                WriteTransition("AUTO", 0, "system_suspend", suspSample, ctrl.EmaTempC, ctrl.SlopeCps);
                            }
                            catch { }
                        }
                        wasSuspended = true;
                        continue;
                    }

                    if (wasSuspended)
                    {
                        wasSuspended = false;
                        try { wmi.Connect(); } catch { }
                    }

                    double nowSec = sw.Elapsed.TotalSeconds;
                    int telInterval = (ctrl.CurrentStageIndex > 0) ? cfg.TelemetryActiveSeconds : cfg.TelemetryIdleSeconds;
                    bool needTelemetry = (nowSec - lastTelemetrySec) >= telInterval;
                    bool needExtended = (ctrl.CurrentStageIndex > 0) || needTelemetry;

                    var s = wmi.ReadFastSafe(needExtended);
                    var decision = ctrl.Step(s, nowSec);

                    if (decision.Action == TriggerAction.SetMax)
                    {
                        try
                        {
                            wmi.SetMax100();
                            var full = wmi.ReadFastSafe(true);
                            WriteTransition(decision.StageName, 100, decision.Reason, full, ctrl.EmaTempC, ctrl.SlopeCps);
                            lastTelemetrySec = nowSec;
                        }
                        catch { try { wmi.Connect(); } catch { } }
                    }
                    else if (decision.Action == TriggerAction.SetCustom)
                    {
                        try
                        {
                            wmi.SetCustom(decision.TargetPercent);
                            var full = wmi.ReadFastSafe(true);
                            WriteTransition(decision.StageName, decision.TargetPercent, decision.Reason, full, ctrl.EmaTempC, ctrl.SlopeCps);
                            lastTelemetrySec = nowSec;
                        }
                        catch { try { wmi.Connect(); } catch { } }
                    }
                    else if (decision.Action == TriggerAction.SetAuto)
                    {
                        try
                        {
                            wmi.SetAuto(cfg.PreloadPercentOnAuto);
                            var full = wmi.ReadFastSafe(true);
                            WriteTransition("AUTO", 0, decision.Reason, full, ctrl.EmaTempC, ctrl.SlopeCps);
                            lastTelemetrySec = nowSec;
                        }
                        catch { try { wmi.Connect(); } catch { } }
                    }
                    else if (needTelemetry && s.Valid)
                    {
                        WriteTelemetry(ctrl.CurrentStageName, ctrl.CurrentStageIndex, ctrl.CurrentTargetPercent, s, ctrl.EmaTempC, ctrl.SlopeCps);
                        lastTelemetrySec = nowSec;
                    }
                }

                // Clean stop: restore hardware AUTO so fans never remain pinned at high RPM
                try
                {
                    int curMode = wmi.ReadFanMode();
                    if (ctrl.CurrentStageIndex > 0 || curMode == 2 || curMode == 3)
                    {
                        wmi.SetAuto(cfg.PreloadPercentOnAuto);
                    }
                    var endSample = wmi.ReadFastSafe(true);
                    ctrl.ForceStage(0, sw.Elapsed.TotalSeconds);
                    WriteTransition("STOPPED_AUTO", 0, "service_stopped", endSample, ctrl.EmaTempC, ctrl.SlopeCps);
                }
                catch { }
            }
        }
    }

    internal static class Program
    {
        private const string DefaultDir = @"C:\ProgramData\AcerFanTrigger";

        private static readonly CpuLoadSampler _cpuLoad = new CpuLoadSampler();

        private sealed class CpuLoadSampler
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct FILETIME
            {
                public uint dwLowDateTime;
                public uint dwHighDateTime;
                public ulong ToUInt64() { return ((ulong)dwHighDateTime << 32) | dwLowDateTime; }
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

            private bool _initialized;
            private ulong _prevIdle;
            private ulong _prevKernel;
            private ulong _prevUser;

            public int Sample()
            {
                FILETIME idle, kernel, user;
                if (!GetSystemTimes(out idle, out kernel, out user)) return -1;
                ulong i = idle.ToUInt64();
                ulong k = kernel.ToUInt64();
                ulong u = user.ToUInt64();
                if (!_initialized)
                {
                    _initialized = true;
                    _prevIdle = i; _prevKernel = k; _prevUser = u;
                    return -1;
                }
                ulong dIdle = i - _prevIdle;
                ulong dKernel = k - _prevKernel;
                ulong dUser = u - _prevUser;
                _prevIdle = i; _prevKernel = k; _prevUser = u;
                ulong total = dKernel + dUser;
                if (total == 0) return -1;
                double busy = (double)(total - dIdle) * 100.0 / (double)total;
                if (busy < 0.0) busy = 0.0;
                if (busy > 100.0) busy = 100.0;
                return (int)Math.Round(busy);
            }
        }

        public static int SampleCpuLoadPct()
        {
            return _cpuLoad.Sample();
        }

        public static string FormatTransitionLine(DateTimeOffset utc, string state, int targetPct, string reason, SensorSample s, double emaC, double slopeCps)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{{\"utc\":\"{0}\",\"state\":\"{1}\",\"targetPct\":{2},\"reason\":\"{3}\",\"cpuC\":{4},\"gpuC\":{5},\"sysC\":{6},\"emaC\":{7:0.0},\"slopeCps\":{8:0.00},\"cpuRpm\":{9},\"gpuRpm\":{10},\"firmwareMode\":{11}" + "}}",
                utc.ToString("o", CultureInfo.InvariantCulture), state, targetPct, reason,
                s.CpuTempC, s.GpuTempC, s.SysTempC, emaC, slopeCps, s.CpuFanRpm, s.GpuFanRpm, s.FirmwareMode);
        }

        public static string FormatTelemetryLine(DateTimeOffset utc, string state, int stageIndex, int targetPct, SensorSample s, double emaC, double slopeCps)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{{\"utc\":\"{0}\",\"state\":\"{1}\",\"stage\":{2},\"targetPct\":{3},\"targetCpuPct\":{4},\"targetGpuPct\":{5},\"cpuLoadPct\":{6},\"cpuC\":{7},\"gpuC\":{8},\"sysC\":{9},\"emaC\":{10:0.0},\"slopeCps\":{11:0.00},\"cpuRpm\":{12},\"gpuRpm\":{13},\"firmwareMode\":{14}" + "}}",
                utc.ToString("o", CultureInfo.InvariantCulture), state, stageIndex, targetPct,
                s.TargetCpuPct, s.TargetGpuPct, s.CpuLoadPct,
                s.CpuTempC, s.GpuTempC, s.SysTempC, emaC, slopeCps, s.CpuFanRpm, s.GpuFanRpm, s.FirmwareMode);
        }

        private static string FormatMonitorSample(double tSec, SensorSample s)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{{\"tSec\":{0:0.00},\"cpuTempC\":{1},\"gpuTempC\":{2},\"sysTempC\":{3},\"cpuFanRpm\":{4},\"gpuFanRpm\":{5},\"firmwareMode\":{6},\"targetCpuPct\":{7},\"targetGpuPct\":{8},\"pollUs\":{9:0.0}" + "}}",
                tSec, s.CpuTempC, s.GpuTempC, s.SysTempC, s.CpuFanRpm, s.GpuFanRpm, s.FirmwareMode, s.TargetCpuPct, s.TargetGpuPct, s.ReadMicroseconds);
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("ASSERT FAILED: " + msg);
        }

        private static SensorSample Mk(int cpu, int gpu, int sys, int mode, int tcpu, int tgpu)
        {
            return new SensorSample
            {
                CpuTempC = cpu,
                GpuTempC = gpu,
                SysTempC = sys,
                FirmwareMode = mode,
                TargetCpuPct = tcpu,
                TargetGpuPct = tgpu,
                Valid = true
            };
        }

        private static int RunSelfTest()
        {
            // 1. Cold idle stays AUTO
            var cfg = new FanConfig();
            var c = new StageController(cfg);
            Assert(c.Step(Mk(50, 0, 48, 1, 50, 50), 0).Action == TriggerAction.None, "Case 1a");
            Assert(c.CurrentStageIndex == 0, "Case 1b");

            // 2. Single transient spike is damped by EMA and does not trigger Stage 1
            var d = c.Step(Mk(78, 0, 55, 1, 50, 50), 1);
            Assert(d.Action == TriggerAction.None && c.CurrentStageIndex == 0, "Case 2: single spike ignored");

            // 3. Sustained heat at 76C steps up to CUSTOM_60 (Stage 1)
            c = new StageController(cfg);
            ControlDecision last = new ControlDecision();
            for (int t = 0; t <= 25; t++)
            {
                last = c.Step(Mk(76, 0, 56, 1, 50, 50), t);
                if (last.Action != TriggerAction.None) break;
            }
            Assert(last.Action == TriggerAction.SetCustom && last.TargetPercent == 60 && c.CurrentStageIndex == 1, "Case 3: stepped up to CUSTOM_60");

            // 4. Fast cooling slope suppresses non-critical step-up
            c = new StageController(cfg);
            for (int t = 0; t <= 8; t++) c.Step(Mk(80, 0, 58, 1, 50, 50), t); // warm EMA high
            c.ForceStage(1, 8);
            // Drop from 80 to 74 over 3 seconds => slope = -2 C/s, but EMA still ~77-78
            c.Step(Mk(78, 0, 58, 3, 60, 60), 9);
            c.Step(Mk(76, 0, 58, 3, 60, 60), 10);
            var slopeDec = c.Step(Mk(74, 0, 58, 3, 60, 60), 11);
            Assert(slopeDec.Action == TriggerAction.None && slopeDec.Reason == "steady_cooling_slope", "Case 4: cooling slope suppressed step-up");

            // 5. Critical raw temp >= 83C bypasses EMA, slope, and debounce immediately to MAX_100
            c = new StageController(cfg);
            c.Step(Mk(55, 0, 50, 1, 50, 50), 0);
            var crit = c.Step(Mk(83, 0, 55, 1, 50, 50), 1);
            Assert(crit.Action == TriggerAction.SetMax && crit.StageIndex == 4 && crit.TargetPercent == 100, "Case 5: critical bypass");

            // 6. Asymmetric step-down respects MinHoldSeconds and ExitSamples, one stage at a time
            c = new StageController(cfg);
            c.ForceStage(2, 0); // CUSTOM_70 (exit=71C)
            for (int t = 1; t <= 10; t++)
            {
                var holdDec = c.Step(Mk(65, 0, 55, 3, 70, 70), t);
                Assert(holdDec.Action == TriggerAction.None, "Case 6a: held during MinHoldSeconds");
            }
            ControlDecision stepDown = new ControlDecision();
            for (int t = 25; t <= 40; t++)
            {
                stepDown = c.Step(Mk(65, 0, 55, 3, 70, 70), t);
                if (stepDown.Action != TriggerAction.None) break;
            }
            Assert(stepDown.Action == TriggerAction.SetCustom && stepDown.StageIndex == 1 && stepDown.TargetPercent == 60, "Case 6b: stepped down one stage (70->60)");

            // 7. Direct multi-stage jump from AUTO to CUSTOM_80 on sustained 81C
            c = new StageController(cfg);
            ControlDecision jump = new ControlDecision();
            for (int t = 0; t <= 20; t++)
            {
                jump = c.Step(Mk(81, 0, 58, 1, 50, 50), t);
                if (jump.Action != TriggerAction.None) break;
            }
            Assert(jump.Action == TriggerAction.SetCustom && jump.StageIndex == 3 && jump.TargetPercent == 80, "Case 7: direct jump to CUSTOM_80");

            // 8. Chassis thermal soak (sysC >= 63C) lowers Stage 1->AUTO exit threshold by 2C (66->64C)
            c = new StageController(cfg);
            c.ForceStage(1, 0);
            for (int t = 1; t <= 35; t++)
            {
                var warmHold = c.Step(Mk(65, 0, 64, 3, 60, 60), t);
                Assert(warmHold.Action == TriggerAction.None, "Case 8a: warm chassis held at 65C");
            }
            ControlDecision coolRel = new ControlDecision();
            for (int t = 36; t <= 60; t++)
            {
                coolRel = c.Step(Mk(63, 0, 64, 3, 60, 60), t);
                if (coolRel.Action != TriggerAction.None) break;
            }
            Assert(coolRel.Action == TriggerAction.SetAuto && c.CurrentStageIndex == 0, "Case 8b: warm chassis released at <=64C");

            // 9. External override reasserts CUSTOM mode or wrong speed
            c = new StageController(cfg);
            c.ForceStage(1, 0);
            var modeOver = c.Step(Mk(72, 0, 58, 1, 60, 60), 2);
            Assert(modeOver.Action == TriggerAction.SetCustom && modeOver.Reason == "reassert_custom_mode_1", "Case 9a: mode override reasserted");
            var pctOver = c.Step(Mk(72, 0, 58, 3, 40, 60), 3);
            Assert(pctOver.Action == TriggerAction.SetCustom && pctOver.Reason == "reassert_custom_pct_40_60", "Case 9b: speed override reasserted");

            // 10. Invalid sensor fails closed to MAX_100 and never releases on invalid samples
            c = new StageController(cfg);
            Assert(c.Step(new SensorSample { Valid = false }, 1).Action == TriggerAction.None, "Case 10a");
            Assert(c.Step(new SensorSample { Valid = false }, 2).Action == TriggerAction.None, "Case 10b");
            var failDec = c.Step(new SensorSample { Valid = false }, 3);
            Assert(failDec.Action == TriggerAction.SetMax && failDec.Reason == "sensor_fail_safe", "Case 10c: fail-safe MAX");
            Assert(c.Step(new SensorSample { Valid = false }, 60).Action == TriggerAction.None && c.CurrentStageIndex == 4, "Case 10d: never released while invalid");

            // 11. Strict JSON parser handles bad types and preserves defaults / bounds
            var bad = FanConfig.Parse("{\"pollSeconds\":\"9\",\"emaTauSeconds\":true,\"minHoldSeconds\":1,\"criticalTempC\":150}");
            Assert(bad.PollSeconds == 1 && bad.EmaTauSeconds == 5.0 && bad.MinHoldSeconds == 5 && bad.CriticalTempC == 100 && bad.Stages.Count == 4, "Case 11: strict parser");

            // 12. Valid JSON formatting for transition & telemetry lines
            var sSample = Mk(65, 0, 58, 3, 60, 60);
            sSample.CpuFanRpm = 4411;
            sSample.GpuFanRpm = 4411;
            string tr = FormatTransitionLine(DateTimeOffset.UtcNow, "CUSTOM_60", 60, "test", sSample, 65.2, -0.15);
            string tl = FormatTelemetryLine(DateTimeOffset.UtcNow, "CUSTOM_60", 1, 60, sSample, 65.2, -0.15);
            Assert(tr.EndsWith("\"firmwareMode\":3}", StringComparison.Ordinal), "Case 12a: transition JSON");
            Assert(tl.EndsWith("\"firmwareMode\":3}", StringComparison.Ordinal) && tl.Contains("\"targetCpuPct\":60") && tl.Contains("\"cpuLoadPct\":"), "Case 12b: telemetry JSON");

            // 13. Warming slope (> 0.25 C/s) suppresses step-down even when EMA <= exitTempC
            c = new StageController(cfg);
            c.ForceStage(1, 0);
            c.Step(Mk(62, 0, 55, 3, 60, 60), 26);
            c.Step(Mk(63, 0, 55, 3, 60, 60), 27);
            c.Step(Mk(64, 0, 55, 3, 60, 60), 28);
            c.Step(Mk(65, 0, 55, 3, 60, 60), 29);
            var warmExit = c.Step(Mk(66, 0, 55, 3, 60, 60), 30); // slope = +1.0 C/s, EMA <= 66
            Assert(warmExit.Action == TriggerAction.None && warmExit.Reason == "steady_warming_exit_slope", "Case 13: warming exit slope suppressed");

            // 14. Raw peak above exitTempC + exitMaxRawAboveOffsetC suppresses step-down even when EMA <= exitTempC
            var rawGuardCfg = new FanConfig { WarmingSlopeExitSuppressCps = 10.0 };
            var cRaw = new StageController(rawGuardCfg);
            cRaw.ForceStage(1, 0);
            cRaw.Step(Mk(60, 0, 55, 3, 60, 60), 26);
            var rawExit = cRaw.Step(Mk(70, 0, 55, 3, 60, 60), 27); // EMA ~61.8 <= 66, raw 70 > 69
            Assert(rawExit.Action == TriggerAction.None && rawExit.Reason == "steady_raw_above_exit", "Case 14: raw peak above exit suppressed");

            Console.WriteLine("{\"selfTest\":\"PASS\",\"cases\":14}");
            return 0;
        }

        private static int RunMonitor(string[] args)
        {
            int seconds = int.Parse(args[1], CultureInfo.InvariantCulture);
            int intervalMs = int.Parse(args[2], CultureInfo.InvariantCulture);
            int abortTempC = int.Parse(args[3], CultureInfo.InvariantCulture);
            string outPath = args[4];
            string abortSentinel = outPath + ".abort";
            if (File.Exists(abortSentinel)) File.Delete(abortSentinel);

            var lines = new List<string>();
            bool aborted = false;
            var sw = Stopwatch.StartNew();

            using (var wmi = new AcerWmiBridge())
            {
                wmi.Connect();
                wmi.ReadFast(false);
                while (sw.Elapsed.TotalSeconds <= seconds + 0.05)
                {
                    double tSec = sw.Elapsed.TotalSeconds;
                    var s = wmi.ReadFast(true);
                    lines.Add(FormatMonitorSample(tSec, s));

                    if (s.Valid && s.CpuTempC >= abortTempC)
                    {
                        aborted = true;
                        File.WriteAllText(abortSentinel, s.CpuTempC.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(false));
                        break;
                    }
                    if (tSec + (intervalMs / 1000.0) > seconds + 0.25) break;
                    Thread.Sleep(intervalMs);
                }
            }

            var sb = new StringBuilder();
            sb.Append("{\n  \"aborted\": ").Append(aborted ? "true" : "false").Append(",\n  \"samples\": [\n    ");
            sb.Append(string.Join(",\n    ", lines.ToArray()));
            sb.Append("\n  ]\n}\n");
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            return 0;
        }

        public static int Main(string[] args)
        {
            try
            {
                if (args.Length > 0)
                {
                    if (args[0] == "--self-test") return RunSelfTest();
                    if (args[0] == "--monitor" && args.Length >= 5) return RunMonitor(args);
                    if (args[0] == "--status")
                    {
                        using (var wmi = new AcerWmiBridge())
                        {
                            wmi.Connect();
                            wmi.ReadFast(false);
                            var fast = wmi.ReadFast(false);
                            var full = wmi.ReadFast(true);
                            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "{{\"cpuTempC\":{0},\"gpuTempC\":{1},\"sysTempC\":{2},\"cpuFanRpm\":{3},\"gpuFanRpm\":{4},\"firmwareMode\":{5},\"targetCpuPct\":{6},\"targetGpuPct\":{7},\"twoSensorPollUs\":{8:F1},\"fullPollUs\":{9:F1},\"valid\":{10}}}",
                                full.CpuTempC, full.GpuTempC, full.SysTempC, full.CpuFanRpm, full.GpuFanRpm, full.FirmwareMode, full.TargetCpuPct, full.TargetGpuPct, fast.ReadMicroseconds, full.ReadMicroseconds, full.Valid ? "true" : "false"));
                            return 0;
                        }
                    }
                    if (args[0] == "--set-auto")
                    {
                        using (var wmi = new AcerWmiBridge()) { wmi.SetAuto(50); }
                        Console.WriteLine("{\"set\":\"AUTO\"}");
                        return 0;
                    }
                    if (args[0] == "--set-max")
                    {
                        using (var wmi = new AcerWmiBridge()) { wmi.SetMax100(); }
                        Console.WriteLine("{\"set\":\"MAX\"}");
                        return 0;
                    }
                    if (args[0] == "--set-custom" && args.Length >= 2)
                    {
                        int pct = int.Parse(args[1], CultureInfo.InvariantCulture);
                        using (var wmi = new AcerWmiBridge()) { wmi.SetCustom(pct); }
                        Console.WriteLine("{\"set\":\"CUSTOM\",\"percent\":" + pct + "}");
                        return 0;
                    }
                }

                ServiceBase.Run(new FanTriggerService(DefaultDir));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }
}
