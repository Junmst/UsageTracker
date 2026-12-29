import './AIAnalysisPage.css';

export default function AIAnalysisPage() {
  return (
    <div className="page ai-analysis-preview">
      <header className="ai-preview-header">
        <div className="ai-preview-heading"><h2>AI分析</h2></div>
        <span className="ai-analysis-design-status">待重构</span>
      </header>
      <section className="ai-preview-section ai-analysis-design-note" aria-labelledby="ai-analysis-design-title">
        <h3 id="ai-analysis-design-title">等待任务清单方案确定</h3>
        <p>当前分析页原型使用虚构的任务完成率、预估偏差和超时指标。任务数据模型与分析目标尚未确定，暂不展示这些数字，避免把示例误认为真实记录。</p>
      </section>
    </div>
  );
}
