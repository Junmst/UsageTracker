import { useEffect, useMemo, useState } from 'react';
import SubjectFilterMenu from '../components/SubjectFilterMenu';
import type { SubjectDefinition } from '../lib/api';
import './TaskCenterPage.css';

type TaskStatus = 'current' | 'waiting' | 'completed';
type SubtaskStatus = 'completed' | 'current' | 'waiting';
interface PreviewMatchRule {
  id: string;
  taskId: string;
  enabled: boolean;
  subject: string;
}

interface PreviewSubtask {
  id: string;
  title: string;
  status: SubtaskStatus;
}

interface PreviewTask {
  id: string;
  title: string;
  spToday: boolean;
  spProject: string;
  spTags: string[];
  usageSubject: string;
  subtasks: PreviewSubtask[];
  status: TaskStatus;
  trackedMinutes: number;
  targetMinutes: number;
  updatedAt: string;
}

const PREVIEW_TASKS: PreviewTask[] = [
  {
    id: 'exam-notes',
    title: '国考资料整理',
    spToday: true,
    spProject: '国考备考',
    spTags: ['资料整理', '复习计划'],
    usageSubject: '学习 / 公考',
    subtasks: [
      { id: 'exam-sources', title: '整理参考资料', status: 'completed' },
      { id: 'exam-notes', title: '分类整理笔记', status: 'current' },
      { id: 'exam-index', title: '补充真题索引', status: 'waiting' },
    ],
    status: 'current',
    trackedMinutes: 166,
    targetMinutes: 140,
    updatedAt: '示例：刚刚识别',
  },
  {
    id: 'release-notes',
    title: '整理项目发布说明',
    spToday: true,
    spProject: '时迹项目',
    spTags: ['发布', '文档'],
    usageSubject: '项目 / 发布',
    subtasks: [
      { id: 'release-changes', title: '汇总版本变更', status: 'current' },
      { id: 'release-deploy', title: '补充部署说明', status: 'waiting' },
    ],
    status: 'waiting',
    trackedMinutes: 42,
    targetMinutes: 90,
    updatedAt: '示例：待识别',
  },
  {
    id: 'english-listening',
    title: '英语听力复习',
    spToday: true,
    spProject: '英语学习',
    spTags: ['听力', '课程'],
    usageSubject: '学习 / 英语',
    subtasks: [
      { id: 'english-unit', title: '完成本节听力练习', status: 'current' },
      { id: 'english-notes', title: '整理生词', status: 'waiting' },
    ],
    status: 'waiting',
    trackedMinutes: 14,
    targetMinutes: 45,
    updatedAt: '示例：待识别',
  },
  {
    id: 'weekly-review',
    title: '整理本周复盘',
    spToday: true,
    spProject: '时迹项目',
    spTags: ['周复盘'],
    usageSubject: '项目',
    subtasks: [
      { id: 'review-records', title: '回顾本周记录', status: 'completed' },
      { id: 'review-plan', title: '制定下周计划', status: 'completed' },
    ],
    status: 'completed',
    trackedMinutes: 60,
    targetMinutes: 60,
    updatedAt: '示例：已达到目标',
  },
  {
    id: 'tomorrow-study-plan',
    title: '整理下周学习计划',
    spToday: false,
    spProject: '学习规划',
    spTags: ['计划'],
    usageSubject: '学习',
    subtasks: [],
    status: 'waiting',
    trackedMinutes: 0,
    targetMinutes: 60,
    updatedAt: '示例：其他日期',
  },
];

const SP_TODAY_TASKS = PREVIEW_TASKS.filter((task) => task.spToday);
const SP_TODAY_TASK_IDS = new Set(SP_TODAY_TASKS.map((task) => task.id));

const INITIAL_MATCH_RULES: PreviewMatchRule[] = [
  { id: 'rule-exam-notes', taskId: 'exam-notes', enabled: true, subject: '学习 / 公考' },
  { id: 'rule-release-notes', taskId: 'release-notes', enabled: true, subject: '项目 / 发布' },
  { id: 'rule-english-listening', taskId: 'english-listening', enabled: true, subject: '学习 / 英语' },
  { id: 'rule-weekly-review', taskId: 'weekly-review', enabled: true, subject: '项目' },
  { id: 'rule-review-overlap', taskId: 'weekly-review', enabled: true, subject: '学习 / 公考' },
];

const STATUS_COPY: Record<TaskStatus, string> = {
  current: '进行中',
  waiting: '待匹配',
  completed: '已达目标',
};

const SUBTASK_COPY: Record<SubtaskStatus, string> = {
  completed: '已完成',
  current: '当前子任务',
  waiting: '待开始',
};

function Icon({ name, size = 18 }: { name: 'spark' | 'link' | 'pause' | 'play' | 'search' | 'alert' | 'check' | 'window' | 'clock' | 'chevron'; size?: number }) {
  const shared = { width: size, height: size, viewBox: '0 0 24 24', fill: 'none', 'aria-hidden': true as const };
  switch (name) {
    case 'spark':
      return <svg {...shared}><path d="m12 3 1.5 5.5L19 10l-5.5 1.5L12 17l-1.5-5.5L5 10l5.5-1.5L12 3Z" stroke="currentColor" strokeWidth="1.7" strokeLinejoin="round"/><path d="m19 16 .75 2.25L22 19l-2.25.75L19 22l-.75-2.25L16 19l2.25-.75L19 16Z" fill="currentColor"/></svg>;
    case 'link':
      return <svg {...shared}><path d="M9.5 14.5 14.5 9.5M8 16H6.5a4.5 4.5 0 0 1 0-9H10m4 0h3.5a4.5 4.5 0 0 1 0 9H14" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round"/></svg>;
    case 'pause':
      return <svg {...shared}><path d="M9 6v12M15 6v12" stroke="currentColor" strokeWidth="2.3" strokeLinecap="round"/></svg>;
    case 'play':
      return <svg {...shared}><path d="m9 6 10 6-10 6V6Z" fill="currentColor" stroke="currentColor" strokeWidth="1.5" strokeLinejoin="round"/></svg>;
    case 'search':
      return <svg {...shared}><circle cx="10.8" cy="10.8" r="6.3" stroke="currentColor" strokeWidth="1.7"/><path d="m15.5 15.5 4 4" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round"/></svg>;
    case 'alert':
      return <svg {...shared}><path d="m12 3 9 16H3l9-16Z" stroke="currentColor" strokeWidth="1.7" strokeLinejoin="round"/><path d="M12 9v4m0 3h.01" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round"/></svg>;
    case 'check':
      return <svg {...shared}><path d="m5 12.5 4.2 4.2L19 7" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round"/></svg>;
    case 'window':
      return <svg {...shared}><rect x="3.5" y="4.5" width="17" height="15" rx="2.5" stroke="currentColor" strokeWidth="1.7"/><path d="M4 9h16" stroke="currentColor" strokeWidth="1.7"/><circle cx="7" cy="6.8" r=".65" fill="currentColor"/><circle cx="9.5" cy="6.8" r=".65" fill="currentColor"/></svg>;
    case 'clock':
      return <svg {...shared}><circle cx="12" cy="12" r="8.5" stroke="currentColor" strokeWidth="1.7"/><path d="M12 7v5l3.5 2" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round"/></svg>;
    case 'chevron':
      return <svg {...shared}><path d="m8 10 4 4 4-4" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round"/></svg>;
  }
}

function formatDuration(minutes: number) {
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  if (!hours) return `${rest} 分钟`;
  return rest ? `${hours} 小时 ${rest} 分钟` : `${hours} 小时`;
}

function getTaskProgress(task: PreviewTask) {
  const target = Math.max(0, task.targetMinutes);
  const tracked = Math.max(0, task.trackedMinutes);
  const overtime = Math.max(0, tracked - target);
  const scale = Math.max(1, target + overtime);
  const overTarget = task.trackedMinutes > task.targetMinutes;
  const state = overTarget ? 'overtime' : task.status === 'completed' ? 'completed' : 'incomplete';
  return {
    state,
    overtime,
    percent: Math.round((tracked / Math.max(1, target)) * 100),
    targetUsedPercent: (Math.min(tracked, target) / scale) * 100,
    targetRemainingPercent: (Math.max(target - tracked, 0) / scale) * 100,
    overtimePercent: (overtime / scale) * 100,
  };
}

function getMatchingRules(task: PreviewTask, rules: PreviewMatchRule[]) {
  return rules.filter((rule) => rule.enabled
    && SP_TODAY_TASK_IDS.has(rule.taskId)
    && Boolean(rule.subject.trim())
    && rule.subject === task.usageSubject);
}

function hasRuleConflict(task: PreviewTask, rules: PreviewMatchRule[]) {
  return new Set(getMatchingRules(task, rules).map((rule) => rule.taskId)).size > 1;
}

function getConflictCandidateTasks(task: PreviewTask, rules: PreviewMatchRule[]) {
  const targetIds = [...new Set(getMatchingRules(task, rules).map((rule) => rule.taskId))];
  return targetIds
    .map((taskId) => SP_TODAY_TASKS.find((candidate) => candidate.id === taskId))
    .filter((candidate): candidate is PreviewTask => Boolean(candidate));
}

function TaskCenterPage({ subjects }: { subjects: SubjectDefinition[] }) {
  const [selectedId, setSelectedId] = useState(SP_TODAY_TASKS[0].id);
  const [query, setQuery] = useState('');
  const [activeTab, setActiveTab] = useState<'tasks' | 'rules'>('tasks');
  const [rules, setRules] = useState(INITIAL_MATCH_RULES);
  const [ruleTaskId, setRuleTaskId] = useState(SP_TODAY_TASKS[0].id);
  const [ruleTaskQuery, setRuleTaskQuery] = useState('');
  const [ruleDraft, setRuleDraft] = useState<PreviewMatchRule | null>(null);
  const [ruleError, setRuleError] = useState('');
  const [ruleNotice, setRuleNotice] = useState('');
  const [automationPaused, setAutomationPaused] = useState(false);
  const [linkedStartup, setLinkedStartup] = useState(false);
  const [launchPreview, setLaunchPreview] = useState(false);
  const [conflictDialogOpen, setConflictDialogOpen] = useState(false);
  const [conflictChoice, setConflictChoice] = useState<string | 'hold' | null>(null);
  const [conflictResolution, setConflictResolution] = useState<'pending' | 'confirmed' | 'hold'>('pending');
  const [conflictResolutionTaskId, setConflictResolutionTaskId] = useState<string | null>(null);

  useEffect(() => {
    if (!conflictDialogOpen) return;
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setConflictDialogOpen(false);
    };
    window.addEventListener('keydown', closeOnEscape);
    return () => window.removeEventListener('keydown', closeOnEscape);
  }, [conflictDialogOpen]);

  const visibleTasks = useMemo(() => {
    const normalizedQuery = query.trim().toLocaleLowerCase();
    return SP_TODAY_TASKS.filter((task) => {
      const searchable = [task.title, task.spProject, task.usageSubject, ...task.spTags].join(' ').toLocaleLowerCase();
      return !normalizedQuery || searchable.includes(normalizedQuery);
    });
  }, [query]);

  const visibleRuleTasks = useMemo(() => {
    const normalizedQuery = ruleTaskQuery.trim().toLocaleLowerCase();
    return SP_TODAY_TASKS.filter((task) => {
      const searchable = [task.title, task.spProject, task.usageSubject, ...task.spTags].join(' ').toLocaleLowerCase();
      return !normalizedQuery || searchable.includes(normalizedQuery);
    });
  }, [ruleTaskQuery]);

  const selectedTask = SP_TODAY_TASKS.find((task) => task.id === selectedId) ?? SP_TODAY_TASKS[0];
  const ruleTask = SP_TODAY_TASKS.find((task) => task.id === ruleTaskId) ?? SP_TODAY_TASKS[0];
  const selectedTaskRules = rules.filter((rule) => rule.taskId === selectedTask.id);
  const selectedTaskMatches = getMatchingRules(selectedTask, rules);
  const selectedTaskRuleConflict = new Set(selectedTaskMatches.map((rule) => rule.taskId)).size > 1;
  const selectedTaskDisplayRule = selectedTaskMatches[0] ?? selectedTaskRules.find((rule) => rule.enabled) ?? selectedTaskRules[0] ?? null;
  const ruleTaskRules = rules.filter((rule) => rule.taskId === ruleTaskId);
  const ruleTaskEnabledCount = ruleTaskRules.filter((rule) => rule.enabled).length;
  const selectedProgress = getTaskProgress(selectedTask);
  const overtime = Math.max(0, selectedTask.trackedMinutes - selectedTask.targetMinutes);
  const conflictCount = SP_TODAY_TASKS.filter((task) => hasRuleConflict(task, rules)).length;
  const selectedConflictPending = selectedTaskRuleConflict && conflictResolution === 'pending';
  const selectedConflictHeld = selectedTaskRuleConflict && conflictResolution === 'hold';
  const statusLabel = selectedTaskRuleConflict
    ? conflictResolution === 'confirmed'
      ? `已确认：${SP_TODAY_TASKS.find((task) => task.id === conflictResolutionTaskId)?.title ?? '目标任务'}`
      : conflictResolution === 'hold' ? '保持不控制' : '匹配冲突'
    : STATUS_COPY[selectedTask.status];

  const openConflictDialog = () => {
    const conflictTask = SP_TODAY_TASKS.find((task) => hasRuleConflict(task, rules));
    if (!conflictTask) return;
    setSelectedId(conflictTask.id);
    setConflictChoice(null);
    setConflictDialogOpen(true);
  };

  const confirmConflictChoice = () => {
    if (!conflictChoice) return;
    setConflictResolution(conflictChoice === 'hold' ? 'hold' : 'confirmed');
    setConflictResolutionTaskId(conflictChoice === 'hold' ? null : conflictChoice);
    setConflictDialogOpen(false);
  };

  const createRule = () => {
    setRuleDraft({
      id: `preview-rule-${Date.now()}`,
      taskId: ruleTaskId,
      enabled: true,
      subject: '',
    });
    setRuleError('');
    setRuleNotice('');
  };

  const editRule = (rule: PreviewMatchRule) => {
    if (ruleDraft) {
      setRuleError('请先保存或取消当前规则编辑，再切换其他规则。');
      return;
    }
    setRuleDraft({ ...rule });
    setRuleError('');
    setRuleNotice('');
  };

  const saveRule = () => {
    if (!ruleDraft) return;
    const subject = ruleDraft.subject.trim();
    if (!subject) {
      setRuleError('请选择时迹分类。');
      return;
    }
    const normalizedRule = {
      ...ruleDraft,
      taskId: ruleTaskId,
      subject,
    };
    setRules((current) => {
      const exists = current.some((rule) => rule.id === normalizedRule.id);
      return exists
        ? current.map((rule) => rule.id === normalizedRule.id ? normalizedRule : rule)
        : [...current, normalizedRule];
    });
    setRuleDraft(null);
    setRuleError('');
    setRuleNotice('规则已保存到当前预览。');
    setConflictResolution('pending');
    setConflictResolutionTaskId(null);
  };

  const toggleRule = (ruleId: string, enabled: boolean) => {
    setRules((current) => current.map((rule) => rule.id === ruleId ? { ...rule, enabled } : rule));
    if (ruleDraft?.id === ruleId) setRuleDraft({ ...ruleDraft, enabled });
    setRuleNotice(enabled ? '规则已启用（预览）。' : '规则已停用（预览）。');
    setConflictResolution('pending');
    setConflictResolutionTaskId(null);
  };

  const deleteRule = (ruleId: string) => {
    setRules((current) => current.filter((rule) => rule.id !== ruleId));
    if (ruleDraft?.id === ruleId) setRuleDraft(null);
    setRuleNotice('规则已从当前预览移除。');
    setConflictResolution('pending');
    setConflictResolutionTaskId(null);
  };

  const selectRuleTask = (taskId: string) => {
    if (ruleDraft && ruleDraft.taskId !== taskId) {
      setRuleError('请先保存或取消当前规则编辑，再切换 SP 任务。');
      return;
    }
    setRuleTaskId(taskId);
    setRuleError('');
    setRuleNotice('');
  };

  return (
    <div className="page task-management-page">
      <header className="tm-header">
        <div className="tm-heading-copy">
          <h2>任务管理</h2>
          <p>根据使用活动自动管理 SP 任务计时。</p>
        </div>
        <div className="tm-preview-badge"><span className="tm-preview-dot" />界面预览</div>
      </header>

      <section className="tm-connection-strip" aria-label="SP 连接状态">
        <div className="tm-connection-main">
          <div className="tm-connection-icon"><Icon name="link" size={19} /></div>
          <div className="tm-connection-copy">
            <strong>Super Productivity</strong>
            <span>尚未连接</span>
          </div>
        </div>
        <div className="tm-connection-meta">
          <span className={`tm-conflict-summary${conflictResolution === 'confirmed' ? ' resolved' : ''}`}>
            <Icon name={conflictResolution === 'confirmed' ? 'check' : 'alert'} size={15} />
            {conflictResolution === 'confirmed' ? '冲突已确认' : conflictResolution === 'hold' ? `${conflictCount} 项保持不控制` : `${conflictCount} 项待确认`}
          </span>
        </div>
        <div className="tm-connection-actions">
          <button className="tm-launch-button" type="button" onClick={() => setLaunchPreview(true)}>
            <Icon name="play" size={14} />{launchPreview ? '再次启动 SP' : '手动启动 SP'}
          </button>
          <button
            className={`tm-linked-startup${linkedStartup ? ' enabled' : ''}`}
            type="button"
            role="switch"
            aria-checked={linkedStartup}
            aria-label="时迹启动时同时启动 Super Productivity"
            onClick={() => setLinkedStartup((enabled) => !enabled)}
          >
            <span className="tm-linked-thumb" />
            <span>联动自启动</span>
          </button>
        </div>
        {(launchPreview || linkedStartup) && (
          <p className="tm-connection-feedback" role="status">
            {launchPreview && 'SP 启动功能尚未接入。'}
            {launchPreview && linkedStartup && ' '}
            {linkedStartup && '联动自启动功能尚未接入。'}
          </p>
        )}
      </section>

      <section className={`tm-automation-card${automationPaused ? ' is-paused' : ''}`}>
        <div className="tm-automation-mark"><Icon name={automationPaused ? 'pause' : 'spark'} size={20} /></div>
        <div className="tm-automation-copy">
          <div className="tm-automation-titleline">
            <h3>自动计时</h3>
            <span className={`tm-automation-state${automationPaused ? ' paused' : ''}`}><i />{automationPaused ? '已暂停' : '预览中'}</span>
          </div>
          <p>唯一匹配时跟踪；冲突需手动确认。</p>
        </div>
        <button
          className={`tm-toggle-button${automationPaused ? ' paused' : ''}`}
          type="button"
          role="switch"
          aria-checked={!automationPaused}
          aria-label={automationPaused ? '继续自动计时预览' : '暂停自动计时预览'}
          onClick={() => setAutomationPaused((paused) => !paused)}
        >
          <span className="tm-toggle-thumb" />
          <span>{automationPaused ? '继续' : '暂停'}</span>
        </button>
      </section>

      <nav className="tm-primary-tabs" role="tablist" aria-label="任务管理内容">
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === 'tasks'}
          className={`tm-primary-tab${activeTab === 'tasks' ? ' active' : ''}`}
          onClick={() => setActiveTab('tasks')}
        >
          查看任务
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === 'rules'}
          className={`tm-primary-tab${activeTab === 'rules' ? ' active' : ''}`}
          onClick={() => setActiveTab('rules')}
        >
          规则设置
        </button>
      </nav>

      {activeTab === 'tasks' ? <div className="tm-content-grid">
        <section className="tm-panel tm-task-panel">
          <div className="tm-panel-head">
            <div>
              <h3>SP 今日任务 <span className="tm-count">{visibleTasks.length}</span></h3>
            </div>
            <label className="tm-search-box">
              <Icon name="search" size={16} />
              <input value={query} onChange={(event) => setQuery(event.target.value)} placeholder="搜索任务、项目或标签" aria-label="搜索任务、项目或标签" />
            </label>
          </div>

          <div className="tm-progress-legend" aria-label="任务进度颜色说明">
            <span><i className="target-used" />已用</span>
            <span><i className="target-remaining" />剩余</span>
            <span><i className="overtime" />超时</span>
          </div>

          <div className="tm-task-list">
            {visibleTasks.map((task) => {
              const taskProgress = getTaskProgress(task);
              const isSelected = task.id === selectedId;
              const taskRuleConflict = hasRuleConflict(task, rules);
              const taskConflictConfirmed = taskRuleConflict && conflictResolution === 'confirmed' && task.id === selectedId;
              const taskConflictHeld = taskRuleConflict && conflictResolution === 'hold' && task.id === selectedId;
              const taskConflictPending = taskRuleConflict && !taskConflictConfirmed && !taskConflictHeld;
              return (
                <button key={task.id} type="button" className={`tm-task-row${isSelected ? ' selected' : ''}`} onClick={() => { setSelectedId(task.id); if (task.id !== selectedId) { setConflictResolution('pending'); setConflictResolutionTaskId(null); } }} aria-pressed={isSelected}>
                  <span className={`tm-task-indicator ${taskConflictPending || taskConflictHeld ? 'conflict' : task.status}`}>
                    {task.status === 'completed' && !taskConflictPending && !taskConflictHeld ? <Icon name="check" size={14} /> : taskConflictPending ? <Icon name="alert" size={14} /> : <i />}
                  </span>
                  <span className="tm-task-main">
                    <span className="tm-task-titleline"><strong>{task.title}</strong><em className={`tm-task-status ${taskConflictPending || taskConflictHeld ? 'conflict' : taskConflictConfirmed ? 'resolved' : task.status}`}>{taskConflictHeld ? '保持不控' : taskConflictPending ? '需确认' : taskConflictConfirmed ? '已确认' : STATUS_COPY[task.status]}</em></span>
                    <span className="tm-task-meta">
                      <span className="tm-subject-chip" title={`时迹分类：${task.usageSubject}`}>分类：{task.usageSubject}</span>
                      <span className="tm-sp-project-chip" title={`SP 项目：${task.spProject}；任务标签：${task.spTags.join('、')}`}>
                        SP：{task.spProject}{task.spTags.length ? ` · ${task.spTags.join(' · ')}` : ''}
                      </span>
                    </span>
                    <span className="tm-row-progress" role="img" aria-label={`${task.title}：目标内已用 ${formatDuration(Math.min(task.trackedMinutes, task.targetMinutes))}，目标剩余 ${formatDuration(Math.max(0, task.targetMinutes - task.trackedMinutes))}，超时 ${formatDuration(taskProgress.overtime)}`}>
                      <i className="target-used" style={{ width: `${taskProgress.targetUsedPercent}%` }} />
                      <i className="target-remaining" style={{ width: `${taskProgress.targetRemainingPercent}%` }} />
                      <i className="overtime" style={{ width: `${taskProgress.overtimePercent}%` }} />
                    </span>
                  </span>
                  <span className="tm-task-duration"><strong>{formatDuration(task.trackedMinutes)}</strong><small>目标 {formatDuration(task.targetMinutes)}</small></span>
                </button>
              );
            })}
            {visibleTasks.length === 0 && <div className="tm-empty-state">没有符合条件的今日任务</div>}
          </div>
        </section>

        <aside className="tm-panel tm-detail-panel" aria-label="当前任务详情">
          <div className="tm-detail-heading">
            <div className="tm-detail-heading-copy">
              <span>当前任务</span>
              <h3>{selectedTask.title}</h3>
            </div>
            <span className={`tm-current-state${selectedConflictPending || selectedConflictHeld ? ' conflict' : selectedTask.status === 'current' && !automationPaused ? ' live' : ''}`}>
              <i />{automationPaused && selectedTask.status === 'current' ? '预览暂停' : statusLabel}
            </span>
          </div>

          <div className="tm-current-task-meta">
            <span className="tm-subject-chip" title={`时迹分类：${selectedTask.usageSubject}`}>分类：{selectedTask.usageSubject}</span>
            <span className="tm-detail-sp-meta" title={`SP 项目：${selectedTask.spProject}；任务标签：${selectedTask.spTags.join('、')}`}>
              <strong>SP</strong>
              <span>{selectedTask.spProject}</span>
              {selectedTask.spTags.length > 0 && <span>{selectedTask.spTags.join(' · ')}</span>}
            </span>
          </div>

          <section className="tm-focus-progress" aria-label="任务目标进度">
            <div className="tm-focus-progress-heading">
              <span>目标进度</span>
              <div className="tm-focus-progress-value">
                <strong className={selectedProgress.state}>{selectedProgress.percent}%</strong>
                <span>{formatDuration(selectedTask.trackedMinutes)} / {formatDuration(selectedTask.targetMinutes)}</span>
              </div>
            </div>
            <div className="tm-progress-track" role="img" aria-label={`${selectedTask.title}：目标内已用 ${formatDuration(Math.min(selectedTask.trackedMinutes, selectedTask.targetMinutes))}，目标剩余 ${formatDuration(Math.max(0, selectedTask.targetMinutes - selectedTask.trackedMinutes))}，超时 ${formatDuration(overtime)}`}>
              <i className="target-used" style={{ width: `${selectedProgress.targetUsedPercent}%` }} />
              <i className="target-remaining" style={{ width: `${selectedProgress.targetRemainingPercent}%` }} />
              <i className="overtime" style={{ width: `${selectedProgress.overtimePercent}%` }} />
            </div>
            <div className="tm-progress-caption">
              <span>已记录</span>
              <span>{overtime ? `超时 ${formatDuration(overtime)}` : `剩余 ${formatDuration(Math.max(0, selectedTask.targetMinutes - selectedTask.trackedMinutes))}`}</span>
            </div>
          </section>

          <details className="tm-subtasks">
            <summary>
              <span>SP 子任务</span>
              <span className="tm-subtask-count">{selectedTask.subtasks.filter((subtask) => subtask.status === 'completed').length}/{selectedTask.subtasks.length} 已完成</span>
              <Icon name="chevron" size={15} />
            </summary>
            <div className="tm-subtask-list">
              {selectedTask.subtasks.map((subtask) => (
                <div className={`tm-subtask-row ${subtask.status}`} key={subtask.id}>
                  <span className="tm-subtask-mark">{subtask.status === 'completed' ? <Icon name="check" size={11} /> : <i />}</span>
                  <span className="tm-subtask-title">{subtask.title}</span>
                  <span className="tm-subtask-status">{SUBTASK_COPY[subtask.status]}</span>
                </div>
              ))}
            </div>
          </details>

          <section className="tm-rule-section" aria-labelledby="tm-rule-title">
            <div className="tm-rule-section-head">
              <h4 id="tm-rule-title">匹配规则</h4>
              <span className="tm-rule-count">{selectedTaskRules.length ? `${selectedTaskRules.length} 条` : '未设置'}</span>
            </div>
            {selectedTaskDisplayRule ? (
              <div className="tm-rule-grid">
                <div className="tm-rule-field">
                  <span>时迹分类</span>
                  <strong title={selectedTaskDisplayRule.subject}>{selectedTaskDisplayRule.subject || '不限'}</strong>
                </div>
              </div>
            ) : (
              <div className="tm-rule-empty-preview">尚未配置匹配规则<button type="button" onClick={() => { selectRuleTask(selectedTask.id); setActiveTab('rules'); }}>去设置</button></div>
            )}
            {selectedTaskRuleConflict && conflictResolution !== 'confirmed' && (
              <div className="tm-conflict-note">
                <Icon name="alert" size={15} />
                <span>{conflictResolution === 'hold' ? '当前保持不控制。' : '多条规则匹配，确认前不会切换任务。'}</span>
                <button type="button" onClick={openConflictDialog}>{conflictResolution === 'hold' ? '调整' : '确认'}</button>
              </div>
            )}
          </section>
        </aside>
      </div> : (
        <section className="tm-rule-settings" aria-label="按任务设置匹配规则">
          <aside className="tm-rule-task-selector">
            <div className="tm-rule-selector-heading">
              <h3>SP 今日任务</h3><span>{SP_TODAY_TASKS.length} 项</span>
            </div>
            <label className="tm-rule-task-search">
              <Icon name="search" size={15} />
              <input value={ruleTaskQuery} onChange={(event) => setRuleTaskQuery(event.target.value)} placeholder="查找任务" aria-label="查找要设置规则的 SP 任务" />
            </label>
            <div className="tm-rule-task-options" role="listbox" aria-label="选择 SP 任务">
              {visibleRuleTasks.map((task) => {
                const taskRules = rules.filter((rule) => rule.taskId === task.id);
                const enabledRules = taskRules.filter((rule) => rule.enabled).length;
                return (
                  <button
                    key={task.id}
                    type="button"
                    role="option"
                    aria-selected={task.id === ruleTaskId}
                    className={`tm-rule-task-option${task.id === ruleTaskId ? ' selected' : ''}`}
                    onClick={() => selectRuleTask(task.id)}
                  >
                    <span className="tm-rule-task-option-main">
                      <strong>{task.title}</strong>
                      <small>{task.spProject}{task.spTags.length ? ` · ${task.spTags.join(' · ')}` : ''}</small>
                    </span>
                    <span className="tm-rule-task-option-count"><strong>{enabledRules}/{taskRules.length}</strong><small>启用</small></span>
                  </button>
                );
              })}
              {visibleRuleTasks.length === 0 && <div className="tm-rule-empty">没有找到今日 SP 任务</div>}
            </div>
          </aside>

          <section className="tm-rule-editor-pane" aria-labelledby="tm-rule-task-title">
            <div className="tm-rule-editor-head">
              <div className="tm-rule-editor-task">
                <span>为此任务设置匹配条件</span>
                <strong id="tm-rule-task-title">{ruleTask.title}</strong>
                <small>{ruleTask.spProject}{ruleTask.spTags.length ? ` · ${ruleTask.spTags.join(' · ')}` : ''} · {ruleTaskEnabledCount}/{ruleTaskRules.length} 条规则启用</small>
              </div>
              <button className="tm-add-rule" type="button" disabled={Boolean(ruleDraft)} onClick={createRule}>＋ 添加规则</button>
            </div>

            <div className="tm-rule-entry-list" aria-label={`${ruleTask.title}的匹配规则`}>
              {ruleTaskRules.map((rule, index) => {
                const isEditing = ruleDraft?.id === rule.id;
                return (
                  <article className={`tm-rule-entry${isEditing ? ' selected' : ''}${rule.enabled ? '' : ' disabled'}`} key={rule.id}>
                    <button className="tm-rule-entry-select" type="button" disabled={Boolean(ruleDraft)} aria-label={`选择规则 ${index + 1}`} aria-pressed={isEditing} onClick={() => editRule(rule)}>
                      <span aria-hidden="true" />
                    </button>
                    <span className="tm-rule-entry-main">规则 {index + 1}</span>
                    <span className="tm-rule-entry-summary">时迹分类：{rule.subject || '未设置'}</span>
                    <div className="tm-rule-entry-actions">
                      <button className={`tm-rule-enable${rule.enabled ? ' enabled' : ''}`} type="button" role="switch" disabled={Boolean(ruleDraft)} aria-checked={rule.enabled} aria-label={`${rule.enabled ? '停用' : '启用'}规则 ${index + 1}`} onClick={() => toggleRule(rule.id, !rule.enabled)} />
                      <button className="tm-rule-form-cancel" type="button" disabled={Boolean(ruleDraft)} onClick={() => editRule(rule)}>编辑</button>
                      <button className="tm-rule-delete" type="button" disabled={Boolean(ruleDraft)} aria-label={`删除规则 ${index + 1}`} onClick={() => deleteRule(rule.id)}>删除</button>
                    </div>
                  </article>
                );
              })}
              {ruleTaskRules.length === 0 && !ruleDraft && (
                <div className="tm-rule-empty">
                  <strong>此任务还没有匹配规则</strong>
                  <span>选择时迹分类，活动命中此分类时关联到该任务。</span>
                </div>
              )}
            </div>

            {ruleDraft && (
              <form className="tm-rule-form" onSubmit={(event) => { event.preventDefault(); saveRule(); }}>
                <div className="tm-rule-form-head">
                  <div><h4>{rules.some((rule) => rule.id === ruleDraft.id) ? '编辑规则' : '新规则'}</h4><small>目标任务：{ruleTask.title}</small></div>
                  <button type="button" className="tm-rule-form-cancel" onClick={() => { setRuleDraft(null); setRuleError(''); }}>取消</button>
                </div>
                <div className="tm-rule-form-grid">
                  <div className="tm-rule-form-field tm-rule-subject-field">
                    <span>时迹分类 <small>必选，精确匹配</small></span>
                    <div className="tm-rule-subject-picker">
                      <SubjectFilterMenu
                        subjects={subjects}
                        value={ruleDraft.subject || null}
                        onChange={(subject) => setRuleDraft({ ...ruleDraft, subject: subject ?? '' })}
                        emptyLabel="不限分类"
                      />
                    </div>
                  </div>
                </div>
                {ruleError && <p className="tm-rule-form-error" role="alert">{ruleError}</p>}
                {ruleNotice && <p className="tm-rule-form-notice" role="status">{ruleNotice}</p>}
                <div className="tm-rule-form-actions">
                  <span>仅按时迹分类匹配；命中多个任务时由你手动选择。</span>
                  <button className="tm-rule-form-save" type="submit">保存规则</button>
                </div>
              </form>
            )}
            {!ruleDraft && ruleNotice && <p className="tm-rule-form-notice" role="status">{ruleNotice}</p>}
            <p className="tm-rule-preview-note">规则编辑仅保存在当前页面预览中，尚未连接 SP 或时迹后台。</p>
          </section>
        </section>
      )}

      {conflictDialogOpen && selectedTaskRuleConflict && (
        <div className="tm-conflict-modal-backdrop" onMouseDown={(event) => { if (event.target === event.currentTarget) setConflictDialogOpen(false); }}>
          <section className="tm-conflict-modal" role="dialog" aria-modal="true" aria-labelledby="tm-conflict-dialog-title">
            <header className="tm-conflict-modal-header">
              <div><h3 id="tm-conflict-dialog-title">确认任务匹配</h3></div>
              <button type="button" className="tm-conflict-modal-close" aria-label="关闭" onClick={() => setConflictDialogOpen(false)}>×</button>
            </header>
            <p className="tm-conflict-modal-description">此活动命中不同 SP 任务的规则。请选择要跟踪的任务，或暂不控制。</p>
            <div className="tm-conflict-candidates" role="radiogroup" aria-label="冲突处理方式">
              {getConflictCandidateTasks(selectedTask, rules).map((candidateTask) => (
                <label className={`tm-conflict-candidate${conflictChoice === candidateTask.id ? ' selected' : ''}`} key={candidateTask.id}>
                  <input type="radio" name="conflict-choice" checked={conflictChoice === candidateTask.id} onChange={() => setConflictChoice(candidateTask.id)} />
                  <span><strong>{candidateTask.title}</strong><small>{candidateTask.usageSubject} · {candidateTask.spProject}{candidateTask.spTags.length ? ` · ${candidateTask.spTags.join(' · ')}` : ''}</small></span>
                </label>
              ))}
              <label className={`tm-conflict-candidate${conflictChoice === 'hold' ? ' selected' : ''}`}>
                <input type="radio" name="conflict-choice" checked={conflictChoice === 'hold'} onChange={() => setConflictChoice('hold')} />
                <span><strong>保持不控制</strong><small>暂不切换 SP 任务。</small></span>
              </label>
            </div>
            <div className="tm-conflict-preview-disclaimer">只更新页面状态，不会操作 SP。</div>
            <footer className="tm-conflict-modal-actions">
              <button type="button" className="tm-conflict-cancel" onClick={() => setConflictDialogOpen(false)}>取消</button>
              <button type="button" className="tm-conflict-confirm" disabled={!conflictChoice} onClick={confirmConflictChoice}>确认选择</button>
            </footer>
          </section>
        </div>
      )}
    </div>
  );
}

export default TaskCenterPage;
