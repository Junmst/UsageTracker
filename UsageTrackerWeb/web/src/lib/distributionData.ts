import type { DistributionResponse } from './api';

export const DISTRIBUTION_FORMAT_VERSION = 2;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function requireData(condition: unknown): asserts condition {
  if (!condition) {
    throw new Error('分布图数据格式与当前页面不一致，请刷新页面后重试。');
  }
}

function isNonNegativeNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0;
}

export function assertDistributionResponse(value: unknown): asserts value is DistributionResponse {
  requireData(isRecord(value) && value.formatVersion === DISTRIBUTION_FORMAT_VERSION);
  requireData(Array.isArray(value.dates) && value.dates.every((date) => typeof date === 'string'));
  requireData(Array.isArray(value.sessions) && Array.isArray(value.chartRows) && Array.isArray(value.daily));
  requireData(isRecord(value.summary));
  for (const key of ['totalSeconds', 'sessionCount', 'totalSessionCount', 'runningCount']) {
    requireData(isNonNegativeNumber(value.summary[key]));
  }
  requireData(value.mergeMode === 'exact' || value.mergeMode === 'process' || value.mergeMode === 'continuous');
  requireData(value.chartRows.length === value.dates.length);
  const sessionIds = new Set<string>();
  for (const session of value.sessions) {
    requireData(isRecord(session) && typeof session.id === 'string' && session.id.length > 0);
    requireData(typeof session.processName === 'string' && typeof session.windowTitle === 'string');
    requireData(session.manualSubject == null || typeof session.manualSubject === 'string');
    requireData(!sessionIds.has(session.id));
    sessionIds.add(session.id);
  }
  for (const [index, row] of value.chartRows.entries()) {
    requireData(isRecord(row) && row.date === value.dates[index]);
    requireData(isNonNegativeNumber(row.seconds) && Array.isArray(row.segments));
    for (const segment of row.segments) {
      requireData(isRecord(segment) && typeof segment.sessionId === 'string');
      requireData(sessionIds.has(segment.sessionId));
      requireData(isNonNegativeNumber(segment.startMin) && isNonNegativeNumber(segment.endMin));
      requireData(segment.endMin > segment.startMin && segment.endMin <= 1440);
    }
  }
  for (const point of value.daily) {
    requireData(isRecord(point) && typeof point.date === 'string' && isNonNegativeNumber(point.seconds));
  }
}
