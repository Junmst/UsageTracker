import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import Module from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { build } from 'esbuild';
import React from 'react';
import { renderToString } from 'react-dom/server';

const directory = dirname(fileURLToPath(import.meta.url));
const require = createRequire(import.meta.url);
async function loadSource(file) {
  const path = join(directory, file);
  const result = await build({
    entryPoints: [path], bundle: true, write: false, platform: 'node', format: 'cjs',
    external: ['react', 'react-dom'], jsx: 'automatic',
  });
  const module = new Module(path);
  module.filename = path;
  module.paths = require.resolve.paths('react');
  module._compile(result.outputFiles[0].text, path);
  return module.exports;
}
const { assertDistributionResponse } = await loadSource('src/lib/distributionData.ts');
const { default: TimeDistribution } = await loadSource('src/components/TimeDistribution.tsx');
const { api, invalidateResponseCache } = await loadSource('src/lib/api.ts');

function response() {
  return {
    formatVersion: 2,
    dates: ['2026-12-30'],
    sessions: [{ id: 'one', processName: 'app', windowTitle: 'Window', manualSubject: 'Study' }],
    summary: { totalSeconds: 3600, sessionCount: 1, totalSessionCount: 1, runningCount: 0 },
    daily: [{ date: '2026-12-30', seconds: 3600 }],
    chartRows: [{ date: '2026-12-30', seconds: 3600, segments: [{ sessionId: 'one', startMin: 60, endMin: 120 }] }],
    mergeMode: 'exact', subject: null, dataVersion: 1,
  };
}

test('accepts current deduplicated distribution and resolves tooltip metadata', () => {
  const data = response();
  assert.doesNotThrow(() => assertDistributionResponse(data));
  assert.equal(data.sessions.find((session) => session.id === data.chartRows[0].segments[0].sessionId).windowTitle, 'Window');
});
test('accepts an empty range without manufacturing sessions', () => {
  const data = response();
  data.sessions = [];
  data.chartRows[0].segments = [];
  assert.doesNotThrow(() => assertDistributionResponse(data));
});
test('rejects an obsolete schema instead of throwing during React rendering', () => {
  const data = response();
  delete data.formatVersion;
  assert.throws(() => assertDistributionResponse(data), /刷新页面/);
});
test('rejects missing arrays and broken session references', () => {
  const data = response();
  data.chartRows[0].segments[0].sessionId = 'missing';
  assert.throws(() => assertDistributionResponse(data));
  delete data.sessions;
  assert.throws(() => assertDistributionResponse(data));
});
test('rejects invalid numbers and out-of-day coordinates', () => {
  const data = response();
  data.summary.totalSeconds = NaN;
  assert.throws(() => assertDistributionResponse(data));
  data.summary.totalSeconds = 3600;
  data.chartRows[0].segments[0].endMin = 1500;
  assert.throws(() => assertDistributionResponse(data));
});
test('rejects duplicate metadata and mismatched date rows', () => {
  const data = response();
  data.sessions.push({ ...data.sessions[0] });
  assert.throws(() => assertDistributionResponse(data));
  data.sessions.pop();
  data.chartRows[0].date = '2026-12-29';
  assert.throws(() => assertDistributionResponse(data));
});
test('API rejects the old shape and retries successfully with the current shape', async () => {
  const originalFetch = globalThis.fetch;
  try {
    globalThis.fetch = async () => ({ ok: true, json: async () => ({ dates: [], sessions: [] }) });
    await assert.rejects(api.distribution('2026-12-30', '2026-12-30', true), /刷新页面/);
    globalThis.fetch = async () => ({ ok: true, json: async () => response() });
    const result = await api.distribution('2026-12-30', '2026-12-30', true);
    assert.equal(result.chartRows[0].segments[0].sessionId, 'one');
  } finally {
    globalThis.fetch = originalFetch;
  }
});
test('API keeps service failures as errors rather than successful zero totals', async () => {
  const originalFetch = globalThis.fetch;
  try {
    globalThis.fetch = async () => ({ ok: false, status: 503 });
    await assert.rejects(api.distribution('2026-12-29', '2026-12-30', true), /503/);
  } finally {
    globalThis.fetch = originalFetch;
  }
});
test('cache invalidation prevents an old in-flight response from overwriting refreshed data', async () => {
  const originalFetch = globalThis.fetch;
  const calls = [];
  try {
    invalidateResponseCache();
    globalThis.fetch = (url) => new Promise((resolve) => calls.push({ url, resolve }));

    const oldRequest = api.distribution('2026-12-29', '2026-12-30');
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(calls.length, 1);

    invalidateResponseCache();
    const refreshedRequest = api.distribution('2026-12-29', '2026-12-30', true);
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(calls.length, 2);

    const fresh = response();
    fresh.dataVersion = 2;
    calls[1].resolve({ ok: true, json: async () => fresh });
    const freshResult = await refreshedRequest;
    assert.equal(freshResult.dataVersion, 2);

    const stale = response();
    stale.dataVersion = 1;
    calls[0].resolve({ ok: true, json: async () => stale });
    const staleResult = await oldRequest;
    assert.equal(staleResult.dataVersion, 1);

    const cached = await api.distribution('2026-12-29', '2026-12-30');
    assert.equal(cached.dataVersion, 2);
    assert.equal(calls.length, 2);
  } finally {
    globalThis.fetch = originalFetch;
    invalidateResponseCache();
  }
});
test('renders the actual chart component with ID-only segments', () => {
  const data = response();
  const theme = { panel: '#fff', border: '#ccc', textSecondary: '#444', accent: '#eab', accentSoft: '#fde', textPrimary: '#111' };
  const html = renderToString(React.createElement(TimeDistribution, { dates: data.dates, chartRows: data.chartRows, sessions: data.sessions, theme }));
  assert.match(html, /distribution-canvas/);
  assert.match(html, /distribution-toolbar/);
});
