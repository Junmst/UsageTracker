import './TaskListPage.css';

export default function TaskListPage() {
  return (
    <div className="page task-list-page">
      <header className="task-list-header">
        <div>
          <h2>任务清单</h2>
          <p>页面功能仍在构思中，现有分类和使用记录不受影响。</p>
        </div>
        <span className="task-list-design-status">待设计</span>
      </header>
      <section className="panel task-list-design-note" aria-labelledby="task-list-design-title">
        <div className="task-list-design-mark" aria-hidden="true">?</div>
        <div>
          <h3 id="task-list-design-title">先确定它要解决什么问题</h3>
          <p>任务清单是否需要独立于分类、要不要管理状态或目标，以及它与 AI 分析如何配合，尚未定案。确定方案后再实现，避免重复现有分类能力。</p>
        </div>
      </section>
    </div>
  );
}
