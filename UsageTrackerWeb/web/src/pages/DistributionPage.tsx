import { useCallback, useEffect, useRef, useState } from 'react';
import LoadingTransition from '../components/LoadingTransition';
import TimeDistribution, { type DistributionMergeMode } from '../components/TimeDistribution';
import { api } from '../lib/api';
import type { DistributionResponse, SubjectDefinition } from '../lib/api';
import { useDataChange } from '../lib/events';
import { usePageActive } from '../lib/pageActivity';
import { formatDateKey, formatHoursMinutes, getTimeDistributionDate } from '../lib/format';
import type { ThemeController } from '../theme';

const RANGES = [
  { label: '7 天', days: 7 },
  { label: '14 天', days: 14 },
  { label: '30 天', days: 30 },
  { label: '60 天', days: 60 },
];

const REFRESH_INTERVAL_MS = 15000;

function isSameDistributionData(
  previous: DistributionResponse | null,
  next: DistributionResponse
): boolean {
  if (!previous || previous.mergeMode !== next.mergeMode || previous.subject !== next.subject ||
      previous.dataVersion !== next.dataVersion || previous.dates.length !== next.dates.length ||
      previous.sessions.length !== next.sessions.length || previous.chartRows.length !== next.chartRows.length ||
      previous.summary.totalSeconds !== next.summary.totalSeconds ||
      previous.summary.sessionCount !== next.summary.sessionCount ||
      previous.summary.totalSessionCount !== next.summary.totalSessionCount ||
      previous.summary.runningCount !== next.summary.runningCount) return false;
  if (previous.dates.some((date, index) => date !== next.dates[index])) return false;
  for (let index = 0; index < next.sessions.length; index++) {
    const oldSession = previous.sessions[index];
    const newSession = next.sessions[index];
    if (!oldSession || !newSession || oldSession.id !== newSession.id ||
        oldSession.processName !== newSession.processName ||
        oldSession.windowTitle !== newSession.windowTitle ||
        oldSession.manualSubject !== newSession.manualSubject) return false;
  }

  for (let rowIndex = 0; rowIndex < next.chartRows.length; rowIndex++) {
    const oldRow = previous.chartRows[rowIndex];
    const newRow = next.chartRows[rowIndex];
    if (oldRow.date !== newRow.date || oldRow.seconds !== newRow.seconds ||
        oldRow.segments.length !== newRow.segments.length) return false;
    for (let segmentIndex = 0; segmentIndex < newRow.segments.length; segmentIndex++) {
      const oldSegment = oldRow.segments[segmentIndex];
      const newSegment = newRow.segments[segmentIndex];
      if (oldSegment.startMin !== newSegment.startMin || oldSegment.endMin !== newSegment.endMin ||
          oldSegment.sessionId !== newSegment.sessionId) return false;
    }
  }
  return true;
}

interface Props {
  active: boolean;
  theme: ThemeController;
  subjects: SubjectDefinition[];
  mergeMode: DistributionMergeMode;
}

export default function DistributionPage({ active: pageActive, theme, subjects, mergeMode }: Props) {
  const [days, setDays] = useState(14);
  const [autoRefresh, setAutoRefresh] = useState(true);
  const [data, setData] = useState<DistributionResponse | null>(null);
  const [initialLoadComplete, setInitialLoadComplete] = useState(false);
  const [updatedAt, setUpdatedAt] = useState<Date | null>(null);
  const [refreshing, setRefreshing] = useState(false);
  const [refreshError, setRefreshError] = useState('');
  const [subjectFilter, setSubjectFilter] = useState<string | null>(null);
  const active = usePageActive() && pageActive;
  const [collapsedMajors, setCollapsedMajors] = useState<Set<string>>(new Set());
  const [collapsedParents, setCollapsedParents] = useState<Set<string>>(new Set());
  const [menuOpen, setMenuOpen] = useState(false);
  const [menuMounted, setMenuMounted] = useState(false);
  const [rangeMenuOpen, setRangeMenuOpen] = useState(false);
  const collapseDefaultsInitializedRef = useRef(false);
  const requestSequenceRef = useRef(0);
  const menuCloseTimerRef = useRef<number | null>(null);
  const rangeMenuCloseTimerRef = useRef<number | null>(null);
  const menuRef = useRef<HTMLDivElement>(null);
  const rangeMenuRef = useRef<HTMLDivElement>(null);

  const openMenu = () => {
    if (menuCloseTimerRef.current !== null) {
      window.clearTimeout(menuCloseTimerRef.current);
      menuCloseTimerRef.current = null;
    }
    setMenuMounted(true);
    setMenuOpen(true);
  };

  const closeMenu = () => {
    setMenuOpen(false);
    if (menuCloseTimerRef.current !== null) window.clearTimeout(menuCloseTimerRef.current);
    menuCloseTimerRef.current = window.setTimeout(() => {
      setMenuMounted(false);
      menuCloseTimerRef.current = null;
    }, 180);
  };

  const scheduleMenuClose = () => {
    if (menuCloseTimerRef.current !== null) window.clearTimeout(menuCloseTimerRef.current);
    menuCloseTimerRef.current = window.setTimeout(() => {
      closeMenu();
    }, 260);
  };

  const cancelRangeMenuClose = () => {
    if (rangeMenuCloseTimerRef.current !== null) {
      window.clearTimeout(rangeMenuCloseTimerRef.current);
      rangeMenuCloseTimerRef.current = null;
    }
  };

  const scheduleRangeMenuClose = () => {
    cancelRangeMenuClose();
    rangeMenuCloseTimerRef.current = window.setTimeout(() => {
      setRangeMenuOpen(false);
      rangeMenuCloseTimerRef.current = null;
    }, 220);
  };

  useEffect(() => () => {
    if (menuCloseTimerRef.current !== null) window.clearTimeout(menuCloseTimerRef.current);
    if (rangeMenuCloseTimerRef.current !== null) window.clearTimeout(rangeMenuCloseTimerRef.current);
    requestSequenceRef.current += 1;
  }, []);

  useEffect(() => {
    if (!active) {
      setMenuOpen(false);
      setMenuMounted(false);
      setRangeMenuOpen(false);
      cancelRangeMenuClose();
      return;
    }
    if (!menuOpen && !rangeMenuOpen) return;
    const onPointerDown = (event: MouseEvent) => {
      const target = event.target as Node;
      if (menuOpen && menuRef.current && !menuRef.current.contains(target)) closeMenu();
      if (rangeMenuOpen && rangeMenuRef.current && !rangeMenuRef.current.contains(target)) {
        cancelRangeMenuClose();
        setRangeMenuOpen(false);
      }
    };
    document.addEventListener('mousedown', onPointerDown);
    return () => document.removeEventListener('mousedown', onPointerDown);
  }, [active, menuOpen, rangeMenuOpen]);


  useEffect(() => {
    if (collapseDefaultsInitializedRef.current || subjects.length === 0) return;

    const majorKeys = new Set(subjects.map((major) => major.name));
    const parentKeys = new Set(
      subjects.flatMap((major) =>
        (major.parents ?? []).map((parent) => `${major.name}/${parent.name}`)
      )
    );
    setCollapsedMajors(majorKeys);
    setCollapsedParents(parentKeys);
    collapseDefaultsInitializedRef.current = true;
  }, [subjects]);

  const visibleTotalSeconds = data?.summary.totalSeconds ?? 0;
  const activeCount = data?.summary.runningCount ?? 0;

  const load = useCallback(async (forceRefresh = false) => {
    const sequence = ++requestSequenceRef.current;
    setRefreshing(true);
    if (forceRefresh) {
      setRefreshError('');
    }
    try {
      const today = getTimeDistributionDate(new Date());
      const from = new Date(today);
      from.setDate(from.getDate() - (days - 1));
      const result = await api.distribution(formatDateKey(from), formatDateKey(today), forceRefresh, subjectFilter, mergeMode);
      if (sequence !== requestSequenceRef.current) return;
      setData((previous) => isSameDistributionData(previous, result) ? previous : result);
      setUpdatedAt(new Date());
      setRefreshError('');
    } catch (error) {
      if (sequence === requestSequenceRef.current) {
        setRefreshError(error instanceof Error ? error.message : '分布图加载失败，请重试。');
      }
    } finally {
      if (sequence === requestSequenceRef.current) {
        setInitialLoadComplete(true);
        setRefreshing(false);
      }
    }
  }, [days, subjectFilter, mergeMode]);

  useEffect(() => {
    if (!active) return;
    void load();
  }, [active, load]);

  useEffect(() => {
    if (!active || !autoRefresh) return;
    const timer = setInterval(() => void load(), REFRESH_INTERVAL_MS);
    return () => clearInterval(timer);
  }, [active, autoRefresh, load]);

  // 后台数据/分类变化：当前可见时立即强刷（不等 15 秒自动刷新）
  useDataChange(() => void load(true), active);

  const distributionTheme = {
    panel: theme.colors.panel,
    border: theme.colors.border,
    textSecondary: theme.colors.textSecondary,
    accent: theme.colors.accent,
    accentSoft: theme.colors.accentSoft,
    textPrimary: theme.colors.textPrimary,
  };

  return (
    <div className="page distribution-page">
      <div className="page-header">
        <div>
          <div className="page-subtitle">
            {updatedAt && `更新于 ${updatedAt.toLocaleTimeString('zh-CN')}`}
            {refreshing && <span className="refresh-status"> · 正在刷新…</span>}
            {refreshError && <span className="refresh-status error"> · {refreshError}{data ? '（仍显示上次数据）' : ''}</span>}
            {data && ` · ${data.summary.sessionCount} / ${data.summary.totalSessionCount} 段`}
          </div>
        </div>
        <div className="header-actions">
          <div
            className={`range-wheel${rangeMenuOpen ? ' is-open' : ''}`}
            aria-label="时间范围选择"
            ref={rangeMenuRef}
            onPointerEnter={cancelRangeMenuClose}
            onPointerLeave={() => {
              if (rangeMenuOpen) scheduleRangeMenuClose();
            }}
          >
            <button
              className="toolbar-button range-wheel-current"
              aria-haspopup="menu"
              aria-expanded={rangeMenuOpen}
              onClick={() => {
                cancelRangeMenuClose();
                setRangeMenuOpen((open) => !open);
              }}
            >
              {RANGES.find((item) => item.days === days)?.label} ▾
            </button>
            <div className="range-wheel-options" role="menu">
              {RANGES.map((item) => (
                <button
                  key={item.days}
                  className={`range-wheel-option${days === item.days ? ' active' : ''}`}
                  role="menuitemradio"
                  aria-checked={days === item.days}
                  onClick={() => {
                    setDays(item.days);
                    setRangeMenuOpen(false);
                  }}
                >
                  {item.label}
                </button>
              ))}
            </div>
          </div>
          <button
            className={`toolbar-button${autoRefresh ? ' active' : ''}`}
            onClick={() => setAutoRefresh((v) => !v)}
          >
            自动刷新
          </button>
          <button
            className={`toolbar-button refresh-button${refreshing ? ' refreshing' : ''}`}
            onClick={() => void load(true)}
            disabled={refreshing}
            aria-busy={refreshing}
          >
            <span className="refresh-icon" aria-hidden="true">↻</span>
            {refreshing ? '刷新中…' : '立即刷新'}
          </button>

          <div
            className={`subject-filter${menuMounted ? ' menu-mounted' : ''}${menuOpen ? ' menu-open' : ''}`}
            ref={menuRef}
            onPointerEnter={() => {
              if (menuMounted) openMenu();
            }}
            onPointerLeave={() => {
              if (menuOpen) scheduleMenuClose();
            }}
          >
            <button
              className={`toolbar-button${subjectFilter ? ' active' : ''}`}
              aria-haspopup="menu"
              aria-expanded={menuOpen}
              onClick={() => (menuOpen ? closeMenu() : openMenu())}
            >
              {subjectFilter ?? '全部分类'} ▾
            </button>
            {menuMounted && (
              <div className="subject-filter-menu" role="menu">
                <button
                  className={`subject-filter-item${subjectFilter === null ? ' active' : ''}`}
                  onClick={() => {
                    setSubjectFilter(null);
                    closeMenu();
                  }}
                >
                  全部分类
                </button>
                {subjects.map((major) => {
                  const majorKey = major.name;
                  const isMajorCollapsed = collapseDefaultsInitializedRef.current
                    ? collapsedMajors.has(majorKey)
                    : true;
                  const parents = major.parents ?? [];
                  const directChildren = major.children ?? [];
                  const hasChildren = parents.length > 0 || directChildren.length > 0;
                  return (
                    <div className="subject-filter-major" key={majorKey}>
                      <div className="subject-filter-major-row">
                        <button
                          className={`subject-filter-item major-item${subjectFilter === major.name ? ' active' : ''}`}
                          onClick={() => {
                            setSubjectFilter(major.name);
                            closeMenu();
                          }}
                        >
                          <span className="subject-filter-level-dot" />
                          {major.name}
                        </button>
                        {hasChildren && (
                          <button
                            className="subject-filter-collapse major-collapse"
                            aria-label={`${isMajorCollapsed ? '展开' : '折叠'}${major.name}分类`}
                            aria-expanded={!isMajorCollapsed}
                            onClick={() => {
                              setCollapsedMajors((current) => {
                                const next = new Set(current);
                                if (next.has(majorKey)) next.delete(majorKey);
                                else next.add(majorKey);
                                return next;
                              });
                            }}
                          >
                            {isMajorCollapsed ? '＋' : '−'}
                          </button>
                        )}
                      </div>
                      {!isMajorCollapsed && (
                        <div className="subject-filter-major-children">
                          {parents.map((parent) => {
                            const parentKey = `${major.name}/${parent.name}`;
                            const children = parent.children ?? [];
                            const isCollapsed = collapseDefaultsInitializedRef.current
                              ? collapsedParents.has(parentKey)
                              : true;
                            return (
                              <div className="subject-filter-parent" key={parentKey}>
                                <div className="subject-filter-parent-row">
                                  <button
                                    className={`subject-filter-item level-1${subjectFilter === parent.name ? ' active' : ''}`}
                                    onClick={() => {
                                      setSubjectFilter(parent.name);
                                      closeMenu();
                                    }}
                                  >
                                    {parent.name}
                                  </button>
                                  {children.length > 0 && (
                                    <button
                                      className="subject-filter-collapse"
                                      aria-label={`${isCollapsed ? '展开' : '折叠'}${parent.name}子类`}
                                      aria-expanded={!isCollapsed}
                                      onClick={() => {
                                        setCollapsedParents((current) => {
                                          const next = new Set(current);
                                          if (next.has(parentKey)) next.delete(parentKey);
                                          else next.add(parentKey);
                                          return next;
                                        });
                                      }}
                                    >
                                      {isCollapsed ? '＋' : '−'}
                                    </button>
                                  )}
                                </div>
                                {!isCollapsed && children.map((child) => (
                                  <button
                                    key={child}
                                    className={`subject-filter-item level-2${subjectFilter === child ? ' active' : ''}`}
                                    onClick={() => {
                                      setSubjectFilter(child);
                                      closeMenu();
                                    }}
                                  >
                                    {child}
                                  </button>
                                ))}
                              </div>
                            );
                          })}
                          {directChildren.map((child) => (
                            <button
                              key={child}
                              className={`subject-filter-item level-1 direct-child${subjectFilter === child ? ' active' : ''}`}
                              onClick={() => {
                                setSubjectFilter(child);
                                closeMenu();
                              }}
                            >
                              {child}
                            </button>
                          ))}
                        </div>
                      )}
                    </div>
                  );
                })}
              </div>
            )}
          </div>
        </div>
      </div>

      <LoadingTransition loading={!initialLoadComplete} className="distribution-loading-transition">
        {!data && <div className="distribution-empty-state" role={refreshError ? 'alert' : 'status'}>
          <strong>{refreshError ? '时长分布加载失败' : '正在加载时长分布…'}</strong>
          <span>{refreshError || '正在读取并绘制分布数据。'}</span>
          {refreshError && <button className="toolbar-button" onClick={() => void load(true)}>重新加载</button>}
        </div>}
        {data ? (
        <div className="distribution-content">
          <div className="distribution-summary">
            <div className="distribution-summary-card featured">
              <span className="summary-icon">◴</span>
              <div><span>可视时长</span><strong>{formatHoursMinutes(visibleTotalSeconds)}</strong></div>
              <small>{subjectFilter ?? '全部分类'}</small>
            </div>
            <div className="distribution-summary-card">
              <span className="summary-icon">▥</span>
              <div><span>时间片段</span><strong>{data.summary.sessionCount}</strong></div>
              <small>共 {data.summary.totalSessionCount} 段</small>
            </div>
            <div className="distribution-summary-card">
              <span className="summary-icon">●</span>
              <div><span>当前进行中</span><strong>{activeCount}</strong></div>
              <small>{autoRefresh ? '自动更新已开启' : '自动更新已暂停'}</small>
            </div>
          </div>
          <TimeDistribution
            active={active}
            dates={data.dates}
            chartRows={data.chartRows}
            sessions={data.sessions}
            theme={distributionTheme}
            height="100%"
          />
        </div>
      ) : null}
      </LoadingTransition>
    </div>
  );
}
