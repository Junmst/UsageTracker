import { useState } from 'react';

type NavId = 'overview' | 'sessions' | 'distribution' | 'process' | 'subject' | 'ai' | 'tasks' | 'subjectManagement' | 'settings';

export interface NavItem {
  id: NavId;
  title: string;
  group: string;
}

// 镜像桌面版 ModuleRegistry：分组、图标、顺序一致
export const NAV_ITEMS: NavItem[] = [
  { id: 'overview', title: '总览', group: 'WORKSPACE' },
  { id: 'sessions', title: '使用明细', group: 'WORKSPACE' },
  { id: 'distribution', title: '时长分布', group: 'WORKSPACE' },
  { id: 'process', title: '进程统计', group: 'WORKSPACE' },
  { id: 'subject', title: '分类统计', group: 'WORKSPACE' },
  { id: 'ai', title: 'AI分析', group: 'WORKSPACE' },
  { id: 'tasks', title: '任务清单', group: 'WORKSPACE' },
  { id: 'subjectManagement', title: '分类管理', group: 'TOOLS' },
  { id: 'settings', title: '设置', group: 'TOOLS' },
];

function NavigationIcon({ name }: { name: NavId }) {
  const shared = {
    width: 18,
    height: 18,
    viewBox: '0 0 24 24',
    fill: 'none',
    stroke: 'currentColor',
    strokeWidth: 1.7,
    strokeLinecap: 'round' as const,
    strokeLinejoin: 'round' as const,
    'aria-hidden': true as const,
    focusable: false as const,
  };

  switch (name) {
    case 'overview':
      return <svg {...shared}><rect x="3.5" y="3.5" width="7" height="7" rx="1.5"/><rect x="13.5" y="3.5" width="7" height="4" rx="1.3"/><rect x="13.5" y="10.5" width="7" height="10" rx="1.5"/><rect x="3.5" y="13.5" width="7" height="7" rx="1.5"/></svg>;
    case 'sessions':
      return <svg {...shared}><rect x="3.5" y="4.5" width="17" height="15" rx="2"/><path d="M4 9h16"/><circle cx="7" cy="6.8" r=".45" fill="currentColor"/><circle cx="9.5" cy="6.8" r=".45" fill="currentColor"/><path d="M7.5 12.5h9M7.5 15.5h5"/></svg>;
    case 'distribution':
      return <svg {...shared}><circle cx="10.5" cy="12" r="7.5"/><path d="M10.5 8v4l3 1.8M16 4.8a8.5 8.5 0 0 1 3.2 3.1"/><path d="m18.1 4.2 1.6.6-.2 1.7"/></svg>;
    case 'process':
      return <svg {...shared}><path d="M4 20.5h16"/><rect x="5" y="12" width="3.4" height="8.5" rx="1"/><rect x="10.3" y="7.5" width="3.4" height="13" rx="1"/><rect x="15.6" y="3.5" width="3.4" height="17" rx="1"/></svg>;
    case 'subject':
      return <svg {...shared}><path d="M12 8v4m0 0H6v4m6-4h6v4"/><circle cx="12" cy="5.5" r="2.5"/><circle cx="6" cy="18.5" r="2.5"/><circle cx="18" cy="18.5" r="2.5"/></svg>;
    case 'ai':
      return <svg {...shared}><path d="m12 3.5 1.8 5.7 5.7 1.8-5.7 1.8-1.8 5.7-1.8-5.7-5.7-1.8 5.7-1.8L12 3.5Z"/><path d="m19 16 .8 2.2L22 19l-2.2.8L19 22l-.8-2.2L16 19l2.2-.8L19 16Z"/></svg>;
    case 'tasks':
      return <svg {...shared}><rect x="5.5" y="4.5" width="13" height="17" rx="2"/><path d="M9 4.5v-1h6v1M8.5 11.5l1.8 1.8 3.2-3.4M14.5 12h2M8.5 17h8"/></svg>;
    case 'subjectManagement':
      return <svg {...shared}><path d="M20 13.2 13.2 20H5v-8.2L11.8 5H20v8.2Z"/><circle cx="15.5" cy="8.5" r="1.1"/></svg>;
    case 'settings':
      return <svg {...shared}><circle cx="12" cy="12" r="7.2"/><circle cx="12" cy="12" r="2.7"/><path d="M12 2.5v2.2M12 19.3v2.2M2.5 12h2.2M19.3 12h2.2M5.3 5.3l1.6 1.6m10.2 10.2 1.6 1.6m0-13.4-1.6 1.6M6.9 17.1l-1.6 1.6"/></svg>;
  }
}

interface Props {
  active: string;
  onSelect: (id: string) => void;
}

export default function Sidebar({ active, onSelect }: Props) {
  const groups = ['WORKSPACE', 'TOOLS'];
  const [expanded, setExpanded] = useState(true);

  return (
    <div
      className={`sidebar-container${expanded ? ' expanded' : ''}`}
    >
      <aside className={`sidebar${expanded ? ' expanded' : ' collapsed'}`}>
        <div className="sidebar-brand">
          <span className="sidebar-brand-mark">◴</span>
          <span className="sidebar-brand-text">时迹</span>
          <button
            type="button"
            className={`sidebar-toggle${expanded ? ' expanded' : ''}`}
            aria-label={expanded ? '收起导航栏' : '展开导航栏'}
            title={expanded ? '收起导航栏' : '展开导航栏'}
            aria-expanded={expanded}
            onClick={() => setExpanded((current) => !current)}
          >
            <svg className="sidebar-toggle-chevron" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
              <path d={expanded ? 'M16.5 4.5 7.5 12l9 7.5' : 'm7.5 4.5 9 7.5-9 7.5'} />
            </svg>
          </button>
        </div>

        {groups.map((group) => (
          <div className="nav-group" key={group}>
            <div className="nav-group-title">{group}</div>
            {NAV_ITEMS.filter((item) => item.group === group).map((item) => (
              <button
                key={item.id}
                className={`nav-item${active === item.id ? ' active' : ''}`}
                aria-current={active === item.id ? 'page' : undefined}
                title={!expanded ? item.title : undefined}
                onClick={() => onSelect(item.id)}
              >
                <span className="nav-icon"><NavigationIcon name={item.id} /></span>
                <span className="nav-title">{item.title}</span>
              </button>
            ))}
          </div>
        ))}
      </aside>
    </div>
  );
}
