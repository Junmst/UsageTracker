import { useEffect, useLayoutEffect, useMemo, useRef, useState, type MouseEvent as ReactMouseEvent, type PointerEvent as ReactPointerEvent } from 'react';
import LoadingTransition from '../components/LoadingTransition';
import DatePickerPopover from '../components/DatePickerPopover';
import DateRangePopover from '../components/DateRangePopover';
import SubjectBadge from '../components/SubjectBadge';
import { api, invalidateResponseCache, searchAllSessions } from '../lib/api';
import type { SessionDto, SubjectDefinition } from '../lib/api';
import { useDataChange } from '../lib/events';
import { formatDurationShort, formatHoursMinutes, formatDateKey, getTimeDistributionDate } from '../lib/format';

const PAGE_SIZE = 50;

const PREVIEW_SP_TODAY_TASKS = [
  { id: 'exam-notes', title: '国考资料整理', project: '国考备考', tags: ['资料整理', '复习计划'] },
  { id: 'release-notes', title: '整理项目发布说明', project: '时迹项目', tags: ['发布', '文档'] },
  { id: 'english-listening', title: '英语听力复习', project: '英语学习', tags: ['听力', '课程'] },
  { id: 'weekly-review', title: '整理本周复盘', project: '时迹项目', tags: ['周复盘'] },
];

type ContextMenuMode = 'category' | 'task';

export default function SessionsPage() {
  const [titleKeyword, setTitleKeyword] = useState('');
  const [titleQuery, setTitleQuery] = useState('');
  const [subjectKeyword, setSubjectKeyword] = useState('');
  const [subjectQuery, setSubjectQuery] = useState('');
  const [allHistory, setAllHistory] = useState(false);
  const [selectedDate, setSelectedDate] = useState(formatDateKey(getTimeDistributionDate(new Date())));
  const [sessionRange, setSessionRange] = useState<{ from: string; to: string } | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());
  const [subjectDefinitions, setSubjectDefinitions] = useState<SubjectDefinition[]>([]);
  const [actionMessage, setActionMessage] = useState('');
  const [actionBusy, setActionBusy] = useState(false);
  const [canUndoAction, setCanUndoAction] = useState(false);
  const [items, setItems] = useState<SessionDto[]>([]);
  const [total, setTotal] = useState(0);
  const [totalDurationSeconds, setTotalDurationSeconds] = useState(0);
  const [totalDurationLoading, setTotalDurationLoading] = useState(true);
  const [skip, setSkip] = useState(0);
  const [pageInput, setPageInput] = useState('1');
  const [loading, setLoading] = useState(true);
  const [contextMenu, setContextMenu] = useState<{ x: number; y: number } | null>(null);
  const [contextMenuMode, setContextMenuMode] = useState<ContextMenuMode>('category');
  const [collapsedContextMajors, setCollapsedContextMajors] = useState<Set<string>>(new Set());
  const [exitingIds, setExitingIds] = useState<Set<string>>(new Set());
  const [selectionBox, setSelectionBox] = useState<{ x: number; y: number; width: number; height: number } | null>(null);
  const tableRef = useRef<HTMLDivElement>(null);
  const rowRefs = useRef(new Map<string, HTMLDivElement>());
  const pointerRef = useRef<{ id: string; x: number; y: number; moved: boolean; pointerId: number } | null>(null);
  const suppressClickRef = useRef(false);
  const anchorIdRef = useRef<string | null>(null);
  const forceReloadRef = useRef<() => void>(() => undefined);
  const hasLoadedSessionsRef = useRef(false);

  const selectedItems = useMemo(() => items.filter((item) => selectedIds.has(item.id)), [items, selectedIds]);
  const selectedIdList = selectedId ? (selectedIds.has(selectedId) ? [...selectedIds] : [selectedId]) : [];

  // 记录已知大类名：SSE 刷新分类定义时保留用户当前的展开/折叠状态，
  // 不能整体重置（后台每 2 秒推送数据变更，会把刚展开的分类瞬间收起）
  const knownMajorsRef = useRef<Set<string> | null>(null);

  const refreshSubjects = () =>
    api.settings().then((value) => {
      const definitions = value.subjectDefinitions ?? [];
      setSubjectDefinitions(definitions);
      setCollapsedContextMajors((prev) => {
        const names = new Set(definitions.map((major) => major.name));
        const known = knownMajorsRef.current;
        knownMajorsRef.current = names;
        if (known === null) {
          // 首次加载：全部折叠
          return new Set(names);
        }
        const next = new Set<string>();
        for (const name of names) {
          if (prev.has(name) || !known.has(name)) {
            // 之前折叠的保持折叠；新出现的大类默认折叠；用户已展开的不动
            next.add(name);
          }
        }
        return next;
      });
    }).catch(() => undefined);

  useEffect(() => {
    void refreshSubjects();
  }, []);

  useEffect(() => {
    void api.settings().then((settings) => setSessionRange(settings.sessionsRange ?? null)).catch(() => undefined);
  }, []);

  useEffect(() => {
    let cancelled = false;
    let version = '';
    const load = async (options: { force?: boolean; silent?: boolean } = {}) => {
      const { force = false, silent = false } = options;
      try {
        const current = await api.searchVersion(true);
        if (!force && current.version === version) return;
        version = current.version;
        if (!silent && !hasLoadedSessionsRef.current) setLoading(true);
        const searchOptions = {
          date: selectedDate,
          allHistory,
          subjectQuery,
          rangeFrom: sessionRange?.from,
          rangeTo: sessionRange?.to,
        };
        const result = await api.search(titleQuery, skip, PAGE_SIZE, true, searchOptions);
        if (cancelled) return;
        hasLoadedSessionsRef.current = true;
        setItems(result.items);
        setTotal(result.totalCount);
        setTotalDurationLoading(true);
        void searchAllSessions(titleQuery, searchOptions, skip === 0 ? result : undefined)
          .then((allMatches) => {
            if (cancelled) return;
            setTotalDurationSeconds(allMatches.items.reduce((sum, item) => sum + (item.durationSeconds ?? 0), 0));
          })
          .catch(() => {
            if (!cancelled) setTotalDurationSeconds(0);
          })
          .finally(() => {
            if (!cancelled) setTotalDurationLoading(false);
          });
        const visible = new Set(result.items.map((item) => item.id));
        setSelectedIds((current) => new Set([...current].filter((id) => visible.has(id))));
        setSelectedId((currentId) => result.items.some((item) => item.id === currentId) ? currentId : null);
      } catch {
        // 保留当前列表，等待下一轮检测。
      } finally {
        if (!cancelled) {
          hasLoadedSessionsRef.current = true;
          setLoading(false);
        }
      }
    };

    void load({ force: true });
    forceReloadRef.current = () => void load({ force: true, silent: true });
    const timer = window.setInterval(() => void load(), 15000);
    const onFocus = () => void load();
    window.addEventListener('focus', onFocus);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
      window.removeEventListener('focus', onFocus);
    };
  }, [titleQuery, subjectQuery, skip, selectedDate, allHistory, sessionRange]);

  // FLIP：新记录在顶部渐显滑入，其余行平滑下移；删除时剩余行平滑上移。
  // 翻页/搜索/切日期（id 集合整体替换）不做动画，避免长距离漂移。
  const rowPositionsRef = useRef(new Map<string, number>());
  const prevIdsRef = useRef<string[]>([]);
  useLayoutEffect(() => {
    const currentIds = items.map((item) => item.id);
    const prevIds = prevIdsRef.current;
    const prevIdSet = new Set(prevIds);
    const currentPositions = new Map<string, number>();
    rowRefs.current.forEach((element, id) => {
      currentPositions.set(id, element.getBoundingClientRect().top);
    });

    // 顶部插入：上一轮的首行在本轮向下移动到第 insertedCount 位
    let insertedCount = 0;
    if (prevIds.length > 0 && currentIds.length >= prevIds.length) {
      const idx = currentIds.indexOf(prevIds[0]);
      if (idx > 0 && idx <= 8) insertedCount = idx;
    }
    // 纯删除：本轮所有 id 上一轮都存在，且数量变少
    const pureRemoval =
      prevIds.length > 0 &&
      currentIds.length < prevIds.length &&
      currentIds.every((id) => prevIdSet.has(id));
    const animate = insertedCount > 0 || pureRemoval;

    if (animate) {
      const enterIds = new Set<string>();
      if (insertedCount > 0) {
        for (let i = 0; i < insertedCount; i += 1) enterIds.add(currentIds[i]);
      }
      rowRefs.current.forEach((element, id) => {
        if (enterIds.has(id)) {
          element.classList.remove('row-flip');
          element.classList.add('row-entering');
          window.setTimeout(() => element.classList.remove('row-entering'), 480);
          return;
        }
        const before = rowPositionsRef.current.get(id);
        const after = currentPositions.get(id);
        if (before === undefined || after === undefined) return;
        const delta = before - after;
        if (Math.abs(delta) <= 0.5) return;
        // 第一帧放回旧位置，下一帧过渡到自然位置，形成平滑位移
        element.classList.remove('row-entering');
        element.style.transition = 'none';
        element.style.transform = `translateY(${delta}px)`;
        element.offsetHeight; // 强制 reflow
        element.style.transition = 'transform 0.38s cubic-bezier(0.22, 1, 0.36, 1)';
        element.style.transform = '';
        const clear = () => {
          element.style.transition = '';
          element.style.transform = '';
        };
        window.setTimeout(clear, 420);
      });
    }

    rowPositionsRef.current = currentPositions;
    prevIdsRef.current = currentIds;
  }, [items]);

  // 后台任何变化（手动分类、关键词自动重匹配、记录增删）：静默局部重载，不闪 loading、不等轮询
  // 同时刷新分类定义，保证右键菜单的分类列表与后台一致（新建分类后无需手动刷新）
  useDataChange(() => {
    forceReloadRef.current();
    void refreshSubjects();
  });

  const pageIndex = Math.floor(skip / PAGE_SIZE);
  const pageCount = Math.max(1, Math.ceil(total / PAGE_SIZE));

  useEffect(() => {
    setPageInput(String(pageIndex + 1));
  }, [pageIndex]);

  const jumpToPage = () => {
    const requested = Number.parseInt(pageInput, 10);
    if (!Number.isFinite(requested)) {
      setPageInput(String(pageIndex + 1));
      return;
    }
    const target = Math.min(pageCount, Math.max(1, requested));
    setPageInput(String(target));
    setSkip((target - 1) * PAGE_SIZE);
  };

  const runningCount = items.filter((item) => !item.endTime).length;
  const visibleSeconds = items.reduce((sum, item) => {
    const start = new Date(item.startTime);
    const end = item.endTime ? new Date(item.endTime) : null;
    return sum + (item.durationSeconds ?? (end ? (end.getTime() - start.getTime()) / 1000 : 0));
  }, 0);
  const hasSelectedDetail = selectedId !== null && items.some((item) => item.id === selectedId);

  useEffect(() => {
    if (!hasSelectedDetail && actionMessage && !canUndoAction) {
      setActionMessage('');
    }
  }, [actionMessage, canUndoAction, hasSelectedDetail]);

  const runSearch = () => {
    setSkip(0);
    setTitleQuery(titleKeyword.trim());
    setSubjectQuery(subjectKeyword.trim());
  };

  const clearTitle = () => {
    setTitleKeyword('');
    setTitleQuery('');
    setSkip(0);
  };

  const clearSubject = () => {
    setSubjectKeyword('');
    setSubjectQuery('');
    setSkip(0);
  };

  // 分类按“进程 + 窗口标题”生效：一次提交一个代表记录，后端会同步同进程同标题的全部记录。
  const setSelectedSubject = async (subject: string | null) => {
    const targets = selectedIdList.length > 0 ? selectedItems : [];
    const uniqueTargets: SessionDto[] = [];
    const seen = new Set<string>();
    targets.forEach((item) => {
      const key = `${item.processName}\u0000${item.windowTitle}`;
      if (seen.has(key)) return;
      seen.add(key);
      uniqueTargets.push(item);
    });
    if (uniqueTargets.length === 0) return;
    const historicalTargetCount = allHistory
      ? 0
      : targets.filter((item) => formatDateKey(getTimeDistributionDate(new Date(item.startTime))) < selectedDate).length;
    const hasHistoricalTargets = historicalTargetCount > 0;
    const hasOnlyHistoricalTargets = hasHistoricalTargets && historicalTargetCount === targets.length;
    setActionBusy(true);
    setActionMessage(allHistory
      ? `正在修改全历史分类（${uniqueTargets.length} 组进程/窗口）…`
      : `正在修改当日及未来的分类（${uniqueTargets.length} 组进程/窗口）…`);
    setContextMenu(null);
    try {
      await api.sessionCommand('session-bulk-set-subject', {
        sessions: uniqueTargets,
        subject,
        targetDate: allHistory ? null : selectedDate,
      });
      // 不预判最终分类：置空后后台会立即按关键词重新匹配（可能变为其他分类）。
      // 失效 GET 缓存后立即强刷拿后端实时解析结果；之后落盘变化再由 SSE 自动刷新。
      invalidateResponseCache();
      forceReloadRef.current();
      setActionMessage(subject === null
        ? (allHistory
            ? '已清除分类标记：全历史记录已按关键词重新匹配'
            : hasOnlyHistoricalTargets
              ? '当前日期模式不会清除更早的历史分类，本次所选记录未生效；如需修改，请切换日历日期后重试'
              : hasHistoricalTargets
                ? '已清除分类标记：当日及未来记录已按关键词重新匹配，更早的历史记录未修改；如需修改历史记录，请切换日历日期'
                : '已清除分类标记：当日及未来同进程同窗口名称的记录已按关键词重新匹配')
        : (allHistory
            ? '分类修改已完成：全历史中同进程同窗口名称的记录已处理'
            : hasOnlyHistoricalTargets
              ? '当前日期模式不会修改更早的历史记录，本次所选记录未生效；如需修改，请切换日历日期后重试'
              : hasHistoricalTargets
                ? '分类修改已完成：当日及未来记录已处理，更早的历史记录未修改；如需修改历史记录，请切换日历日期'
                : '分类修改已完成：当日及未来同进程同窗口名称的记录已处理'));
    } catch (error) {
      setActionMessage(error instanceof Error ? error.message : '修改失败');
    } finally {
      setActionBusy(false);
    }
  };

  const previewAssignSelectedTask = (task: (typeof PREVIEW_SP_TODAY_TASKS)[number]) => {
    const targetCount = selectedIdList.length;
    if (targetCount === 0) return;
    setContextMenu(null);
    setCanUndoAction(false);
    setActionMessage(`界面预览：${targetCount} 条所选记录已关联到 SP 任务“${task.title}”；真实保存待后端接入`);
  };

  const deleteSelected = async () => {
    const targets = selectedIdList.length > 0 ? selectedItems : [];
    if (targets.length === 0 || !window.confirm(`确定删除选中的 ${targets.length} 条记录吗？`)) return;
    setActionBusy(true);
    setActionMessage('正在删除…');
    setContextMenu(null);
    try {
      await api.bulkDeleteSessions(targets);
      const removed = new Set(targets.map((item) => item.id));
      const removedDurationSeconds = targets.reduce((sum, item) => sum + (item.durationSeconds ?? 0), 0);
      // 两阶段：先让被删行淡出，再移除节点，剩余行由 FLIP 平滑上移
      setSelectedIds(new Set());
      setSelectedId(null);
      setExitingIds(removed);
      await new Promise((resolve) => window.setTimeout(resolve, 240));
      setItems((current) => current.filter((entry) => !removed.has(entry.id)));
      setTotal((current) => Math.max(0, current - removed.size));
      setTotalDurationSeconds((current) => Math.max(0, current - removedDurationSeconds));
      setExitingIds(new Set());
      setCanUndoAction(true);
      setActionMessage(`已删除 ${removed.size} 条记录，可撤销`);
    } catch (error) {
      setActionMessage(error instanceof Error ? error.message : '删除失败');
    } finally {
      setActionBusy(false);
    }
  };

  const selectRange = (id: string, additive: boolean) => {
    const anchorIndex = anchorIdRef.current ? items.findIndex((item) => item.id === anchorIdRef.current) : -1;
    const targetIndex = items.findIndex((item) => item.id === id);
    if (anchorIndex < 0 || targetIndex < 0) {
      setSelectedIds(new Set([id]));
      setSelectedId(id);
      anchorIdRef.current = id;
      return;
    }
    const start = Math.min(anchorIndex, targetIndex);
    const end = Math.max(anchorIndex, targetIndex);
    setSelectedIds((current) => {
      const next = additive ? new Set(current) : new Set<string>();
      for (let index = start; index <= end; index += 1) next.add(items[index].id);
      return next;
    });
    setSelectedId(id);
  };

  const toggleRow = (id: string, modifiers?: { shiftKey?: boolean; ctrlKey?: boolean; metaKey?: boolean }) => {
    if (modifiers?.shiftKey) {
      selectRange(id, Boolean(modifiers.ctrlKey || modifiers.metaKey));
      return;
    }
    if (modifiers?.ctrlKey || modifiers?.metaKey) {
      setSelectedIds((current) => {
        const next = new Set(current);
        if (next.has(id)) next.delete(id);
        else next.add(id);
        return next;
      });
    } else {
      // 再次点击已唯一选中的行 → 取消选中；否则替换为单选
      if (selectedIds.size === 1 && selectedIds.has(id)) {
        setSelectedIds(new Set());
        setSelectedId(null);
        anchorIdRef.current = null;
        return;
      }
      setSelectedIds(new Set([id]));
    }
    setSelectedId(id);
    anchorIdRef.current = id;
  };

  const applyBoxSelection = (startX: number, startY: number, currentX: number, currentY: number) => {
    const container = tableRef.current;
    if (!container) return;
    const base = container.getBoundingClientRect();
    const left = Math.min(startX, currentX) - base.left;
    const top = Math.min(startY, currentY) - base.top;
    const right = Math.max(startX, currentX) - base.left;
    const bottom = Math.max(startY, currentY) - base.top;
    const next = new Set<string>();
    rowRefs.current.forEach((element, id) => {
      const rect = element.getBoundingClientRect();
      const rowLeft = rect.left - base.left;
      const rowTop = rect.top - base.top;
      const rowRight = rowLeft + rect.width;
      const rowBottom = rowTop + rect.height;
      if (rowRight >= left && rowLeft <= right && rowBottom >= top && rowTop <= bottom) next.add(id);
    });
    setSelectedIds(next);
    setSelectedId(next.size > 0 ? [...next][next.size - 1] : null);
  };

  const handleTablePointerDown = (event: ReactPointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return;
    const target = event.target as HTMLElement | null;
    if (target?.closest('input, button, select, textarea')) return;
    const row = target?.closest<HTMLElement>('[data-session-id]');
    pointerRef.current = { id: row?.dataset.sessionId ?? '', x: event.clientX, y: event.clientY, moved: false, pointerId: event.pointerId };
    // 注意：此处不做 setPointerCapture。按下即捕获会让随后的 click 事件重定向到表格容器，
    // 行上的 onClick 永远收不到，导致左键单击无法选中；改为拖动确认后在 move 里捕获。
  };

  const handleTablePointerMove = (event: ReactPointerEvent<HTMLDivElement>) => {
    const pointer = pointerRef.current;
    if (!pointer || pointer.pointerId !== event.pointerId) return;
    if (!pointer.moved && Math.abs(event.clientX - pointer.x) < 4 && Math.abs(event.clientY - pointer.y) < 4) return;
    if (!pointer.moved) {
      // 拖动确认后才捕获指针，保证拖出表格区域仍能持续框选。
      try { event.currentTarget.setPointerCapture(event.pointerId); } catch { /* 捕获失败不影响框选 */ }
    }
    pointer.moved = true;
    suppressClickRef.current = true;
    const container = tableRef.current;
    if (!container) return;
    const base = container.getBoundingClientRect();
    setSelectionBox({
      x: Math.min(pointer.x, event.clientX) - base.left,
      y: Math.min(pointer.y, event.clientY) - base.top,
      width: Math.abs(event.clientX - pointer.x),
      height: Math.abs(event.clientY - pointer.y),
    });
    applyBoxSelection(pointer.x, pointer.y, event.clientX, event.clientY);
  };

  const endTablePointer = (event: ReactPointerEvent<HTMLDivElement>) => {
    const pointer = pointerRef.current;
    if (!pointer || pointer.pointerId !== event.pointerId) return;
    pointerRef.current = null;
    setSelectionBox(null);
    if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId);
    // 点空白处（无命中行且未拖动）→ 清空所有选中
    const target = event.target as HTMLElement | null;
    const hitRow = target?.closest('[data-session-id]');
    if (!pointer.moved && !hitRow) {
      setSelectedIds(new Set());
      setSelectedId(null);
      anchorIdRef.current = null;
    }
    // 拖动后的那次 click 会被派发到捕获元素而不是行，suppress 标记不会被消费；
    // 延迟到 click 派发之后清空，避免吞掉下一次真实单击。
    window.setTimeout(() => { suppressClickRef.current = false; }, 0);
  };

  useEffect(() => {
    const closeMenu = () => setContextMenu(null);
    const onKeyDown = (event: KeyboardEvent) => {
      const target = event.target as HTMLElement | null;
      const editing = target?.tagName === 'INPUT' || target?.tagName === 'TEXTAREA' || target?.tagName === 'SELECT' || target?.isContentEditable;
      if ((event.key === 'Delete' || event.key === 'Backspace') && !editing && selectedIdList.length > 0) {
        event.preventDefault();
        void deleteSelected();
      }
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'a' && !editing) {
        event.preventDefault();
        if (items.length > 0) {
          setSelectedIds(new Set(items.map((item) => item.id)));
          setSelectedId(items[items.length - 1].id);
          anchorIdRef.current = items[0].id;
        }
      }
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'z' && !editing) {
        event.preventDefault();
        setActionBusy(true);
        void api.subjectCommand('undo').then(() => {
          setCanUndoAction(false);
          setActionMessage('已撤销上一步操作');
        }).catch((error) => setActionMessage(error instanceof Error ? error.message : '撤销失败')).finally(() => setActionBusy(false));
      }
      if (event.key === 'Escape') {
        closeMenu();
        setSelectedIds(new Set());
        setSelectedId(null);
      }
    };
    window.addEventListener('keydown', onKeyDown);
    window.addEventListener('click', closeMenu);
    return () => {
      window.removeEventListener('keydown', onKeyDown);
      window.removeEventListener('click', closeMenu);
    };
  }, [selectedId, selectedIdList.length, items]);

  useEffect(() => {
    const onWindowPointerUp = () => {
      if (pointerRef.current) {
        pointerRef.current = null;
        setSelectionBox(null);
        window.setTimeout(() => { suppressClickRef.current = false; }, 0);
      }
    };
    window.addEventListener('pointerup', onWindowPointerUp);
    return () => window.removeEventListener('pointerup', onWindowPointerUp);
  }, []);

  const handleRowContextMenu = (event: ReactMouseEvent<HTMLDivElement>, item: SessionDto) => {
    event.preventDefault();
    event.stopPropagation();
    if (!selectedIds.has(item.id)) {
      setSelectedIds(new Set([item.id]));
    }
    setSelectedId(item.id);
    anchorIdRef.current = item.id;
    // 每次打开右键菜单从现有分类菜单开始，并重置为全部收起
    setCollapsedContextMajors(new Set(subjectDefinitions.map((major) => major.name)));
    setContextMenuMode('category');
    // 菜单尺寸 240x340（与 CSS 一致），靠近视口右/下边缘时向内夹紧，避免被截断
    const menuWidth = 240;
    const menuHeight = 340;
    const edgeGap = 8;
    const x = Math.max(edgeGap, Math.min(event.clientX, window.innerWidth - menuWidth - edgeGap));
    const y = Math.max(edgeGap, Math.min(event.clientY, window.innerHeight - menuHeight - edgeGap));
    setContextMenu({ x, y });
  };

  return (
    <div className={`page${hasSelectedDetail ? ' has-detail-bar' : ''}`}>
      <div className="page-header">
        <div>
          <h2>使用明细</h2>
          <div className="page-subtitle">拖动框选 · Shift 起止多选 · Ctrl 加选 · Ctrl+A 全选当前页</div>
        </div>
        <div className="header-actions session-search">
          <DateRangePopover
            value={sessionRange}
            max={formatDateKey(getTimeDistributionDate(new Date()))}
            onChange={(value) => {
              setSessionRange(value);
              setSkip(0);
              void api.saveSessionsSettingsRange(value?.from ?? null, value?.to ?? null);
            }}
          />
          <button
            className={`toolbar-button${allHistory ? ' active' : ''}`}
            title={allHistory
              ? '全历史模式：修改分类将作用于同进程同窗口名称的全部历史记录'
              : '当前日期模式：修改分类只作用于当日（凌晨4点起）及未来的记录，更早的历史保持不变'}
            onClick={() => { setAllHistory((value) => !value); setSkip(0); }}
          >
            {allHistory ? '全历史' : '当前日期'}
          </button>
          <div className="search-shell search-field" title="标题关键字，支持 + 或、* 与、- 剔除、() 分组，如 咸鱼-哔哩哔哩">
            <span className="search-field-tag">标题</span>
            <input
              className="search-input"
              value={titleKeyword}
              placeholder="标题关键字"
              onChange={(event) => setTitleKeyword(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Enter') runSearch();
              }}
            />
            {titleKeyword && <button className="search-clear" onClick={clearTitle} aria-label="清除标题条件">×</button>}
          </div>
          <div className="search-shell search-field" title="分类名或 NULL（空分类），支持 + 或、* 与、- 剔除、() 分组，如 NULL+国考">
            <span className="search-field-tag">分类</span>
            <input
              className="search-input"
              value={subjectKeyword}
              placeholder="分类名 / NULL 空分类"
              onChange={(event) => setSubjectKeyword(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Enter') runSearch();
              }}
            />
            {subjectKeyword && <button className="search-clear" onClick={clearSubject} aria-label="清除分类条件">×</button>}
          </div>
          <button className="toolbar-button active" onClick={runSearch}>搜索</button>
          <DatePickerPopover value={selectedDate} align="right" disabled={allHistory} onChange={(value) => { setSelectedDate(value); setSkip(0); }} />
        </div>
      </div>

      {actionMessage && !hasSelectedDetail && canUndoAction && <div className="panel session-bulk-toolbar" role="status">
        <strong>{actionMessage}</strong>
        <button className="toolbar-button active" disabled={actionBusy} onClick={async () => { setActionBusy(true); try { await api.subjectCommand('undo'); setCanUndoAction(false); setActionMessage('已撤销删除'); } finally { setActionBusy(false); } }}>撤销删除</button>
      </div>}

      <div className="insight-strip sessions-insight">
        <div className="insight-item">
          <span className="insight-label">全部记录</span>
          <strong>{total.toLocaleString()}</strong>
          <span className="insight-note">匹配当前搜索条件</span>
        </div>
        <div className="insight-item">
          <span className="insight-label">全部时长</span>
          <strong>{totalDurationLoading ? '统计中…' : formatHoursMinutes(totalDurationSeconds)}</strong>
          <span className="insight-note">基于 {total.toLocaleString()} 条匹配记录</span>
        </div>
        <div className="insight-item">
          <span className="insight-label">当前页</span>
          <strong>{items.length}</strong>
          <span className="insight-note">每页最多 {PAGE_SIZE} 条</span>
        </div>
        <div className="insight-item">
          <span className="insight-label">本页时长</span>
          <strong>{formatHoursMinutes(visibleSeconds)}</strong>
          <span className="insight-note">{runningCount > 0 ? `${runningCount} 条进行中` : '暂无进行中会话'}</span>
        </div>
      </div>

      <LoadingTransition loading={loading} className="sessions-loading-transition">
        <div className="panel session-table-shell">
          <div
            className="session-table"
            ref={tableRef}
            onPointerDown={handleTablePointerDown}
            onPointerMove={handleTablePointerMove}
            onPointerUp={endTablePointer}
            onPointerCancel={endTablePointer}
          >
            {selectionBox && <div className="session-selection-box" style={{ left: selectionBox.x, top: selectionBox.y, width: selectionBox.width, height: selectionBox.height }} />}
            <div className="session-row session-head">
              <span>窗口标题</span>
              <span>进程</span>
              <span>开始时间</span>
              <span>使用时长</span>
              <span>分类</span>
            </div>
            {items.map((item) => {
              const start = new Date(item.startTime);
              const end = item.endTime ? new Date(item.endTime) : null;
              const seconds = item.durationSeconds ?? (end ? (end.getTime() - start.getTime()) / 1000 : 0);
              return (
                <div
                  className={`session-row${selectedIds.has(item.id) ? ' active' : ''}${exitingIds.has(item.id) ? ' row-exiting' : ''}`}
                  key={item.id}
                  data-session-id={item.id}
                  ref={(element) => {
                    if (element) rowRefs.current.set(item.id, element);
                    else rowRefs.current.delete(item.id);
                  }}
                  onContextMenu={(event) => handleRowContextMenu(event, item)}
                  onClick={(event) => {
                    if (suppressClickRef.current) {
                      suppressClickRef.current = false;
                      return;
                    }
                    toggleRow(item.id, event);
                  }}
                >
                  <span className="session-title ellipsis" title={item.windowTitle}>
                    <span className="session-title-dot" />
                    {item.windowTitle || '未命名窗口'}
                    {item.parallelActivities && item.parallelActivities.length > 0 && (
                      <span
                        className="parallel-badge"
                        title={`后台并行：${item.parallelActivities.map((activity) => activity.processName || activity.description).join('、')}`}
                      >并行</span>
                    )}
                  </span>
                  <span className="session-process ellipsis" title={item.processName}>{item.processName}</span>
                  <span className="session-start">{start.toLocaleString('zh-CN', { hour12: false })}</span>
                  <span className={`session-duration${!end ? ' running' : ''}`}>
                    {!end && <span className="live-dot" />}
                    {end ? formatDurationShort(seconds) : `进行中 · ${formatDurationShort(seconds)}`}
                    {seconds > 3600 && <small>{formatHoursMinutes(seconds)}</small>}
                  </span>
                  <SubjectBadge subject={item.manualSubject} />
                </div>
              );
            })}
            {!loading && items.length === 0 && <div className="loading loading-inline">没有匹配的记录</div>}
          </div>
        </div>
      </LoadingTransition>

      {contextMenu && <div className="session-context-menu" style={{ left: contextMenu.x, top: contextMenu.y }} onClick={(event) => event.stopPropagation()} onContextMenu={(event) => event.preventDefault()}>
        <div className={`session-context-switcher${contextMenuMode === 'task' ? ' is-task' : ''}`} role="tablist" aria-label="记录归类方式">
          <span className="session-context-switcher-indicator" aria-hidden="true" />
          <button id="session-context-category-tab" type="button" role="tab" aria-controls="session-context-category-panel" aria-selected={contextMenuMode === 'category'} className={`session-context-tab${contextMenuMode === 'category' ? ' active' : ''}`} onClick={() => setContextMenuMode('category')}>分类</button>
          <button id="session-context-task-tab" type="button" role="tab" aria-controls="session-context-task-panel" aria-selected={contextMenuMode === 'task'} className={`session-context-tab${contextMenuMode === 'task' ? ' active' : ''}`} onClick={() => setContextMenuMode('task')}>任务</button>
        </div>
        <div className="session-context-content">
        <div id="session-context-category-panel" role="tabpanel" aria-labelledby="session-context-category-tab" aria-hidden={contextMenuMode !== 'category'} className={`session-context-pane session-context-category-pane${contextMenuMode === 'category' ? ' is-active' : ''}`}>
          <button type="button" className="session-context-item danger-button" disabled={actionBusy} onClick={() => void deleteSelected()}>
            删除{selectedIdList.length > 1 ? `这 ${selectedIdList.length} 条记录` : '当前记录'}
          </button>
          <div className="session-context-divider" />
          <button type="button" className="session-context-item" disabled={actionBusy} onClick={() => void setSelectedSubject(null)}>设置为空分类</button>
          <div className="session-context-divider" />
          {subjectDefinitions.map((major) => {
            const collapsed = collapsedContextMajors.has(major.name);
            return <div className="session-context-group" key={major.name}>
              <div className="session-context-major-row">
                <button type="button" className="session-context-item session-context-major" disabled={actionBusy} onClick={() => void setSelectedSubject(major.name)}>直接归到{major.name}</button>
                <button type="button" className="session-context-collapse" onClick={() => setCollapsedContextMajors((current) => { const next = new Set(current); if (next.has(major.name)) next.delete(major.name); else next.add(major.name); return next; })} aria-label={`${collapsed ? '展开' : '折叠'}${major.name}分类`} aria-expanded={!collapsed}>{collapsed ? '＋' : '−'}</button>
              </div>
              {!collapsed && <>
                {(major.parents ?? []).map((parentItem) => <div className="session-context-subgroup" key={`${major.name}/${parentItem.name}`}>
                  <button type="button" className="session-context-item level-1" disabled={actionBusy} onClick={() => void setSelectedSubject(parentItem.name)}>↳ {parentItem.name}</button>
                  {(parentItem.children ?? []).map((child) => <button type="button" className="session-context-item level-2" key={`${major.name}/${parentItem.name}/${child}`} disabled={actionBusy} onClick={() => void setSelectedSubject(child)}>↳ {child}</button>)}
                </div>)}
                {(major.children ?? []).map((child) => <button type="button" className="session-context-item level-1" key={`${major.name}/${child}`} disabled={actionBusy} onClick={() => void setSelectedSubject(child)}>↳ {child}</button>)}
              </>}
            </div>;
          })}
        </div>
        <div id="session-context-task-panel" role="tabpanel" aria-labelledby="session-context-task-tab" aria-hidden={contextMenuMode !== 'task'} className={`session-context-pane session-context-task-pane${contextMenuMode === 'task' ? ' is-active' : ''}`}>
          <div className="session-context-task-heading"><strong>SP 当日任务</strong><span>界面预览</span></div>
          <div className="session-context-task-list" role="listbox" aria-label="SP 当日任务">
            {PREVIEW_SP_TODAY_TASKS.map((task) => (
              <button type="button" className="session-context-task" key={task.id} disabled={actionBusy} onClick={() => previewAssignSelectedTask(task)}>
                <strong>{task.title}</strong>
                <small>{task.project}{task.tags.length > 0 ? ` · ${task.tags.join(' · ')}` : ''}</small>
              </button>
            ))}
          </div>
        </div>
        </div>
      </div>}

      {hasSelectedDetail && (() => {
        const selected = items.find((item) => item.id === selectedId);
        if (!selected) return null;
        return <div className={`panel session-detail-panel${actionMessage ? ' has-action-message' : ''}`}>
          <div className="session-detail-main">
            <strong className="session-detail-title">{selected.windowTitle || selected.processName}</strong>
            <span className="toolbar-hint">{selected.manualSubject ?? '空分类'}{selected.manualSubject && selected.subjectSource === 'keyword' && selected.matchedKeywordRule ? `（匹配关键词：${selected.matchedKeywordRule}）` : null}{selected.manualSubject && selected.subjectSource === 'manual' ? '（手动指定）' : null}{selected.manualSubject && selected.subjectSource === 'stored' ? '（历史快照）' : null}</span>
          </div>
          {actionMessage && <div className="session-detail-action" role="status">
            <strong>{actionMessage}</strong>
            {canUndoAction && <button className="toolbar-button active" disabled={actionBusy} onClick={async () => { setActionBusy(true); try { await api.subjectCommand('undo'); setCanUndoAction(false); setActionMessage('已撤销删除'); } finally { setActionBusy(false); } }}>撤销删除</button>}
          </div>}
          <div className="session-detail-meta">
            <span className="toolbar-hint">{new Date(selected.startTime).toLocaleString('zh-CN', { hour12: false })} — {selected.endTime ? new Date(selected.endTime).toLocaleString('zh-CN', { hour12: false }) : '进行中'}</span>
            {selected.parallelActivities && selected.parallelActivities.length > 0 && <span className="toolbar-hint parallel-detail-line"><span className="parallel-badge">并行</span>{selected.parallelActivities.map((activity) => `${activity.processName || activity.description} ${formatDurationShort(activity.observedSeconds)}`).join('、')}（不计入时长）</span>}
          </div>
        </div>;
      })()}

      <div className="pager">
        <button className="toolbar-button" disabled={pageIndex === 0} onClick={() => setSkip(Math.max(0, skip - PAGE_SIZE))}>← 上一页</button>
        <input className="pager-input" aria-label="跳转页码" inputMode="numeric" pattern="[0-9]*" value={pageInput} onChange={(event) => setPageInput(event.target.value.replace(/\D/g, ''))} onKeyDown={(event) => { if (event.key === 'Enter') jumpToPage(); }} onBlur={jumpToPage} />
        <span className="pager-total">/ {pageCount}</span>
        <button className="toolbar-button" disabled={pageIndex + 1 >= pageCount} onClick={() => setSkip(skip + PAGE_SIZE)}>下一页 →</button>
      </div>
    </div>
  );
}
