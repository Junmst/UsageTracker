import { useEffect, useMemo, useState, type CSSProperties, type FormEvent } from 'react';

type TaskStatus = 'in-progress' | 'done' | 'suggested';
type TaskFilter = 'all' | 'active' | 'done';
type TaskPriority = 'high' | 'medium' | 'low';

interface CategoryNode {
  name: string;
  children?: CategoryNode[];
}

const TASK_NOTIFICATION_STORAGE = 'shiji.task-completion-notification';

const CATEGORY_TREE: CategoryNode[] = [
  {
    name: '学习',
    children: [
      { name: '理科', children: [{ name: '物理' }, { name: '数学' }] },
      { name: '英语' },
    ],
  },
  { name: '项目', children: [{ name: '开发' }, { name: '发布' }] },
];

interface TaskItem {
  id: string;
  title: string;
  detail: string;
  categories: string[];
  priority: TaskPriority;
  status: TaskStatus;
  trackedMinutes: number;
  targetMinutes: number;
  updatedAt: string;
  evidence: string[];
}

const INITIAL_TASKS: TaskItem[] = [
  {
    id: 'exam-notes',
    title: '国考资料整理',
    detail: 'Obsidian · 浏览器',
    categories: ['学习', '理科'],
    priority: 'high',
    status: 'in-progress',
    trackedMinutes: 96,
    targetMinutes: 140,
    updatedAt: '刚刚',
    evidence: ['Obsidian 活动 1 小时 12 分钟', '浏览器活动 24 分钟', '最近一次活动仍与任务线索匹配'],
  },
  {
    id: 'release-notes',
    title: '整理项目发布说明',
    detail: 'VS Code · Markdown',
    categories: ['项目', '发布'],
    priority: 'medium',
    status: 'done',
    trackedMinutes: 52,
    targetMinutes: 52,
    updatedAt: '10:12',
    evidence: ['VS Code 活动 42 分钟', 'Markdown 文件活动 10 分钟', '已达到设定目标时长'],
  },
  {
    id: 'english-listening',
    title: '英语听力复习',
    detail: '浏览器视频 · 音频播放器',
    categories: ['学习', '英语'],
    priority: 'low',
    status: 'suggested',
    trackedMinutes: 14,
    targetMinutes: 45,
    updatedAt: '09:40',
    evidence: ['检测到 14 分钟连续播放', '当前记录低于目标时长', '继续播放即可自动累计进度'],
  },
];

const statusLabels: Record<TaskStatus, string> = {
  'in-progress': '进行中',
  done: '已完成',
  suggested: '待开始',
};

const priorityLabels: Record<TaskPriority, string> = {
  high: '高优先级',
  medium: '中优先级',
  low: '低优先级',
};

function CategoryOptions({
  nodes,
  selected,
  onToggle,
  depth = 0,
}: {
  nodes: CategoryNode[];
  selected: string[];
  onToggle: (name: string) => void;
  depth?: number;
}) {
  return (
    <div className={`task-category-options level-${depth}`}>
      {nodes.map((node) => (
        <div className="task-category-node" key={node.name}>
          <label className="task-category-option">
            <input type="checkbox" checked={selected.includes(node.name)} onChange={() => onToggle(node.name)} />
            <span>{node.name}</span>
            {node.children && <small>父类</small>}
          </label>
          {node.children && <CategoryOptions nodes={node.children} selected={selected} onToggle={onToggle} depth={depth + 1} />}
        </div>
      ))}
    </div>
  );
}

function formatMinutes(minutes: number) {
  if (minutes < 60) return `${minutes} 分钟`;
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  return rest > 0 ? `${hours} 小时 ${rest} 分钟` : `${hours} 小时`;
}

function getTaskProgress(task: TaskItem) {
  return Math.min(100, Math.round((task.trackedMinutes / Math.max(1, task.targetMinutes)) * 100));
}

export default function TaskCenterPage() {
  const [tasks, setTasks] = useState<TaskItem[]>(INITIAL_TASKS);
  const [selectedId, setSelectedId] = useState(INITIAL_TASKS[0].id);
  const [filter, setFilter] = useState<TaskFilter>('all');
  const [createOpen, setCreateOpen] = useState(false);
  const [newTaskTitle, setNewTaskTitle] = useState('');
  const [newTaskCategories, setNewTaskCategories] = useState<string[]>([]);
  const [customCategories, setCustomCategories] = useState<CategoryNode[]>([]);
  const [customCategoryInput, setCustomCategoryInput] = useState('');
  const [categoryPickerOpen, setCategoryPickerOpen] = useState(false);
  const [newTaskPriority, setNewTaskPriority] = useState<TaskPriority>('medium');
  const [newTaskMinutes, setNewTaskMinutes] = useState('60');
  const [notificationEnabled, setNotificationEnabled] = useState(() => localStorage.getItem(TASK_NOTIFICATION_STORAGE) !== 'off');
  const [notice, setNotice] = useState('');

  useEffect(() => {
    const syncNotificationSetting = () => {
      setNotificationEnabled(localStorage.getItem(TASK_NOTIFICATION_STORAGE) !== 'off');
    };
    window.addEventListener('shiji:task-notification-change', syncNotificationSetting);
    return () => window.removeEventListener('shiji:task-notification-change', syncNotificationSetting);
  }, []);

  const filteredTasks = useMemo(() => {
    if (filter === 'active') return tasks.filter((task) => task.status !== 'done');
    if (filter === 'done') return tasks.filter((task) => task.status === 'done');
    return tasks;
  }, [filter, tasks]);

  const selectedTask = tasks.find((task) => task.id === selectedId) ?? tasks[0];
  const completedCount = tasks.filter((task) => task.status === 'done').length;
  const overallProgress = Math.round(tasks.reduce((total, task) => total + getTaskProgress(task), 0) / Math.max(1, tasks.length));
  const categoryTree = useMemo(() => [...CATEGORY_TREE, ...customCategories], [customCategories]);

  const showNotice = (message: string) => {
    setNotice(message);
    window.setTimeout(() => setNotice(''), 3200);
  };

  const toggleCategory = (name: string) => {
    setNewTaskCategories((current) => current.includes(name)
      ? current.filter((category) => category !== name)
      : [...current, name]);
  };

  const addCustomCategory = () => {
    const name = customCategoryInput.trim();
    if (!name || categoryTree.some((category) => category.name === name)) return;
    setCustomCategories((current) => [...current, { name }]);
    setNewTaskCategories((current) => [...current, name]);
    setCustomCategoryInput('');
  };

  const sendDesktopNotice = (task: TaskItem) => {
    if (notificationEnabled && typeof Notification !== 'undefined' && Notification.permission === 'granted') {
      new Notification('时迹 · 任务完成', { body: `${task.title} 已达到目标时长` });
      showNotice(`“${task.title}”已完成，桌面提示已发送`);
      return;
    }
    showNotice(`“${task.title}”已完成${notificationEnabled ? '，等待桌面通知权限' : ''}`);
  };

  const simulateActivity = () => {
    if (!selectedTask || selectedTask.status === 'done') return;
    const nextTrackedMinutes = Math.min(selectedTask.targetMinutes, selectedTask.trackedMinutes + 10);
    const completed = nextTrackedMinutes >= selectedTask.targetMinutes;
    const nextTask: TaskItem = {
      ...selectedTask,
      trackedMinutes: nextTrackedMinutes,
      status: completed ? 'done' : 'in-progress',
      updatedAt: '刚刚',
    };
    setTasks((current) => current.map((task) => task.id === selectedTask.id ? nextTask : task));
    if (completed) {
      sendDesktopNotice(nextTask);
    } else {
      showNotice(`已检测到 10 分钟活动，当前进度 ${getTaskProgress(nextTask)}%`);
    }
  };

  const submitTask = (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const title = newTaskTitle.trim();
    if (!title) return;
    const targetMinutes = Math.max(1, Number(newTaskMinutes) || 60);
    const id = `task-${Date.now()}`;
    const nextTask: TaskItem = {
      id,
      title,
      detail: '等待时迹自动识别相关活动',
      categories: newTaskCategories.length > 0 ? newTaskCategories : ['未分类'],
      priority: newTaskPriority,
      status: 'suggested',
      trackedMinutes: 0,
      targetMinutes,
      updatedAt: '刚刚',
      evidence: ['任务刚刚创建，等待检测到相关活动', `目标时长 ${formatMinutes(targetMinutes)}`],
    };
    setTasks((current) => [nextTask, ...current]);
    setSelectedId(id);
    setNewTaskTitle('');
    setNewTaskCategories([]);
    setCustomCategoryInput('');
    setCategoryPickerOpen(false);
    setNewTaskPriority('medium');
    setNewTaskMinutes('60');
    setCreateOpen(false);
    showNotice('任务已加入清单，时迹会自动累计相关活动');
  };

  return (
    <div className="page task-center-page">
      <div className="page-header task-center-header">
        <div>
          <div className="page-kicker">TASK TRACKER</div>
          <h2>任务清单</h2>
          <div className="page-subtitle">不需要手动开始和结束，时迹按有效使用时长自动累计进度</div>
        </div>
        <div className="header-actions task-center-actions">
          <div className="task-auto-status"><span className="status-pulse active" /> 自动追踪中</div>
          <div className="task-notification-status"><span aria-hidden="true">◉</span> 完成提示：{notificationEnabled ? '已开启' : '已关闭'} · 设置中管理</div>
        </div>
      </div>

      <section className="panel task-hero-panel">
        <div className="task-hero-copy">
          <span className="eyebrow">TASK PROGRESS</span>
          <h3>今天的任务推进</h3>
          <p>已完成 {completedCount} 项，正在追踪 {tasks.filter((task) => task.status !== 'done').length} 项。完成度只按有效记录时长计算。</p>
          <div className="task-hero-meta">
            <span><i className="task-meta-dot task-meta-dot-accent" />今日有效活动 2 小时 42 分钟</span>
            <span><i className="task-meta-dot" />无需手动计时</span>
          </div>
        </div>
        <div className="task-hero-score">
          <div className="task-score-ring" style={{ '--task-score': `${overallProgress}%` } as CSSProperties}>
            <div><strong>{overallProgress}%</strong><span>平均进度</span></div>
          </div>
          <span className="task-score-note">已记录时长 ÷ 目标时长</span>
        </div>
      </section>

      <div className="task-dashboard-grid">
        <section className="panel task-list-panel">
          <div className="task-panel-heading">
            <div>
              <span className="eyebrow">MY TASKS</span>
              <h3>任务清单</h3>
            </div>
            <button className="toolbar-button" onClick={() => setCreateOpen((current) => !current)}>
              {createOpen ? '收起' : '+ 新建任务'}
            </button>
          </div>

          {createOpen && (
            <form className="task-create-form" onSubmit={submitTask}>
              <div className="task-create-grid">
                <input
                  autoFocus
                  value={newTaskTitle}
                  placeholder="任务名称"
                  onChange={(event) => setNewTaskTitle(event.target.value)}
                />
                <select value={newTaskPriority} onChange={(event) => setNewTaskPriority(event.target.value as TaskPriority)} aria-label="任务优先级">
                  <option value="high">高优先级</option>
                  <option value="medium">中优先级</option>
                  <option value="low">低优先级</option>
                </select>
                <input
                  type="number"
                  min="1"
                  step="5"
                  value={newTaskMinutes}
                  aria-label="目标时长（分钟）"
                  title="目标时长（分钟）"
                  onChange={(event) => setNewTaskMinutes(event.target.value)}
                />
                <button className="toolbar-button active" type="submit" disabled={!newTaskTitle.trim()}>加入清单</button>
              </div>
              <div className="task-category-picker">
                <div className="task-category-picker-heading">
                  <div>
                    <span>任务分类（可多选）</span>
                    <small>可同时选择“物理、数学”，也可以选择“理科”父类</small>
                  </div>
                  <button className="task-category-trigger" type="button" onClick={() => setCategoryPickerOpen((current) => !current)}>
                    {newTaskCategories.length > 0 ? newTaskCategories.join('、') : '选择分类'} {categoryPickerOpen ? '⌃' : '⌄'}
                  </button>
                </div>
                {categoryPickerOpen && (
                  <div className="task-category-selection">
                    <CategoryOptions nodes={categoryTree} selected={newTaskCategories} onToggle={toggleCategory} />
                    <div className="task-custom-category-row">
                      <input
                        value={customCategoryInput}
                        placeholder="新建自定义分类"
                        onChange={(event) => setCustomCategoryInput(event.target.value)}
                        onKeyDown={(event) => { if (event.key === 'Enter') { event.preventDefault(); addCustomCategory(); } }}
                      />
                      <button className="toolbar-button" type="button" onClick={addCustomCategory} disabled={!customCategoryInput.trim()}>添加分类</button>
                    </div>
                  </div>
                )}
              </div>
            </form>
          )}

          <div className="task-filter-row" role="tablist" aria-label="任务筛选">
            {([
              ['all', '全部'],
              ['active', '进行中'],
              ['done', '已完成'],
            ] as const).map(([value, label]) => (
              <button
                key={value}
                className={`task-filter${filter === value ? ' active' : ''}`}
                role="tab"
                aria-selected={filter === value}
                onClick={() => setFilter(value)}
              >
                {label}
              </button>
            ))}
          </div>

          <div className="task-list">
            {filteredTasks.map((task) => {
              const progress = getTaskProgress(task);
              return (
                <button
                  key={task.id}
                  className={`task-row${task.id === selectedTask?.id ? ' selected' : ''}`}
                  onClick={() => setSelectedId(task.id)}
                >
                  <span className={`task-check task-check-${task.status}`} aria-hidden="true">
                    {task.status === 'done' ? '✓' : ''}
                  </span>
                  <span className="task-row-body">
                    <span className="task-row-topline">
                      <strong>{task.title}</strong>
                      <em className={`task-status task-status-${task.status}`}>{statusLabels[task.status]}</em>
                    </span>
                    <span className="task-row-detail">
                      {task.categories.map((category) => <em className="task-category-tag" key={category}>{category}</em>)}
                      <em className={`task-priority-tag task-priority-${task.priority}`}>{priorityLabels[task.priority]}</em>
                      {task.detail} · {task.updatedAt}
                    </span>
                    <span className="task-progress-track"><span style={{ width: `${progress}%` }} /></span>
                  </span>
                  <span className="task-row-percent">{progress}%</span>
                </button>
              );
            })}
            {filteredTasks.length === 0 && <div className="task-empty">这个筛选条件下还没有任务</div>}
          </div>
        </section>

        <div className="task-side-column">
          <section className="panel task-progress-panel">
            <div className="task-panel-heading compact">
              <div>
                <span className="eyebrow">AUTO PROGRESS</span>
                <h3>当前任务</h3>
              </div>
              <span className="task-confidence">按时长计算</span>
            </div>
            <div className="task-selected-title">{selectedTask?.title}</div>
            <div className="task-detail-grid">
              <div><span>分类</span><strong>{selectedTask?.categories.join('、')}</strong></div>
              <div><span>优先级</span><strong>{selectedTask ? priorityLabels[selectedTask.priority] : '—'}</strong></div>
            </div>
            <div className="task-duration-stats">
              <div><span>已记录</span><strong>{formatMinutes(selectedTask?.trackedMinutes ?? 0)}</strong></div>
              <div><span>目标时长</span><strong>{formatMinutes(selectedTask?.targetMinutes ?? 0)}</strong></div>
            </div>
            <div className="task-progress-formula">完成度 = 已记录时长 ÷ 目标时长</div>
            <button
              className="toolbar-button active task-complete-button"
              disabled={selectedTask?.status === 'done'}
              onClick={simulateActivity}
            >
              {selectedTask?.status === 'done' ? '已达到目标时长' : '模拟检测到 10 分钟活动'}
            </button>
            <div className="task-settings-hint">完成时桌面提示：按设置页开关执行</div>
          </section>
        </div>
      </div>

      <section className="panel task-evidence-panel">
        <div className="task-panel-heading">
          <div>
            <span className="eyebrow">ACTIVITY RECORDS</span>
            <h3>检测到的活动</h3>
          </div>
          <span className="toolbar-hint">选择任务查看时长来源</span>
        </div>
        <div className="task-evidence-grid">
          {(selectedTask?.evidence ?? []).map((item, index) => (
            <div className="task-evidence-item" key={item}>
              <span className="task-evidence-index">0{index + 1}</span>
              <div><strong>{item}</strong><span>{index === 0 ? '来自最近的使用记录' : index === 1 ? '计入任务有效时长' : '任务进度参考信息'}</span></div>
            </div>
          ))}
        </div>
      </section>

      {notice && <div className="task-toast" role="status">{notice}</div>}
    </div>
  );
}
