import { useState } from 'react';

type AnalysisPeriod = 'today' | 'week';

const activities = [
  { name: '国考学习', detail: 'Obsidian · 浏览器', minutes: 168, share: 48 },
  { name: '项目开发', detail: 'VS Code · 终端', minutes: 132, share: 38 },
  { name: '视频学习', detail: '浏览器视频', minutes: 46, share: 13 },
  { name: '其他活动', detail: '零散使用', minutes: 4, share: 1 },
];

const insightCards = [
  {
    mark: '01',
    title: '上午更容易进入连续状态',
    body: '今天最长的一段连续活动出现在 09:20—11:08，中途只发生了一次短暂切换。',
  },
  {
    mark: '02',
    title: '资料浏览多于整理输出',
    body: '浏览器使用时间约占学习活动的 31%，可以留出一段时间专门归纳和产出。',
  },
  {
    mark: '03',
    title: '切换主要集中在任务交界处',
    body: '18 次上下文切换中，有 12 次发生在学习和项目开发之间，适合按时段分开安排。',
  },
];

function formatMinutes(minutes: number) {
  const hours = Math.floor(minutes / 60);
  const rest = minutes % 60;
  if (!hours) return `${rest} 分钟`;
  return rest ? `${hours} 小时 ${rest} 分钟` : `${hours} 小时`;
}

export default function AIAnalysisPage() {
  const [period, setPeriod] = useState<AnalysisPeriod>('today');
  const [generated, setGenerated] = useState(false);

  const isWeek = period === 'week';
  const totalMinutes = isWeek ? 1864 : 350;
  const focusScore = isWeek ? 72 : 76;

  return (
    <div className="page ai-analysis-page">
      <div className="page-header ai-analysis-header">
        <div>
          <div className="page-kicker">AI ACTIVITY REVIEW</div>
          <h2>AI分析</h2>
          <div className="page-subtitle">只分析使用行为和时间分布，不修改任务清单状态</div>
        </div>
        <div className="header-actions ai-analysis-actions">
          <div className="ai-period-switch" role="tablist" aria-label="分析周期">
            <button className={period === 'today' ? 'active' : ''} role="tab" aria-selected={period === 'today'} onClick={() => setPeriod('today')}>今天</button>
            <button className={period === 'week' ? 'active' : ''} role="tab" aria-selected={period === 'week'} onClick={() => setPeriod('week')}>本周</button>
          </div>
          <button className="toolbar-button active" onClick={() => setGenerated(true)}>
            {generated ? '分析已更新' : '生成分析'}
          </button>
        </div>
      </div>

      <section className="panel ai-analysis-hero">
        <div className="ai-analysis-hero-copy">
          <span className="eyebrow">{isWeek ? 'WEEKLY PATTERN' : "TODAY'S PATTERN"}</span>
          <h3>{generated ? '新的活动总结已经准备好' : isWeek ? '这周的时间主要花在学习和项目推进上' : '今天主要围绕学习和项目推进展开'}</h3>
          <p>
            {generated
              ? '分析已根据最新使用记录重新整理，重点放在时间分布、连续活动和可执行建议。'
              : isWeek
                ? '过去 7 天有 5 天出现连续工作时段，周中活动最集中。'
                : '你在上午完成了较长的连续活动，下午在学习和项目开发之间切换较多。'}
          </p>
          <div className="ai-analysis-hero-meta">
            <span><i className="task-meta-dot task-meta-dot-accent" />有效使用 {formatMinutes(totalMinutes)}</span>
            <span><i className="task-meta-dot" />分析 {isWeek ? '7 天' : '今天'} 的活动记录</span>
          </div>
        </div>
        <div className="ai-analysis-score">
          <strong>{focusScore}%</strong>
          <span>连续专注度</span>
        </div>
      </section>

      <div className="card-grid ai-analysis-metrics">
        <div className="stat-card"><div className="stat-card-top"><span className="label">有效使用</span><span className="stat-card-mark">◷</span></div><div className="value accent">{formatMinutes(totalMinutes)}</div><div className="hint">排除空闲和无效停留</div></div>
        <div className="stat-card"><div className="stat-card-top"><span className="label">最长连续</span><span className="stat-card-mark">⌁</span></div><div className="value">1小时48分</div><div className="hint">09:20 — 11:08</div></div>
        <div className="stat-card"><div className="stat-card-top"><span className="label">上下文切换</span><span className="stat-card-mark">◇</span></div><div className="value">18 次</div><div className="hint">学习与开发之间较多</div></div>
        <div className="stat-card"><div className="stat-card-top"><span className="label">待整理记录</span><span className="stat-card-mark">✦</span></div><div className="value">6 条</div><div className="hint">可在使用明细中处理</div></div>
      </div>

      <div className="ai-analysis-grid">
        <section className="panel ai-summary-panel">
          <div className="ai-panel-heading">
            <div><span className="eyebrow">AI SUMMARY</span><h3>活动总结</h3></div>
            <span className="ai-summary-state">已生成</span>
          </div>
          <p className="ai-summary-lead">你今天的主要时间投入在国考学习和项目开发上，学习活动更集中在上午，下午的切换次数有所增加。</p>
          <div className="ai-summary-points">
            <div><span>主要活动</span><strong>国考学习、项目开发</strong></div>
            <div><span>当前节奏</span><strong>上午连续，下午分散</strong></div>
            <div><span>建议重点</span><strong>减少资料浏览，增加整理输出</strong></div>
          </div>
        </section>

        <section className="panel ai-activity-panel">
          <div className="ai-panel-heading">
            <div><span className="eyebrow">TIME COMPOSITION</span><h3>时间构成</h3></div>
            <span className="toolbar-hint">有效时长</span>
          </div>
          <div className="ai-activity-list">
            {activities.map((activity) => (
              <div className="ai-activity-row" key={activity.name}>
                <div className="ai-activity-label"><strong>{activity.name}</strong><span>{activity.detail}</span></div>
                <div className="ai-activity-bar"><span style={{ width: `${activity.share}%` }} /></div>
                <strong className="ai-activity-time">{formatMinutes(activity.minutes)}</strong>
              </div>
            ))}
          </div>
        </section>
      </div>

      <section className="panel ai-insights-panel">
        <div className="ai-panel-heading">
          <div><span className="eyebrow">PATTERNS & SUGGESTIONS</span><h3>发现与建议</h3></div>
          <span className="toolbar-hint">可作为明天的安排参考</span>
        </div>
        <div className="ai-insight-grid">
          {insightCards.map((card) => (
            <article className="ai-insight-card" key={card.mark}>
              <span>{card.mark}</span>
              <div><strong>{card.title}</strong><p>{card.body}</p></div>
            </article>
          ))}
        </div>
      </section>
    </div>
  );
}
