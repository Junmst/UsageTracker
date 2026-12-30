import { Component, type ErrorInfo, type ReactNode } from 'react';
import { reportClientIssue } from '../lib/diagnostics';

export default class PageErrorBoundary extends Component<
  { children: ReactNode; page: string },
  { error: Error | null }
> {
  state: { error: Error | null } = { error: null };

  static getDerivedStateFromError(error: Error) {
    return { error };
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    reportClientIssue(`react.${this.props.page}`, error, info.componentStack ?? '');
  }

  render() {
    if (!this.state.error) return this.props.children;
    return (
      <section className="panel page-error-state" role="alert">
        <h2>页面加载异常</h2>
        <p>其他页面和历史记录不受影响。异常已记入本机诊断日志。</p>
        <p>{this.state.error.message}</p>
        <div className="header-actions">
          <button className="toolbar-button" onClick={() => this.setState({ error: null })}>重试本页</button>
          <button className="toolbar-button" onClick={() => window.location.reload()}>刷新整个看板</button>
        </div>
      </section>
    );
  }
}
