import { useEffect, useRef, useState } from 'react';
import { usePageActive } from '../lib/pageActivity';

type DateRange = { from: string; to: string } | null;

type Props = {
  value: DateRange;
  onChange: (value: DateRange) => void;
  max?: string;
};

export default function DateRangePopover({ value, onChange, max }: Props) {
  const pageActive = usePageActive();
  const [open, setOpen] = useState(false);
  const [closing, setClosing] = useState(false);
  const [from, setFrom] = useState(value?.from ?? '');
  const [to, setTo] = useState(value?.to ?? max ?? '');
  const ref = useRef<HTMLDivElement>(null);
  const closeTimerRef = useRef<number | null>(null);

  const cancelScheduledClose = () => {
    if (closeTimerRef.current === null) return;
    window.clearTimeout(closeTimerRef.current);
    closeTimerRef.current = null;
    setClosing(false);
  };

  const scheduleClose = () => {
    cancelScheduledClose();
    if (!open) return;
    setClosing(true);
    closeTimerRef.current = window.setTimeout(() => {
      setOpen(false);
      setClosing(false);
      closeTimerRef.current = null;
    }, 600);
  };

  const toggleOpen = () => {
    cancelScheduledClose();
    if (open) {
      scheduleClose();
      return;
    }
    setClosing(false);
    setOpen(true);
  };

  useEffect(() => {
    setFrom(value?.from ?? '');
    setTo(value?.to ?? max ?? '');
  }, [value, max]);

  useEffect(() => {
    if (!pageActive) { setOpen(false); setClosing(false); cancelScheduledClose(); return; }
    const close = (event: MouseEvent) => {
      if (!ref.current?.contains(event.target as Node)) scheduleClose();
    };
    document.addEventListener('mousedown', close);
    return () => document.removeEventListener('mousedown', close);
  }, [pageActive, open]);

  useEffect(() => () => cancelScheduledClose(), []);

  const apply = () => {
    if (!from || !to) return;
    const ordered = from <= to ? { from, to } : { from: to, to: from };
    onChange(ordered);
    scheduleClose();
  };

  const clear = () => {
    onChange(null);
    setFrom('');
    setTo('');
    scheduleClose();
  };

  return (
    <div
      className="date-range-popover"
      ref={ref}
      onMouseEnter={cancelScheduledClose}
      onMouseLeave={scheduleClose}
    >
      <button
        className={`toolbar-button${value ? ' active' : ''}`}
        title={value ? `查询区间：${value.from} 至 ${value.to}` : '设置查询时间区间'}
        onClick={toggleOpen}
      >
        {value ? `${value.from} 至 ${value.to}` : '查询区间'}
      </button>
      {(open || closing) && (
        <div className={`date-range-panel${closing ? ' date-range-panel-closing' : ''}`}>
          <strong>查询时间区间</strong>
          <span className="date-range-hint">只影响明细显示，不影响分类作用范围</span>
          <label>开始日期<input type="date" value={from} max={to || max} onChange={(event) => setFrom(event.target.value)} /></label>
          <label>结束日期<input type="date" value={to} min={from || undefined} max={max} onChange={(event) => setTo(event.target.value)} /></label>
          <div className="date-range-actions">
            <button className="toolbar-button" onClick={clear}>清除</button>
            <button className="toolbar-button active" disabled={!from || !to} onClick={apply}>应用</button>
          </div>
        </div>
      )}
    </div>
  );
}
