#!/usr/bin/env node
// Read-only analyzer for AcerFanTrigger transitions.jsonl and telemetry.jsonl.
// Usage: node analyze-telemetry.mjs [--dir C:\ProgramData\AcerFanTrigger] [--since <ISO-UTC>]

import fs from 'node:fs';
import path from 'node:path';

const args = process.argv.slice(2);
let baseDir = 'C:\\ProgramData\\AcerFanTrigger';
let sinceIso = null;

for (let i = 0; i < args.length; i++) {
  if (args[i] === '--dir' && args[i + 1]) {
    baseDir = args[++i];
  } else if (args[i] === '--since' && args[i + 1]) {
    sinceIso = args[++i];
  }
}

const sinceMs = sinceIso ? Date.parse(sinceIso) : 0;

function readJsonl(fileNames) {
  const rows = [];
  for (const name of fileNames) {
    const full = path.join(baseDir, name);
    if (!fs.existsSync(full)) continue;
    for (const line of fs.readFileSync(full, 'utf8').split(/\r?\n/)) {
      if (!line.trim()) continue;
      try {
        const obj = JSON.parse(line);
        const t = Date.parse(obj.utc);
        if (!Number.isFinite(t) || t < sinceMs) continue;
        rows.push(obj);
      } catch {
        // Ignore truncated/malformed line during live rotation.
      }
    }
  }
  rows.sort((a, b) => Date.parse(a.utc) - Date.parse(b.utc));
  return rows;
}

function summarizeNums(arr) {
  if (!arr.length) return null;
  const s = [...arr].sort((a, b) => a - b);
  const avg = arr.reduce((a, b) => a + b, 0) / arr.length;
  const pct = (q) => s[Math.min(s.length - 1, Math.floor(s.length * q))];
  return {
    n: arr.length,
    min: s[0],
    avg: Number(avg.toFixed(1)),
    p50: pct(0.5),
    p95: pct(0.95),
    max: s[s.length - 1],
  };
}

const transitions = readJsonl(['transitions.jsonl.1', 'transitions.jsonl']);
const telemetry = readJsonl(['telemetry.jsonl.1', 'telemetry.jsonl']);

const stateCounts = {};
const reasonGroups = {};
const stageSeconds = {};
const activeCycles = [];
const retriggerGaps = [];
let activeStart = null;
let lastAuto = null;
let prev = null;

for (const r of transitions) {
  stateCounts[r.state] = (stateCounts[r.state] || 0) + 1;
  const group = String(r.reason || '')
    .replace(/_[\d.]+C$/, '_NC')
    .replace(/_\d+_\d+$/, '_P_P')
    .replace(/_\d+$/, '_N');
  reasonGroups[group] = (reasonGroups[group] || 0) + 1;

  const t = Date.parse(r.utc);
  if (prev) {
    const dt = (t - Date.parse(prev.utc)) / 1000;
    if (dt >= 0 && dt < 86400) {
      stageSeconds[prev.state] = (stageSeconds[prev.state] || 0) + dt;
    }
    if (prev.state === 'AUTO' && r.state !== 'AUTO' && r.state !== 'STOPPED_AUTO') {
      if (lastAuto !== null) {
        const gap = (t - lastAuto) / 1000;
        if (gap >= 0 && gap < 3600) retriggerGaps.push(gap);
      }
      activeStart = t;
    } else if (r.state === 'AUTO' && prev.state !== 'AUTO' && prev.state !== 'STOPPED_AUTO') {
      if (activeStart !== null) {
        activeCycles.push((t - activeStart) / 1000);
        activeStart = null;
      }
      lastAuto = t;
    }
  }
  prev = r;
}

const byStage = {};
for (const r of telemetry) {
  if (!byStage[r.state]) {
    byStage[r.state] = { cpuC: [], sysC: [], cpuRpm: [], gpuRpm: [], cpuLoadPct: [], slopeCps: [], gpuActive: 0 };
  }
  const b = byStage[r.state];
  if (Number.isFinite(r.cpuC)) b.cpuC.push(r.cpuC);
  if (Number.isFinite(r.sysC)) b.sysC.push(r.sysC);
  if (Number.isFinite(r.cpuRpm)) b.cpuRpm.push(r.cpuRpm);
  if (Number.isFinite(r.gpuRpm)) b.gpuRpm.push(r.gpuRpm);
  if (Number.isFinite(r.cpuLoadPct) && r.cpuLoadPct >= 0) b.cpuLoadPct.push(r.cpuLoadPct);
  if (Number.isFinite(r.slopeCps)) b.slopeCps.push(r.slopeCps);
  if (Number.isFinite(r.gpuC) && r.gpuC > 0) b.gpuActive++;
}

const report = {
  window: telemetry.length
    ? { from: telemetry[0].utc, to: telemetry[telemetry.length - 1].utc }
    : transitions.length
      ? { from: transitions[0].utc, to: transitions[transitions.length - 1].utc }
      : null,
  totals: {
    transitions: transitions.length,
    telemetrySamples: telemetry.length,
    completedActiveCycles: activeCycles.length,
  },
  stateCounts,
  reasonGroups,
  approxMinutesByStage: Object.fromEntries(
    Object.entries(stageSeconds).map(([k, v]) => [k, Number((v / 60).toFixed(1))])
  ),
  activeCycleSeconds: summarizeNums(activeCycles.map((x) => Number(x.toFixed(1)))),
  cyclesLe60s: activeCycles.filter((x) => x <= 60).length,
  retriggerGapLe60s: retriggerGaps.filter((x) => x <= 60).length,
  retriggerGapTotal: retriggerGaps.length,
  telemetryByStage: Object.fromEntries(
    Object.entries(byStage).map(([k, b]) => [
      k,
      {
        cpuC: summarizeNums(b.cpuC),
        sysC: summarizeNums(b.sysC),
        cpuRpm: summarizeNums(b.cpuRpm),
        gpuRpm: summarizeNums(b.gpuRpm),
        cpuLoadPct: summarizeNums(b.cpuLoadPct),
        slopeCps: summarizeNums(b.slopeCps),
        gpuActiveSamples: b.gpuActive,
      },
    ])
  ),
};

console.log(JSON.stringify(report, null, 2));
