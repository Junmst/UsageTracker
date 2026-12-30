import { assertDistributionResponse, DISTRIBUTION_FORMAT_VERSION } from './distributionData';

export interface SessionDto {
  id: string;
  processName: string;
  windowTitle: string;
  startTime: string;
  endTime?: string | null;
  manualSubject?: string | null;
  subjectSource?: string | null;
  matchedKeywordRule?: string | null;
  parallelActivities?: ParallelActivityDto[];
  lastCapturedAt?: string | null;
  durationSeconds?: number;
}

export interface ParallelActivityDto {
  processName: string;
  windowTitle: string;
  description: string;
  observedSeconds: number;
  countInTotal: boolean;
}

export interface BucketStat {
  key: string;
  seconds: number;
  sessionCount: number;
  /** 后台并行播放时长（秒），不计入总使用时长 */
  parallelSeconds?: number;
}

export interface DailyPoint {
  date: string;
  seconds: number;
}

export interface RangeSummary {
  from: string;
  to: string;
  seconds: number;
  trackedDays: number;
  sessionCount: number;
  processCount: number;
  daily: DailyPoint[];
  ranking: BucketStat[];
}

export interface Overview {
  date: string;
  todaySeconds: number;
  weekSeconds: number;
  monthSeconds: number;
  totalSeconds: number;
  trackedDays: number;
  sessionCount: number;
  earliestDate?: string | null;
  active?: SessionDto | null;
  databaseSizeMb: number;
}

export interface Meta {
  databasePath: string;
  databaseExists: boolean;
  databaseSizeMb: number;
  sessionCount: number;
  earliestDate?: string | null;
}

export interface DistributionSessionInfo {
  id: string;
  processName: string;
  windowTitle: string;
  manualSubject?: string | null;
}

export interface DistributionChartRow {
  date: string;
  seconds: number;
  segments: { sessionId: string; startMin: number; endMin: number }[];
}

export interface DistributionResponse {
  formatVersion: number;
  dates: string[];
  sessions: DistributionSessionInfo[];
  summary: { totalSeconds: number; sessionCount: number; totalSessionCount: number; runningCount: number };
  daily: DailyPoint[];
  chartRows: DistributionChartRow[];
  mergeMode: string;
  subject?: string | null;
  dataVersion?: number;
}

export interface StatisticsSummary {
  rows: BucketStat[];
  tree: SubjectNodeDto[];
  totalSeconds: number;
  totalParallelSeconds: number;
  sessionCount: number;
  groupCount: number;
}

export interface SubjectNodeDto {
  name: string;
  seconds: number;
  sessionCount: number;
  children: SubjectNodeDto[];
}

export interface SubjectDefinition {
  name: string;
  parents?: { name: string; children?: string[] }[] | null;
  children?: string[] | null;
}

export interface WebPreferences {
  overviewRange?: { from: string; to: string } | null;
  sessionsRange?: { from: string; to: string } | null;
}

export interface SavedHotkey {
  modifiers: number;
  key: number;
  gesture: string;
}

export interface LauncherConfig {
  browserHotkey: SavedHotkey | null;
  manualIdleHotkey: SavedHotkey | null;
  statusWindowHotkey: SavedHotkey | null;
  startupEnabled: boolean;
}

export interface HotkeySaveResult {
  gesture: string;
  registered: boolean;
}

export interface AgentStatus {
  running: boolean;
  tracking: boolean;
  isIdle: boolean;
  isManualIdle: boolean;
  isVideoPlayback?: boolean;
  activeProcessName?: string | null;
  activeWindowTitle?: string | null;
  activeStartTime?: string | null;
  lastCapturedAt?: string | null;
  error?: string;
}

export interface SettingsSnapshot {
  theme: string | null;
  themeAccentColor: string | null;
  themeAccentRecentColors: string[];
  themeAccentSlots: string[];
  subjectCount: number;
  subjectDefinitions: SubjectDefinition[];
  idleTimeoutMinutes?: number | null;
  compactWindowOpacity?: number | null;
  sessionsRange?: { from: string; to: string } | null;
}

export type SubjectDeleteBehavior = 'PreserveHistory' | 'MatchRules' | 'PromoteToParent' | 'MoveToCategory' | 'Clear';

export interface SubjectDeletePreview {
  removedSubjects: string[];
  affectedRecordCount: number;
  manualAssignmentCount: number;
  keywordRuleCount: number;
}

export interface SubjectManagementSnapshot {
  subjectDefinitions: SubjectDefinition[];
  keywordRules: Record<string, string[]>;
  parallelWhitelistProcesses: string[];
  deleteBehavior: SubjectDeleteBehavior | string;
  canUndo: boolean;
}

export interface SearchResult {
  items: SessionDto[];
  totalCount: number;
  totalDurationSeconds: number;
  pageDurationSeconds: number;
  runningCount: number;
}

export interface TransferPreview {
  filePath: string;
  kind: string;
  totalRecords: number;
  earliestStartTime?: string | null;
  latestStartTime?: string | null;
  nonConflictCount: number;
  conflictCount: number;
  subjectDefinitionCount: number;
  subjectKeywordRuleCount: number;
  theme?: string | null;
  themeAccentColor?: string | null;
  idleTimeoutMinutes?: number | null;
  manualIdleShortcutText?: string | null;
  subjectDeleteBehavior?: string | null;
}

export interface TransferExportResult {
  path: string;
  kind: string;
}


const responseCache = new Map<string, { value: unknown; expiresAt: number }>();
type PendingRequest = { generation: number; promise: Promise<unknown> };
const pendingRequests = new Map<string, PendingRequest>();
let cacheGeneration = 0;

// 后台数据/配置变更后清空 GET 缓存，并让旧的 in-flight 响应失去写回资格。
export function invalidateResponseCache(): void {
  cacheGeneration += 1;
  responseCache.clear();
  pendingRequests.clear();
}

// 清理已废弃的磁盘缓存库（看板关闭=后台常驻后不再需要，打开页面即自动清除旧版本残留）
try { indexedDB.deleteDatabase('shiji-http-cache'); } catch { /* 隐私模式等场景忽略 */ }

async function get<T>(url: string, ttlMs = 15_000, forceRefresh = false): Promise<T> {
  const cached = responseCache.get(url);
  if (!forceRefresh && cached && cached.expiresAt > Date.now()) {
    return cached.value as T;
  }

  const pending = pendingRequests.get(url);
  // A forced refresh must not attach to an older request that was already in flight.
  if (pending && !forceRefresh) {
    return pending.promise as Promise<T>;
  }

  const generation = cacheGeneration;
  let request: Promise<T>;
  request = fetch(url)
    .then(async (response) => {
      if (!response.ok) {
        throw new Error(`请求失败 ${response.status}：${url}`);
      }
      const value = (await response.json()) as T;
      const current = pendingRequests.get(url)?.promise === request;
      if (current && generation === cacheGeneration) {
        responseCache.set(url, { value, expiresAt: Date.now() + ttlMs });
      }
      return value;
    })
    .finally(() => {
      // Do not let an obsolete request delete or overwrite a newer request entry.
      if (pendingRequests.get(url)?.promise === request) {
        pendingRequests.delete(url);
      }
    });
  pendingRequests.set(url, { generation, promise: request });
  return request;
}

async function send<T>(url: string, method: 'POST' | 'DELETE', body?: unknown): Promise<T> {
  const response = await fetch(url, {
    method,
    headers: body ? { 'Content-Type': 'application/json' } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
  if (!response.ok) {
    let message = `请求失败 ${response.status}：${url}`;
    try {
      const errorData = await response.json();
      if (errorData?.message) message = errorData.message;
      else if (errorData?.detail) message = errorData.detail;
    } catch { /* 错误响应不是 JSON，用默认消息 */ }
    throw new Error(message);
  }
  if (response.status === 204) {
    return undefined as T;
  }
  return (await response.json()) as T;
}

export const api = {
  meta: () => get<Meta>('/api/meta'),
  overview: (date?: string, subject?: string | null, forceRefresh = false) =>
    get<Overview>(`/api/stats/overview?${new URLSearchParams({ ...(date ? { date } : {}), ...(subject ? { subject } : {}) })}`, 15_000, forceRefresh),
  daily: (days: number, subject?: string | null, forceRefresh = false) =>
    get<DailyPoint[]>(`/api/stats/daily?${new URLSearchParams({ days: String(days), ...(subject ? { subject } : {}) })}`, 15_000, forceRefresh),
  rangeSummary: (from: string, to: string, subject?: string | null, forceRefresh = false) =>
    get<RangeSummary>(`/api/stats/range-summary?${new URLSearchParams({ from, to, ...(subject ? { subject } : {}) })}`, 15_000, forceRefresh),
  ranking: (date: string, type: 'process' | 'subject' | 'title', top = 12, subject?: string | null, forceRefresh = false) =>
    get<BucketStat[]>(`/api/stats/ranking?${new URLSearchParams({ date, type, top: String(top), ...(subject ? { subject } : {}) })}`, 15_000, forceRefresh),
  distribution: async (from?: string, to?: string, forceRefresh = false, subject?: string | null, mergeMode = 'process') => {
    const result = await get<unknown>(
      `/api/stats/distribution?${new URLSearchParams({ ...(from ? { from, to: to ?? from } : {}), ...(subject ? { subject } : {}), mergeMode, formatVersion: String(DISTRIBUTION_FORMAT_VERSION) })}`,
      15_000,
      forceRefresh
    );
    assertDistributionResponse(result);
    return result;
  },
  statsSummary: (date: string, kind: 'process' | 'subject') =>
    get<StatisticsSummary>(`/api/stats/stats-summary?${new URLSearchParams({ date, kind })}`),
  subjectTree: (date: string) => get<SubjectNodeDto[]>(`/api/stats/subject-tree?date=${date}`),
  settings: () => get<SettingsSnapshot>('/api/settings'),
  saveAppearance: (theme: string, accent: string) => send<void>('/api/settings/appearance', 'POST', { theme, accent }),
  saveIdleTimeout: (minutes: number) => send<void>('/api/settings/idle-timeout', 'POST', { minutes }),
  saveCompactOpacity: (opacity: number) => send<void>('/api/settings/compact-opacity', 'POST', { opacity }),
  subjectManagement: (forceRefresh = false) => get<SubjectManagementSnapshot>('/api/subject-management', 0, forceRefresh),
  subjectCommand: (command: string, args: Record<string, unknown> = {}) => send<{ success: boolean; message?: string; data?: unknown }>('/api/subject-management/command', 'POST', { command, args }),
  previewSubjectDelete: (names: string[]) => api.subjectCommand('subject-delete-preview', { names }).then((result) => result as unknown as SubjectDeletePreview),
  executeSubjectDelete: (names: string[], behavior: SubjectDeleteBehavior, targetSubject?: string) => api.subjectCommand('subject-delete-execute', { names, behavior, targetSubject }),
  searchVersion: (forceRefresh = false) =>
    get<{ version: string }>('/api/search-version', 0, forceRefresh),
  search: (q: string, skip = 0, take = 50, forceRefresh = false, options?: { date?: string; allHistory?: boolean; mode?: string; subject?: string | null; subjectQuery?: string; rangeFrom?: string; rangeTo?: string }) =>
    get<SearchResult>(
      `/api/stats/search?${new URLSearchParams({ q, skip: String(skip), take: String(take), ...(options?.date ? { date: options.date } : {}), ...(options?.allHistory ? { allHistory: 'true' } : {}), ...(options?.mode ? { mode: options.mode } : {}), ...(options?.subject ? { subject: options.subject } : {}), ...(options?.subjectQuery ? { subjectQuery: options.subjectQuery } : {}), ...(options?.rangeFrom ? { rangeFrom: options.rangeFrom } : {}), ...(options?.rangeTo ? { rangeTo: options.rangeTo } : {}) })}`,
      15_000,
      forceRefresh
    ),
  active: (subject?: string | null, forceRefresh = false) =>
    get<SessionDto | null>(`/api/active?${new URLSearchParams(subject ? { subject } : {})}`, 0, forceRefresh),
  agentStatus: (forceRefresh = false) => get<AgentStatus>('/api/agent/status', 2_000, forceRefresh),
  startAgent: () => send<void>('/api/agent/start', 'POST'),
  restartAgent: () => send<void>('/api/agent/restart', 'POST'),
  enterManualIdle: () => send<void>('/api/agent/idle', 'POST'),
  exitAgent: () => send<void>('/api/agent/exit', 'POST'),
  sessionCommand: (command: string, args: Record<string, unknown> = {}) => send<void>('/api/session/command', 'POST', { command, args }),
  bulkDeleteSessions: (sessions: SessionDto[]) => send<{ deleted: number }>('/api/session/command', 'POST', { command: 'session-bulk-delete', args: { sessions } }),
  webPreferences: () => get<WebPreferences>('/api/web-preferences', 60_000),
  launcherConfig: (forceRefresh = false) => get<LauncherConfig>('/api/launcher/config', 0, forceRefresh),
  saveBrowserHotkey: (modifiers: number, key: number) =>
    send<HotkeySaveResult>('/api/launcher/browser-hotkey', 'POST', { modifiers, key }),
  saveIdleHotkey: (modifiers: number, key: number) =>
    send<HotkeySaveResult>('/api/launcher/idle-hotkey', 'POST', { modifiers, key }),
  saveStatusWindowHotkey: (modifiers: number, key: number) =>
    send<HotkeySaveResult>('/api/launcher/status-window-hotkey', 'POST', { modifiers, key }),
  setStartupEnabled: (enabled: boolean) => send<void>('/api/launcher/startup', 'POST', { enabled }),
  saveOverviewRange: (from: string, to: string) =>
    send<WebPreferences>('/api/web-preferences/range', 'POST', { from, to }),
  clearOverviewRange: () => send<void>('/api/web-preferences/range', 'DELETE'),
  saveSessionsRange: (from: string, to: string) => send<WebPreferences>('/api/web-preferences/sessions-range', 'POST', { from, to }),
  clearSessionsRange: () => send<void>('/api/web-preferences/sessions-range', 'DELETE'),
  saveSessionsSettingsRange: (from: string | null, to: string | null) => send<void>('/api/settings/sessions-range', 'POST', { from, to }),
  transferExport: (kind: 'usage' | 'settings' | 'full') => send<TransferExportResult>('/api/transfer/export', 'POST', { kind }),
  transferUpload: async (file: File) => {
    const form = new FormData();
    form.append('file', file);
    const response = await fetch('/api/transfer/upload', { method: 'POST', body: form });
    if (!response.ok) throw new Error(`上传失败 ${response.status}`);
    return (await response.json()) as { path: string; fileName: string; length: number };
  },
  transferPreview: (path: string, kind?: string) => send<TransferPreview>('/api/transfer/preview', 'POST', { path, kind }),
  transferPreviewSessions: (path: string) => send<SessionDto[]>('/api/transfer/preview-sessions', 'POST', { path }),
  transferImport: (path: string, dataMode: string, conflictStrategy: string, settingsMode: string) =>
    send<TransferPreview | { importedCount: number; settingsChangedCount: number }>('/api/transfer/import', 'POST', { path, dataMode, conflictStrategy, settingsMode }),
  transferDownloadUrl: (path: string) => `/api/transfer/download?path=${encodeURIComponent(path)}`,
};
