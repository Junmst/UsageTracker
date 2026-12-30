interface ClientIssue {
  kind: string;
  page: string;
  message: string;
  stack: string;
}

const MAX_ISSUES = 50;
const issues: (ClientIssue & { timestamp: string })[] = [];
let installed = false;
let reported = 0;

export function reportClientIssue(kind: string, value: unknown, detail = ''): void {
  const error = value instanceof Error ? value : new Error(typeof value === 'string' ? value : 'Unknown client error');
  const issue = {
    kind: kind.slice(0, 40),
    page: typeof document === 'undefined' ? 'unknown' : document.documentElement.dataset.activePage ?? 'shell',
    message: error.message.slice(0, 1000),
    stack: `${error.stack ?? ''}\n${detail}`.slice(0, 6000),
    timestamp: new Date().toISOString(),
  };
  issues.push(issue);
  if (issues.length > MAX_ISSUES) issues.shift();
  console.error('[Shiji client]', issue.kind, issue.page, error);
  if (typeof window !== 'undefined') {
    const host = window as Window & { shijiDiagnostics?: { issues: typeof issues } };
    host.shijiDiagnostics = { issues };
    if (reported++ < MAX_ISSUES) {
      void fetch('/api/client-errors', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(issue), keepalive: true,
      }).catch(() => undefined);
    }
  }
}

export function installClientDiagnostics(): void {
  if (installed || typeof window === 'undefined') return;
  installed = true;
  window.addEventListener('error', (event) => {
    if (event instanceof ErrorEvent) {
      reportClientIssue('window.error', event.error ?? event.message, `${event.filename}:${event.lineno}:${event.colno}`);
    }
  });
  window.addEventListener('unhandledrejection', (event) => reportClientIssue('unhandledrejection', event.reason));
}
