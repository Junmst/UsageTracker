import { getDayEnd, getDayStart } from './format';

export type DistributionMergeMode = 'exact' | 'process' | 'continuous';

export interface DistributionSession {
  processName: string;
  start: number;
  end: number | null;
}

export interface DistributionSegment<TSession extends DistributionSession> {
  session: TSession;
  startMin: number;
  endMin: number;
}

// Prefix maxima retain overlapping sessions when binary-searching the visible range.
export function buildSegmentEndIndex(segments: readonly { endMin: number }[]): number[] {
  let end = -Infinity;
  return segments.map((segment) => (end = Math.max(end, segment.endMin)));
}

export function findSegmentRange(
  segments: readonly { startMin: number }[],
  endIndex: readonly number[],
  start: number,
  end: number
): [number, number] {
  let low = 0;
  let high = segments.length;
  while (low < high) {
    const mid = (low + high) >>> 1;
    if (endIndex[mid] < start) low = mid + 1;
    else high = mid;
  }
  const first = low;
  high = segments.length;
  while (low < high) {
    const mid = (low + high) >>> 1;
    if (segments[mid].startMin <= end) low = mid + 1;
    else high = mid;
  }
  return [first, low];
}

function sortSegmentsIfNeeded<TSession extends DistributionSession>(
  segments: DistributionSegment<TSession>[]
): DistributionSegment<TSession>[] {
  for (let index = 1; index < segments.length; index++) {
    if (segments[index - 1].startMin > segments[index].startMin) {
      return segments.sort((a, b) => a.startMin - b.startMin);
    }
  }
  return segments;
}

export function buildRowSegments<TSession extends DistributionSession>(
  sessions: readonly TSession[],
  orderedDates: readonly Date[],
  mergeMode: DistributionMergeMode,
  now = Date.now()
): DistributionSegment<TSession>[][] {
  const rows: DistributionSegment<TSession>[][] = orderedDates.map(() => []);
  if (orderedDates.length === 0 || sessions.length === 0) {
    return rows;
  }

  // 日界只计算一次；每条会话再二分定位相交的日期行，避免 O(会话 × 日期)。
  const dayStarts = orderedDates.map((date) => getDayStart(date).getTime());
  const dayEnds = orderedDates.map((date) => getDayEnd(date).getTime());
  const descending =
    dayStarts.length < 2 || dayStarts[0] >= dayStarts[dayStarts.length - 1];

  const pushSegment = (
    row: number,
    session: TSession,
    clippedStart: number,
    clippedEnd: number
  ) => {
    const dayStart = dayStarts[row];
    rows[row].push({
      session,
      startMin: (clippedStart - dayStart) / 60000,
      endMin: (clippedEnd - dayStart) / 60000,
    });
  };

  for (const session of sessions) {
    const end = session.end ?? now;

    if (descending) {
      // 行按日期倒序：找到第一个 dayStart < end 的行。
      let low = 0;
      let high = dayStarts.length;
      while (low < high) {
        const mid = (low + high) >> 1;
        if (dayStarts[mid] < end) high = mid;
        else low = mid + 1;
      }
      const firstRow = low;
      if (firstRow >= orderedDates.length) continue;

      // 再找到最后一个 dayEnd > session.start 的行。
      low = 0;
      high = dayEnds.length - 1;
      let lastRow = -1;
      while (low <= high) {
        const mid = (low + high) >> 1;
        if (dayEnds[mid] > session.start) {
          lastRow = mid;
          low = mid + 1;
        } else {
          high = mid - 1;
        }
      }
      if (lastRow < firstRow) continue;

      for (let row = firstRow; row <= lastRow; row++) {
        const clippedStart = Math.max(session.start, dayStarts[row]);
        const clippedEnd = Math.min(end, dayEnds[row]);
        if (clippedEnd > clippedStart) {
          pushSegment(row, session, clippedStart, clippedEnd);
        }
      }
      continue;
    }

    // 兼容升序日期输入：只遍历确实与本次会话相交的日期行。
    let low = 0;
    let high = dayEnds.length;
    while (low < high) {
      const mid = (low + high) >> 1;
      if (dayEnds[mid] > session.start) high = mid;
      else low = mid + 1;
    }
    for (let row = low; row < orderedDates.length; row++) {
      if (end <= dayStarts[row]) break;
      const clippedStart = Math.max(session.start, dayStarts[row]);
      const clippedEnd = Math.min(end, dayEnds[row]);
      if (clippedEnd > clippedStart) {
        pushSegment(row, session, clippedStart, clippedEnd);
      }
    }
  }

  return rows.map((rowSegments) => {
    const segments = sortSegmentsIfNeeded(rowSegments);
    if (mergeMode === 'exact') {
      return segments;
    }
    const merged: DistributionSegment<TSession>[] = [];
    for (const segment of segments) {
      const previous = merged[merged.length - 1];
      const sameProcess = previous?.session.processName === segment.session.processName;
      const closeEnough = segment.startMin <= (previous?.endMin ?? -Infinity) + 0.35;
      const canMerge = previous && closeEnough && (mergeMode === 'continuous' || sameProcess);
      if (canMerge) {
        previous.endMin = Math.max(previous.endMin, segment.endMin);
        continue;
      }
      merged.push({ ...segment });
    }
    return merged;
  });
}
