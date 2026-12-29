import { useEffect, useMemo, useRef, useState } from 'react';
import './AIAnalysisPage.css';

const previewModels = [
  { id: 'example-fast-model', label: '快速模型（示例）' },
  { id: 'example-balanced-model', label: '均衡模型（示例）' },
  { id: 'example-reasoning-model', label: '推理模型（示例）' },
];

type AiSection = 'overview' | 'reports' | 'habits' | 'tasks' | 'utilization';
type ReportPeriod = 'daily' | 'weekly' | 'monthly' | 'yearly';
type HabitRange = '30d' | '90d' | '180d';

const aiSections: { id: AiSection; label: string; caption: string }[] = [
  { id: 'overview', label: '分析总览', caption: '关键变化与观察' },
  { id: 'reports', label: '时间报告', caption: '日报 · 周报 · 月报 · 年总结' },
  { id: 'habits', label: '行为习惯', caption: '长期投入与节奏' },
  { id: 'tasks', label: '任务完成度', caption: '计划与实际用时' },
  { id: 'utilization', label: '时间利用', caption: '活动构成与分配' },
];

const reportPeriods: { id: ReportPeriod; label: string }[] = [
  { id: 'daily', label: '日报' },
  { id: 'weekly', label: '周报' },
  { id: 'monthly', label: '月报' },
  { id: 'yearly', label: '年总结' },
];

type ActivitySample = {
  category: string;
  detail: string;
  minutes: number;
};

type TaskSample = {
  name: string;
  estimateMinutes: number;
  actualMinutes: number;
  completed: boolean;
};

type DaySample = {
  activities: ActivitySample[];
  observationMinutes: number;
  tasks: TaskSample[];
};

type TaskSummary = {
  name: string;
  occurrences: number;
  completedCount: number;
  onTimeCount: number;
  incompleteCount: number;
  overtimeCount: number;
  estimateMinutes: number;
  actualMinutes: number;
  completedEstimateMinutes: number;
  completedActualMinutes: number;
  overtimeMinutes: number;
};

type AnalysisSummary = {
  activities: ActivitySample[];
  activityMinutes: number;
  observationMinutes: number;
  utilization: number | null;
  tasks: TaskSummary[];
  completedTasks: number;
  totalTasks: number;
  completedEstimateMinutes: number;
  completedActualMinutes: number;
  completedDeviationMinutes: number;
  overtimeMinutes: number;
};

type HabitInsight = {
  title: string;
  detail: string;
  tone: 'positive' | 'watch' | 'neutral';
};

type HabitAnalysis = {
  primary: ActivitySample;
  rising: ActivitySample;
  focusScore: number;
  consistency: number;
  peakWeekday: number;
  insights: HabitInsight[];
};

type BehaviorEntry = {
  period: string;
  title: string;
  narrative: string;
  evidence: string;
  tone: 'steady' | 'shift' | 'caution';
};

const weekdaySamples: DaySample[] = [
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 116 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 84 },
      { category: '视频学习', detail: '浏览器视频', minutes: 52 },
      { category: '其他活动', detail: '零散使用', minutes: 9 },
    ],
    observationMinutes: 330,
    tasks: [
      { name: '国考刷题', estimateMinutes: 100, actualMinutes: 116, completed: true },
      { name: '项目开发', estimateMinutes: 90, actualMinutes: 84, completed: true },
      { name: '视频课程', estimateMinutes: 60, actualMinutes: 52, completed: true },
      { name: '错题整理', estimateMinutes: 45, actualMinutes: 0, completed: false },
    ],
  },
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 142 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 96 },
      { category: '视频学习', detail: '浏览器视频', minutes: 38 },
      { category: '其他活动', detail: '零散使用', minutes: 7 },
    ],
    observationMinutes: 360,
    tasks: [
      { name: '国考刷题', estimateMinutes: 120, actualMinutes: 142, completed: true },
      { name: '项目开发', estimateMinutes: 120, actualMinutes: 96, completed: true },
      { name: '视频课程', estimateMinutes: 60, actualMinutes: 38, completed: false },
      { name: '错题整理', estimateMinutes: 40, actualMinutes: 0, completed: false },
    ],
  },
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 168 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 132 },
      { category: '视频学习', detail: '浏览器视频', minutes: 46 },
      { category: '其他活动', detail: '零散使用', minutes: 4 },
    ],
    observationMinutes: 420,
    tasks: [
      { name: '国考刷题', estimateMinutes: 150, actualMinutes: 168, completed: true },
      { name: '项目开发', estimateMinutes: 120, actualMinutes: 132, completed: true },
      { name: '视频课程', estimateMinutes: 60, actualMinutes: 46, completed: false },
      { name: '错题整理', estimateMinutes: 45, actualMinutes: 0, completed: false },
    ],
  },
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 126 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 154 },
      { category: '视频学习', detail: '浏览器视频', minutes: 34 },
      { category: '其他活动', detail: '零散使用', minutes: 12 },
    ],
    observationMinutes: 405,
    tasks: [
      { name: '国考刷题', estimateMinutes: 120, actualMinutes: 126, completed: true },
      { name: '项目开发', estimateMinutes: 150, actualMinutes: 154, completed: true },
      { name: '视频课程', estimateMinutes: 45, actualMinutes: 34, completed: true },
      { name: '错题整理', estimateMinutes: 45, actualMinutes: 0, completed: false },
    ],
  },
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 92 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 172 },
      { category: '视频学习', detail: '浏览器视频', minutes: 58 },
      { category: '其他活动', detail: '零散使用', minutes: 6 },
    ],
    observationMinutes: 410,
    tasks: [
      { name: '国考刷题', estimateMinutes: 90, actualMinutes: 92, completed: true },
      { name: '项目开发', estimateMinutes: 150, actualMinutes: 172, completed: true },
      { name: '视频课程', estimateMinutes: 60, actualMinutes: 58, completed: true },
      { name: '错题整理', estimateMinutes: 45, actualMinutes: 0, completed: false },
    ],
  },
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 154 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 72 },
      { category: '视频学习', detail: '浏览器视频', minutes: 78 },
      { category: '其他活动', detail: '零散使用', minutes: 8 },
    ],
    observationMinutes: 370,
    tasks: [
      { name: '国考刷题', estimateMinutes: 120, actualMinutes: 154, completed: true },
      { name: '项目开发', estimateMinutes: 90, actualMinutes: 72, completed: false },
      { name: '视频课程', estimateMinutes: 75, actualMinutes: 78, completed: true },
      { name: '错题整理', estimateMinutes: 45, actualMinutes: 0, completed: false },
    ],
  },
  {
    activities: [
      { category: '国考学习', detail: 'Obsidian · 浏览器', minutes: 105 },
      { category: '项目开发', detail: 'VS Code · 终端', minutes: 70 },
      { category: '视频学习', detail: '浏览器视频', minutes: 54 },
      { category: '其他活动', detail: '零散使用', minutes: 8 },
    ],
    observationMinutes: 300,
    tasks: [
      { name: '国考刷题', estimateMinutes: 100, actualMinutes: 105, completed: true },
      { name: '项目开发', estimateMinutes: 75, actualMinutes: 70, completed: true },
      { name: '视频课程', estimateMinutes: 60, actualMinutes: 54, completed: true },
      { name: '错题整理', estimateMinutes: 40, actualMinutes: 0, completed: false },
    ],
  },
];

const activityColors: Record<string, string> = {
  国考学习: 'study',
  项目开发: 'build',
  视频学习: 'video',
  其他活动: 'other',
};

function dateToInputValue(date: Date) {
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, '0');
  const day = String(date.getDate()).padStart(2, '0');
  return `${year}-${month}-${day}`;
}

function parseDateInput(value: string) {
  const [year, month, day] = value.split('-').map(Number);
  return new Date(year, month - 1, day, 12, 0, 0, 0);
}

function shiftDate(date: Date, days: number) {
  const shifted = new Date(date);
  shifted.setDate(shifted.getDate() + days);
  return shifted;
}

function formatMinutes(minutes: number) {
  const safeMinutes = Math.max(0, Math.round(minutes));
  const hours = Math.floor(safeMinutes / 60);
  const remainder = safeMinutes % 60;
  if (hours === 0) return `${remainder} 分钟`;
  return remainder ? `${hours} 小时 ${remainder} 分钟` : `${hours} 小时`;
}

function formatShortMinutes(minutes: number) {
  const safeMinutes = Math.max(0, Math.round(minutes));
  const hours = Math.floor(safeMinutes / 60);
  const remainder = safeMinutes % 60;
  return hours ? `${hours}小时${remainder ? ` ${remainder}分` : ''}` : `${remainder}分`;
}

function formatDate(date: Date) {
  return `${date.getMonth() + 1}月${date.getDate()}日`;
}

function getWeekdaySample(date: Date) {
  return weekdaySamples[date.getDay()];
}

function collectSamples(start: Date, end: Date): DaySample[] {
  const samples: DaySample[] = [];
  for (let cursor = new Date(start); cursor <= end; cursor = shiftDate(cursor, 1)) {
    samples.push(getWeekdaySample(cursor));
  }
  return samples;
}

function buildAnalysis(samples: DaySample[]): AnalysisSummary {
  const activityMap = new Map<string, ActivitySample>();
  const taskMap = new Map<string, TaskSummary>();
  let activityMinutes = 0;
  let observationMinutes = 0;
  let completedTasks = 0;
  let totalTasks = 0;
  let completedEstimateMinutes = 0;
  let completedActualMinutes = 0;
  let overtimeMinutes = 0;

  for (const sample of samples) {
    observationMinutes += sample.observationMinutes;
    for (const activity of sample.activities) {
      const existing = activityMap.get(activity.category);
      if (existing) {
        existing.minutes += activity.minutes;
      } else {
        activityMap.set(activity.category, { ...activity });
      }
      activityMinutes += activity.minutes;
    }

    for (const task of sample.tasks) {
      totalTasks += 1;
      const summary = taskMap.get(task.name) ?? {
        name: task.name,
        occurrences: 0,
        completedCount: 0,
        onTimeCount: 0,
        incompleteCount: 0,
        overtimeCount: 0,
        estimateMinutes: 0,
        actualMinutes: 0,
        completedEstimateMinutes: 0,
        completedActualMinutes: 0,
        overtimeMinutes: 0,
      };
      summary.occurrences += 1;
      summary.estimateMinutes += task.estimateMinutes;
      summary.actualMinutes += task.actualMinutes;
      const overrun = Math.max(0, task.actualMinutes - task.estimateMinutes);
      if (overrun > 0) {
        summary.overtimeCount += 1;
      } else if (task.completed) {
        summary.onTimeCount += 1;
      } else {
        summary.incompleteCount += 1;
      }
      if (task.completed) {
        completedTasks += 1;
        summary.completedCount += 1;
        summary.completedEstimateMinutes += task.estimateMinutes;
        summary.completedActualMinutes += task.actualMinutes;
        summary.overtimeMinutes += overrun;
        overtimeMinutes += overrun;
        completedEstimateMinutes += task.estimateMinutes;
        completedActualMinutes += task.actualMinutes;
      }
      taskMap.set(task.name, summary);
    }
  }

  const activities = [...activityMap.values()].sort((left, right) => right.minutes - left.minutes);
  return {
    activities,
    activityMinutes,
    observationMinutes,
    utilization: observationMinutes > 0 ? (activityMinutes / observationMinutes) * 100 : null,
    tasks: [...taskMap.values()],
    completedTasks,
    totalTasks,
    completedEstimateMinutes,
    completedActualMinutes,
    completedDeviationMinutes: completedActualMinutes - completedEstimateMinutes,
    overtimeMinutes,
  };
}

function buildHabitAnalysis(samples: DaySample[]): HabitAnalysis {
  const merged = buildAnalysis(samples);
  const primary = merged.activities[0] ?? { category: '暂无活动', detail: '—', minutes: 0 };
  const rising = [...merged.activities].sort((left, right) => right.minutes - left.minutes)[1]
    ?? primary;
  const weekdayMinutes = Array.from({ length: 7 }, (_, weekday) =>
    samples
      .filter((_, index) => index % 7 === (weekday + 6) % 7)
      .reduce((sum, sample) => sum + sample.observationMinutes, 0)
  );
  const peakWeekday = weekdayMinutes.indexOf(Math.max(...weekdayMinutes));
  const focusScore = Math.min(100, Math.round(merged.utilization ?? 0));
  const consistency = Math.min(100, Math.round(
    (samples.filter((sample) => sample.observationMinutes >= 360).length / Math.max(1, samples.length)) * 100
  ));

  return {
    primary,
    rising,
    focusScore,
    consistency,
    peakWeekday,
    insights: [
      {
        tone: 'positive',
        title: `${primary.category}是长期主线`,
        detail: `占记录活动的 ${merged.activityMinutes ? Math.round((primary.minutes / merged.activityMinutes) * 100) : 0}%，是当前最稳定的投入方向。`,
      },
      {
        tone: 'watch',
        title: `${rising.category}正在形成第二重心`,
        detail: `累计 ${formatMinutes(rising.minutes)}，适合作为下一阶段重点观察。`,
      },
      {
        tone: 'neutral',
        title: '任务预估偏差',
        detail: merged.completedDeviationMinutes > 0
          ? `已完成任务平均偏紧，累计超出 ${formatMinutes(merged.completedDeviationMinutes)}。`
          : '已完成任务的实际用时接近预估。',
      },
    ],
  };
}

function sectionSummary(section: ReportPeriod, report: AnalysisSummary): string {
  const lead = report.activities[0]?.category ?? '暂无活动';
  if (section === 'daily') return `今天主要投入在${lead}，记录时长 ${formatMinutes(report.activityMinutes)}。`;
  if (section === 'weekly') return `本周投入集中在${lead}，任务完成 ${report.completedTasks}/${report.totalTasks}。`;
  if (section === 'monthly') return `本月时间主要花在${lead}，完成偏差 ${formatMinutes(report.completedDeviationMinutes)}。`;
  if (section === 'yearly') return `全年最稳定的投入方向是${lead}，累计记录 ${formatMinutes(report.activityMinutes)}。`;
  return `今天主要投入在${lead}，记录时长 ${formatMinutes(report.activityMinutes)}。`;
}

function buildBehaviorEntries(samples: DaySample[]): BehaviorEntry[] {
  const entries: BehaviorEntry[] = [];
  const blockSize = Math.max(1, Math.ceil(samples.length / 4));
  const blocks = Array.from({ length: Math.min(4, samples.length) }, (_, index) => {
    const days = samples.slice(index * blockSize, (index + 1) * blockSize);
    const summary = buildAnalysis(days);
    return { days, summary, lead: summary.activities[0] };
  }).filter((block) => block.days.length > 0 && block.lead);

  blocks.forEach((block, index) => {
    const previous = blocks[index - 1];
    const lead = block.lead!;
    const previousLead = previous?.lead;
    const share = block.summary.activityMinutes
      ? Math.round((lead.minutes / block.summary.activityMinutes) * 100)
      : 0;
    const blockName = index === blocks.length - 1 ? '最近阶段' : `阶段 ${index + 1}`;
    const hasShift = previousLead && previousLead.category !== lead.category;

    entries.push({
      period: blockName,
      title: hasShift
        ? `重心从${previousLead.category}转向${lead.category}`
        : `${lead.category}持续占据主要位置`,
      narrative: hasShift
        ? `和上一阶段相比，最主要的时间投入从${previousLead.category}变成了${lead.category}。这更像是近期生活安排或工作目标发生了变化；如果这是主动调整，说明精力正在跟随新目标移动，如果并非刻意，则值得留意原有主线是否被挤压。`
        : `这一阶段的记录仍围绕${lead.category}展开，暂时没有出现主线更替。稳定投入说明这件事持续占据日常中心，但也要结合任务进展判断它是在推进，还是只是在重复消耗时间。`,
      evidence: `主要类别占比约 ${share}%，记录活动 ${formatMinutes(block.summary.activityMinutes)}；任务完成 ${block.summary.completedTasks}/${block.summary.totalTasks}。`,
      tone: hasShift ? 'shift' : 'steady',
    });
  });

  const first = blocks[0];
  const latest = blocks[blocks.length - 1];
  if (first?.lead && latest?.lead) {
    const initialShare = first.summary.activityMinutes
      ? Math.round((first.lead.minutes / first.summary.activityMinutes) * 100)
      : 0;
    const latestShare = latest.summary.activityMinutes
      ? Math.round((latest.lead.minutes / latest.summary.activityMinutes) * 100)
      : 0;
    if (first.lead.category === latest.lead.category && Math.abs(latestShare - initialShare) >= 8) {
      entries.push({
        period: '纵向变化',
        title: `${latest.lead.category}的投入占比${latestShare > initialShare ? '上升' : '回落'}`,
        narrative: `虽然主线没有更换，但它在全部活动中的比重从约 ${initialShare}%变为 ${latestShare}%。这代表重心正在加深或松动；比单看总时长更重要的是观察这种变化是否与阶段目标一致。`,
        evidence: `首段约 ${initialShare}%，最近阶段约 ${latestShare}%，变化 ${Math.abs(latestShare - initialShare)} 个百分点。`,
        tone: 'shift',
      });
    }
  }

  return entries;
}

export default function AIAnalysisPage() {
  const [section, setSection] = useState<AiSection>('overview');
  const [reportPeriod, setReportPeriod] = useState<ReportPeriod>('daily');
  const [habitRange, setHabitRange] = useState<HabitRange>('30d');
  const [now] = useState(() => new Date());
  const [customStart, setCustomStart] = useState(() => dateToInputValue(shiftDate(new Date(), -6)));
  const [customEnd, setCustomEnd] = useState(() => dateToInputValue(new Date()));
  const [revision, setRevision] = useState(0);
  const [lastUpdated, setLastUpdated] = useState<number | null>(null);
  const [modelMenuOpen, setModelMenuOpen] = useState(false);
  const [modelDialogOpen, setModelDialogOpen] = useState(false);
  const [apiUrl, setApiUrl] = useState('');
  const [apiKey, setApiKey] = useState('');
  const [keyVisible, setKeyVisible] = useState(false);
  const [modelMode, setModelMode] = useState<'list' | 'manual'>('list');
  const [modelId, setModelId] = useState('');
  const [modelsLoaded, setModelsLoaded] = useState(false);
  const [modelsBusy, setModelsBusy] = useState(false);
  const [connectionBusy, setConnectionBusy] = useState(false);
  const [apiConfigured, setApiConfigured] = useState(false);
  const [apiMessage, setApiMessage] = useState<{ tone: 'success' | 'error' | 'info'; text: string } | null>(null);
  const modelMenuRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!modelMenuOpen && !modelDialogOpen) return;
    const closeOnOutsideClick = (event: PointerEvent) => {
      if (modelMenuRef.current && !modelMenuRef.current.contains(event.target as Node)) {
        setModelMenuOpen(false);
      }
    };
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        setModelMenuOpen(false);
        setModelDialogOpen(false);
      }
    };
    window.addEventListener('pointerdown', closeOnOutsideClick);
    window.addEventListener('keydown', closeOnEscape);
    return () => {
      window.removeEventListener('pointerdown', closeOnOutsideClick);
      window.removeEventListener('keydown', closeOnEscape);
    };
  }, [modelDialogOpen, modelMenuOpen]);

  const { start, end } = useMemo(
    () => {
      if (section === 'habits') {
        const habitDays = habitRange === '30d' ? 30 : habitRange === '90d' ? 90 : 180;
        return { start: shiftDate(now, -(habitDays - 1)), end: now };
      }
      if (section === 'reports' && reportPeriod === 'weekly') return { start: shiftDate(now, -6), end: now };
      if (section === 'reports' && reportPeriod === 'monthly') return { start: shiftDate(now, -29), end: now };
      if (section === 'reports' && reportPeriod === 'yearly') return { start: shiftDate(now, -364), end: now };
      return { start: parseDateInput(customStart), end: parseDateInput(customEnd) };
    },
    [customEnd, customStart, habitRange, now, reportPeriod, section]
  );

  const validRange = start <= end;
  const report = useMemo(
    () => (validRange ? buildAnalysis(collectSamples(start, end)) : null),
    [end, start, validRange],
  );

  const rangeLabel = section === 'reports' && reportPeriod === 'daily'
    ? `今天 · ${formatDate(start)}`
    : `${formatDate(start)} — ${formatDate(end)}`;

  const summaryText = report ? sectionSummary(reportPeriod, report) : '';
  const behaviorEntries = useMemo(() => {
    const days = section === 'reports'
      ? reportPeriod === 'daily' ? 1 : reportPeriod === 'weekly' ? 7 : reportPeriod === 'monthly' ? 30 : 365
      : section === 'habits' ? habitRange === '30d' ? 30 : habitRange === '90d' ? 90 : 180 : 365;
    return buildBehaviorEntries(collectSamples(shiftDate(now, -(days - 1)), now));
  }, [habitRange, now, reportPeriod, section, revision]);
  const habits = useMemo(() => {
    const habitDays = habitRange === '30d' ? 30 : habitRange === '90d' ? 90 : 180;
    return buildHabitAnalysis(collectSamples(shiftDate(now, -(habitDays - 1)), now));
  }, [habitRange, now, revision]);

  const updatePreview = () => {
    setRevision((current) => current + 1);
    setLastUpdated(Date.now());
  };

  const discoverPreviewModels = () => {
    if (!apiUrl.trim() || !apiKey.trim()) {
      setApiMessage({ tone: 'error', text: '请填写 API URL 和 Key，再查看模型列表。此预览不会发送这些内容。' });
      return;
    }
    setModelsBusy(true);
    setApiMessage({ tone: 'info', text: '正在加载本地示例模型……不会连接 API。' });
    window.setTimeout(() => {
      setModelsLoaded(true);
      setModelMode('list');
      setModelId(previewModels[0].id);
      setModelsBusy(false);
      setApiMessage({ tone: 'success', text: '已加载 3 个示例模型；真实模型发现将在后端接入后启用。' });
    }, 450);
  };

  const testPreviewConnection = () => {
    if (!apiUrl.trim() || !apiKey.trim() || !modelId.trim()) {
      setApiMessage({ tone: 'error', text: '请填写 URL、Key 和模型 ID 后再测试。' });
      return;
    }
    setConnectionBusy(true);
    setApiMessage({ tone: 'info', text: '正在模拟连接测试……未向 URL 发出请求。' });
    window.setTimeout(() => {
      setConnectionBusy(false);
      setApiMessage({ tone: 'success', text: '本地预览检查通过；尚未实际连接或验证服务商凭据。' });
    }, 450);
  };

  const savePreviewConfig = () => {
    if (!apiUrl.trim() || !apiKey.trim() || !modelId.trim()) {
      setApiMessage({ tone: 'error', text: '请先填写 API URL、Key 和模型 ID。' });
      return;
    }
    setApiConfigured(true);
    setModelDialogOpen(false);
    setModelMenuOpen(false);
    setApiMessage({ tone: 'info', text: '配置仅保留在当前页面预览内存中，刷新后不会保留。' });
  };

  return (
    <div className="page ai-analysis-preview">
      <header className="ai-preview-header">
        <div className="ai-preview-heading">
          <h2>AI分析</h2>
        </div>
        <div className="ai-preview-controls">
          <button className="ai-preview-refresh" type="button" onClick={updatePreview}>
            <span aria-hidden="true">↻</span>
            {revision ? '刷新分析' : '生成分析'}
          </button>
        </div>
      </header>

      <nav className="ai-section-nav" role="tablist" aria-label="分析主题">
        {aiSections.map((item) => (
          <button
            key={item.id}
            type="button"
            role="tab"
            aria-selected={section === item.id}
            className={section === item.id ? 'is-active' : ''}
            onClick={() => setSection(item.id)}
          >
            <strong>{item.label}</strong>
            <span>{item.caption}</span>
          </button>
        ))}
      </nav>

      {section === 'reports' && (
        <div className="ai-preview-section-toolbar">
          <div className="ai-habit-range" role="tablist" aria-label="报告周期">
            {reportPeriods.map((item) => (
              <button key={item.id} type="button" role="tab" aria-selected={reportPeriod === item.id}
                className={reportPeriod === item.id ? 'is-active' : ''} onClick={() => setReportPeriod(item.id)}>
                {item.label}
              </button>
            ))}
          </div>
          <span className="ai-preview-toolbar-note">按周期回顾记录与任务表现</span>
        </div>
      )}

      {section === 'habits' && (
        <div className="ai-preview-section-toolbar">
          <div className="ai-habit-range" role="tablist" aria-label="习惯分析区间">
            {([
              ['30d', '近 30 天'],
              ['90d', '近 90 天'],
              ['180d', '近 180 天'],
            ] as [HabitRange, string][]).map(([value, label]) => (
              <button
                key={value}
                type="button"
                role="tab"
                aria-selected={habitRange === value}
                className={habitRange === value ? 'is-active' : ''}
                onClick={() => setHabitRange(value)}
              >
                {label}
              </button>
            ))}
          </div>
          <span className="ai-preview-toolbar-note">长期行为画像 · 示例数据</span>
        </div>
      )}

      {!validRange || !report ? (
        <div className="ai-preview-empty" role="alert">请选择有效的日期范围，开始日期不能晚于结束日期。</div>
      ) : section === 'habits' ? (
        <div className="ai-habit-layout">
          <section className="ai-preview-section ai-habit-profile" aria-labelledby="ai-habit-profile-title">
            <div className="ai-preview-section-heading">
              <div><h3 id="ai-habit-profile-title">行为画像</h3></div>
            </div>
            <div className="ai-habit-score-grid">
              <article><span>专注利用</span><strong>{habits.focusScore}%</strong><small>有效活动占记录时长</small></article>
              <article><span>稳定程度</span><strong>{habits.consistency}%</strong><small>达到 6 小时记录的天数</small></article>
              <article><span>高峰日</span><strong>{['周日', '周一', '周二', '周三', '周四', '周五', '周六'][habits.peakWeekday]}</strong><small>记录时长最高</small></article>
            </div>
            <div className="ai-habit-primary">
              <span>长期主线</span>
              <strong>{habits.primary.category}</strong>
              <p>{habits.primary.detail} · 累计 {formatMinutes(habits.primary.minutes)}</p>
            </div>
          </section>

          <section className="ai-preview-section ai-habit-timeline" aria-labelledby="ai-habit-timeline-title">
            <div className="ai-preview-section-heading">
              <div><h3 id="ai-habit-timeline-title">时间花在了哪里</h3></div>
            </div>
            <div className="ai-preview-activity-list">
              {report.activities.map((activity) => {
                const share = report.activityMinutes ? (activity.minutes / report.activityMinutes) * 100 : 0;
                return (
                  <div className="ai-preview-activity-row" key={activity.category}>
                    <div className="ai-preview-activity-copy">
                      <span className={`ai-preview-activity-dot tone-${activityColors[activity.category] ?? 'other'}`} aria-hidden="true" />
                      <div><strong>{activity.category}</strong><span>{activity.detail}</span></div>
                    </div>
                    <div className="ai-preview-activity-meter" aria-label={`${activity.category} ${Math.round(share)}%`}>
                      <span className={`tone-${activityColors[activity.category] ?? 'other'}`} style={{ width: `${share}%` }} />
                    </div>
                    <div className="ai-preview-activity-value"><strong>{formatShortMinutes(activity.minutes)}</strong><span>{Math.round(share)}%</span></div>
                  </div>
                );
              })}
            </div>
          </section>

          <section className="ai-preview-interpretation ai-behavior-journal" aria-labelledby="ai-habit-insights-title">
            <div className="ai-preview-interpretation-heading">
              <div><span className="ai-journal-kicker">BEHAVIOR JOURNAL</span><h3 id="ai-habit-insights-title">这段时间，你的生活重心如何移动</h3></div>
            </div>
            <p className="ai-journal-intro">不只汇总做了什么，也尝试解释投入变化可能意味着什么。下面的判断都附有记录依据，供你回看和修正。</p>
            <div className="ai-behavior-timeline">
              {behaviorEntries.map((entry) => (
                <article className={`ai-behavior-entry is-${entry.tone}`} key={`${entry.period}-${entry.title}`}>
                  <div className="ai-behavior-entry-marker"><span /></div>
                  <div className="ai-behavior-entry-copy">
                    <span className="ai-behavior-period">{entry.period}</span>
                    <h4>{entry.title}</h4>
                    <p>{entry.narrative}</p>
                    <small><strong>记录依据</strong>{entry.evidence}</small>
                  </div>
                </article>
              ))}
            </div>
            <div className="ai-journal-boundary">当前页面仍使用示例数据；接入真实历史记录后，才能生成可信的个人年度轨迹与阶段变化。</div>
          </section>
        </div>
      ) : (
        <>
          {section !== 'utilization' && <section className="ai-preview-summary" aria-labelledby="ai-preview-summary-title">
            <div className="ai-preview-total">
              <span className="ai-preview-overline">{rangeLabel} · 示例数据</span>
              <strong>{formatMinutes(report.activityMinutes)}</strong>
              <span className="ai-preview-total-label">有效活动时长</span>
            </div>
            <div className="ai-preview-summary-copy">
              <div className="ai-preview-summary-title-row">
                <div>
                  <h3 id="ai-preview-summary-title">周期摘要</h3>
                </div>
                {lastUpdated && <span className="ai-preview-updated">已刷新</span>}
              </div>
              <p>{summaryText}</p>
            </div>
          </section>}

          {(section === 'overview' || section === 'reports' || section === 'tasks') && <section className="ai-preview-facts" aria-label="关键指标">
            <article className="ai-preview-fact">
              <span className="ai-preview-fact-label">任务完成</span>
              <strong>{report.completedTasks}<small> / {report.totalTasks}</small></strong>
            </article>
            <article className="ai-preview-fact">
              <span className="ai-preview-fact-label">完成偏差</span>
              <strong className={report.completedDeviationMinutes > 0 ? 'is-warn' : ''}>
                {report.completedDeviationMinutes > 0 ? '+' : report.completedDeviationMinutes < 0 ? '−' : ''}{formatShortMinutes(Math.abs(report.completedDeviationMinutes))}
              </strong>
            </article>
            <article className="ai-preview-fact">
              <span className="ai-preview-fact-label">超出预估</span>
              <strong className={report.overtimeMinutes > 0 ? 'is-warn' : ''}>{formatShortMinutes(report.overtimeMinutes)}</strong>
            </article>
            <article className="ai-preview-fact">
              <span className="ai-preview-fact-label">记录利用率</span>
              <strong>{report.utilization === null ? '—' : `${Math.round(report.utilization)}%`}</strong>
            </article>
          </section>}

          <div className="ai-preview-data-grid">
            {section !== 'tasks' && <section className="ai-preview-section ai-preview-activity" aria-labelledby="ai-preview-activity-title">
              <div className="ai-preview-section-heading">
                <div>
                  <h3 id="ai-preview-activity-title">活动构成</h3>
                </div>
              </div>
              <div className="ai-preview-activity-list">
                {report.activities.map((activity) => {
                  const share = report.activityMinutes ? (activity.minutes / report.activityMinutes) * 100 : 0;
                  return (
                    <div className="ai-preview-activity-row" key={activity.category}>
                      <div className="ai-preview-activity-copy">
                        <span className={`ai-preview-activity-dot tone-${activityColors[activity.category] ?? 'other'}`} aria-hidden="true" />
                        <div><strong>{activity.category}</strong><span>{activity.detail}</span></div>
                      </div>
                      <div className="ai-preview-activity-meter" aria-label={`${activity.category} ${Math.round(share)}%`}>
                        <span className={`tone-${activityColors[activity.category] ?? 'other'}`} style={{ width: `${share}%` }} />
                      </div>
                      <div className="ai-preview-activity-value"><strong>{formatShortMinutes(activity.minutes)}</strong><span>{Math.round(share)}%</span></div>
                    </div>
                  );
                })}
              </div>
            </section>}

            {section !== 'utilization' && <section className="ai-preview-section ai-preview-tasks" aria-labelledby="ai-preview-tasks-title">
              <div className="ai-preview-section-heading">
                <div>
                  <h3 id="ai-preview-tasks-title">任务进度</h3>
                </div>
              </div>
              <div className="ai-preview-task-legend" aria-label="任务进度颜色说明">
                <span><i className="is-complete" aria-hidden="true" />按时完成</span>
                <span><i className="is-incomplete" aria-hidden="true" />未完成</span>
                <span><i className="is-overtime" aria-hidden="true" />超时</span>
              </div>
              <div className="ai-preview-task-list">
                {report.tasks.map((task) => {
                  const variance = task.completedActualMinutes - task.completedEstimateMinutes;
                  const totalOccurrences = task.occurrences || 1;
                  const onTimeShare = (task.onTimeCount / totalOccurrences) * 100;
                  const incompleteShare = (task.incompleteCount / totalOccurrences) * 100;
                  const overtimeShare = (task.overtimeCount / totalOccurrences) * 100;
                  return (
                    <article className="ai-preview-task-row" key={task.name}>
                      <div className="ai-preview-task-main">
                        <div className="ai-preview-task-name"><strong>{task.name}</strong></div>
                        <div
                          className="ai-preview-task-progress"
                          role="img"
                          aria-label={`${task.name}：按时完成 ${Math.round(onTimeShare)}%，未完成 ${Math.round(incompleteShare)}%，超时 ${Math.round(overtimeShare)}%`}
                        >
                          <span className="is-complete" style={{ width: `${onTimeShare}%` }} />
                          <span className="is-incomplete" style={{ width: `${incompleteShare}%` }} />
                          <span className="is-overtime" style={{ width: `${overtimeShare}%` }} />
                        </div>
                      </div>
                      <div
                        className="ai-preview-task-time"
                        role="group"
                        aria-label={`实际 ${formatShortMinutes(task.actualMinutes)}，预估 ${formatShortMinutes(task.estimateMinutes)}`}
                      >
                        <strong>{formatShortMinutes(task.actualMinutes)} <span>/ {formatShortMinutes(task.estimateMinutes)}</span></strong>
                        <small>
                          {task.completedCount ? `偏差 ${variance > 0 ? '+' : variance < 0 ? '−' : ''}${formatShortMinutes(Math.abs(variance))}` : '无完成记录'}
                        </small>
                      </div>
                    </article>
                  );
                })}
              </div>
            </section>}
          </div>

          {(section === 'overview' || section === 'reports') && <section className="ai-preview-interpretation" aria-labelledby="ai-preview-interpretation-title">
            <div className="ai-preview-interpretation-heading">
              <div>
                <span className="ai-journal-kicker">BEHAVIOR JOURNAL</span>
                <h3 id="ai-preview-interpretation-title">行为复盘</h3>
              </div>
            </div>
            <div className="ai-behavior-timeline">
              {behaviorEntries.slice(-3).map((entry) => (
                <article className={`ai-behavior-entry is-${entry.tone}`} key={`${entry.period}-${entry.title}`}>
                  <div className="ai-behavior-entry-marker"><span /></div>
                  <div className="ai-behavior-entry-copy">
                    <span className="ai-behavior-period">{entry.period}</span>
                    <h4>{entry.title}</h4>
                    <p>{entry.narrative}</p>
                    <small><strong>依据</strong>{entry.evidence}</small>
                  </div>
                </article>
              ))}
            </div>
            <div className="ai-journal-boundary">示例分析仅演示叙事形式，不代表真实个人历史结论。</div>
          </section>}
        </>
      )}

      <footer className="ai-model-config-footer" ref={modelMenuRef}>
        <div className="ai-model-config-caption">
          <span className="ai-model-config-dot" aria-hidden="true" />
          <div><strong>AI 模型</strong><span>{apiConfigured ? '当前页面预览已配置' : '尚未配置 API'}</span></div>
        </div>
        <div className="ai-model-config-menu-wrap">
          <button
            type="button"
            className="ai-model-config-trigger"
            aria-haspopup="menu"
            aria-expanded={modelMenuOpen}
            onClick={() => setModelMenuOpen((open) => !open)}
          >
            <span className="ai-model-config-label">{apiConfigured ? modelId : '模型配置'}</span>
            <svg className="ai-model-config-chevron" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
              <path d="m6 9 6 6 6-6" />
            </svg>
          </button>
          {modelMenuOpen && (
            <div className="ai-model-config-menu" role="menu" aria-label="AI 模型菜单">
              <div className="ai-model-menu-summary">
                <span>当前模型</span>
                <strong>{apiConfigured ? modelId : '未配置'}</strong>
              </div>
              <button
                type="button"
                role="menuitem"
                onClick={() => {
                  setModelMenuOpen(false);
                  setApiMessage(null);
                  setModelDialogOpen(true);
                }}
              >
                <span>设置 API 与模型</span><span aria-hidden="true">→</span>
              </button>
            </div>
          )}
        </div>
        <span className="ai-model-config-preview-note">仅预览</span>
      </footer>

      {modelDialogOpen && (
        <div
          className="ai-model-dialog-backdrop"
          onMouseDown={(event) => {
            if (event.target === event.currentTarget) setModelDialogOpen(false);
          }}
        >
          <section className="ai-model-dialog" role="dialog" aria-modal="true" aria-labelledby="ai-model-dialog-title">
            <header className="ai-model-dialog-header">
              <div><h3 id="ai-model-dialog-title">AI API 配置</h3><p>设置兼容 OpenAI API 格式的服务地址与模型。</p></div>
              <button type="button" className="ai-model-dialog-close" aria-label="关闭" onClick={() => setModelDialogOpen(false)}>×</button>
            </header>

            <div className="ai-model-preview-warning" role="note">
              <strong>仅界面预览</strong>
              <span>模型发现、连接测试和保存均为本地模拟。不会发送 API 请求、保存密钥或写入设置。</span>
            </div>

            <div className="ai-model-form">
              <label className="ai-model-field">
                <span>API URL</span>
                <input
                  type="url"
                  value={apiUrl}
                  placeholder="https://api.example.com/v1"
                  onChange={(event) => setApiUrl(event.target.value)}
                  autoComplete="url"
                />
                <small>填写服务商提供的 API 根地址</small>
              </label>

              <div className="ai-model-field">
                <label className="ai-model-field-label" htmlFor="ai-api-key">API Key</label>
                <div className="ai-model-key-input">
                  <input
                    id="ai-api-key"
                    name="ai-api-key"
                    type="text"
                    className={keyVisible ? '' : 'is-masked'}
                    value={apiKey}
                    placeholder="输入密钥（当前不会发送或保存）"
                    onChange={(event) => setApiKey(event.target.value)}
                    autoComplete="off"
                    autoCapitalize="off"
                    spellCheck={false}
                  />
                  <button type="button" onClick={() => setKeyVisible((visible) => !visible)} aria-label={keyVisible ? '隐藏 API Key' : '显示 API Key'}>
                    {keyVisible ? '隐藏' : '显示'}
                  </button>
                </div>
              </div>

              <div className="ai-model-field">
                <div className="ai-model-label-row"><span>模型</span><button type="button" className="ai-model-fetch" disabled={modelsBusy} onClick={discoverPreviewModels}>{modelsBusy ? '读取中…' : '获取模型列表'}</button></div>
                <div className="ai-model-mode-switch" role="tablist" aria-label="模型选择方式">
                  <button type="button" role="tab" aria-selected={modelMode === 'list'} className={modelMode === 'list' ? 'is-active' : ''} onClick={() => { setModelMode('list'); if (modelsLoaded && !previewModels.some((model) => model.id === modelId)) setModelId(previewModels[0].id); }}>列表选择</button>
                  <button type="button" role="tab" aria-selected={modelMode === 'manual'} className={modelMode === 'manual' ? 'is-active' : ''} onClick={() => setModelMode('manual')}>手动输入</button>
                </div>
                {modelMode === 'list' ? (
                  <select
                    value={modelId}
                    disabled={!modelsLoaded}
                    onChange={(event) => setModelId(event.target.value)}
                    aria-label="选择模型"
                  >
                    <option value="">{modelsLoaded ? '请选择模型' : '先获取模型列表'}</option>
                    {previewModels.map((model) => <option value={model.id} key={model.id}>{model.label} · {model.id}</option>)}
                  </select>
                ) : (
                  <input value={modelId} placeholder="例如：your-model-id" onChange={(event) => setModelId(event.target.value)} />
                )}
                {modelMode === 'list' && <small>{modelsLoaded ? '列表为演示数据，实际可用模型以服务商返回为准。' : '获取失败时可切换到“手动输入”填写模型 ID。'}</small>}
              </div>
            </div>

            {apiMessage && <div className={`ai-model-message is-${apiMessage.tone}`} role={apiMessage.tone === 'error' ? 'alert' : 'status'}>{apiMessage.text}</div>}

            <footer className="ai-model-dialog-actions">
              <button type="button" className="ai-model-secondary-action" disabled={connectionBusy} onClick={testPreviewConnection}>{connectionBusy ? '测试中…' : '测试连接'}</button>
              <div><button type="button" className="ai-model-cancel-action" onClick={() => setModelDialogOpen(false)}>取消</button><button type="button" className="ai-model-save-action" onClick={savePreviewConfig}>保存到本页预览</button></div>
            </footer>
          </section>
        </div>
      )}
    </div>
  );
}
