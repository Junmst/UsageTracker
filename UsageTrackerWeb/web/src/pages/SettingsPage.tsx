import { useEffect, useRef, useState } from 'react';
import { api } from '../lib/api';
import type { AgentStatus, LauncherConfig, Meta, SubjectDefinition, TransferPreview } from '../lib/api';
import { useDataChange } from '../lib/events';
import { usePageActive } from '../lib/pageActivity';
import type { ThemeController } from '../theme';
import type { DistributionMergeMode } from '../components/TimeDistribution';
import { HotkeyInput } from '../components/HotkeyInput';

const TASK_NOTIFICATION_STORAGE = 'shiji.task-completion-notification';
const ACCENT_PICKER_STORAGE = 'shiji.accent-picker-coordinates';

function getAccentPickerCoordinates(accent: string) {
  const current = hexToHsl(accent);
  if (current.saturation > 0.001) {
    if (current.hue < 0.5) {
      try {
        const saved = JSON.parse(localStorage.getItem(ACCENT_PICKER_STORAGE) ?? 'null') as { hue?: number } | null;
        if (saved && Number.isFinite(saved.hue) && saved.hue! > 359.5 && saved.hue! <= 360) {
          current.hue = saved.hue!;
        }
      } catch { /* Ignore invalid picker coordinates. */ }
    }
    return current;
  }

  try {
    const saved = JSON.parse(localStorage.getItem(ACCENT_PICKER_STORAGE) ?? 'null') as { hue?: number; saturation?: number } | null;
    if (saved && Number.isFinite(saved.hue) && Number.isFinite(saved.saturation)) {
      current.hue = Math.max(0, Math.min(360, saved.hue!));
      current.saturation = Math.max(0, Math.min(1, saved.saturation!));
    } else {
      current.saturation = 1;
    }
  } catch {
    current.saturation = 1;
  }
  return current;
}

function saveAccentPickerCoordinates(hue: number, saturation: number) {
  localStorage.setItem(ACCENT_PICKER_STORAGE, JSON.stringify({ hue, saturation }));
}

interface Props {
  theme: ThemeController;
  distributionMergeMode: DistributionMergeMode;
  onDistributionMergeModeChange: (value: DistributionMergeMode) => void;
}

export default function SettingsPage({
  theme,
  distributionMergeMode,
  onDistributionMergeModeChange,
}: Props) {
  const pageActive = usePageActive();
  const [meta, setMeta] = useState<Meta | null>(null);
  const [mode, setMode] = useState<'dark' | 'light' | 'system'>(theme.mode);
  const [initialPickerCoordinates] = useState(() => getAccentPickerCoordinates(theme.accent));
  const [hue, setHue] = useState(initialPickerCoordinates.hue);
  const [brightness, setBrightness] = useState(initialPickerCoordinates.lightness);
  const [saturation, setSaturation] = useState(initialPickerCoordinates.saturation);
  const planePoint = { x: hue / 360, y: 1 - brightness };
  const [isDragging, setIsDragging] = useState(false);
  const [agent, setAgent] = useState<AgentStatus | null>(null);
  const [agentBusy, setAgentBusy] = useState(false);
  const [agentMessage, setAgentMessage] = useState('');
  const [transferBusy, setTransferBusy] = useState(false);
  const [transferMessage, setTransferMessage] = useState('');
  const [transferPreview, setTransferPreview] = useState<TransferPreview | null>(null);
  const [previewSessionCount, setPreviewSessionCount] = useState<number | null>(null);
  const [idleTimeoutMinutes, setIdleTimeoutMinutes] = useState<number>(1);
  const [idleTimeoutInput, setIdleTimeoutInput] = useState<string>('1');
  const [idleTimeoutBusy, setIdleTimeoutBusy] = useState(false);
  const [idleTimeoutMessage, setIdleTimeoutMessage] = useState('');
  const [taskNotificationEnabled, setTaskNotificationEnabled] = useState(
    () => localStorage.getItem(TASK_NOTIFICATION_STORAGE) !== 'off'
  );
  const [compactOpacity, setCompactOpacity] = useState(1);
  const compactInteractingRef = useRef(false);
  const compactSaveTimerRef = useRef<number | null>(null);
  const [launcherConfig, setLauncherConfig] = useState<LauncherConfig | null>(null);
  const [launcherBusy, setLauncherBusy] = useState(false);
  const [launcherMessage, setLauncherMessage] = useState('');
  const planeRef = useRef<HTMLDivElement>(null);
  const locallyPreviewedAccentRef = useRef<string | null>(null);
  const transferInputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (locallyPreviewedAccentRef.current === theme.accent) {
      locallyPreviewedAccentRef.current = null;
      return;
    }
    const current = getAccentPickerCoordinates(theme.accent);
    setHue(current.hue);
    setSaturation(current.saturation);
    setBrightness(current.lightness);
  }, [theme.accent]);

  useEffect(() => {
    if (!pageActive) {
      if (compactSaveTimerRef.current !== null) window.clearTimeout(compactSaveTimerRef.current);
      compactSaveTimerRef.current = null;
      return;
    }
    const refreshMetaSettings = () => {
      void api.meta().then(setMeta).catch(() => undefined);
      void api.settings().then((snapshot) => {
        const value = snapshot.idleTimeoutMinutes ?? 1;
        setIdleTimeoutMinutes(value);
        setIdleTimeoutInput(String(value));
        applyCompactOpacityFromServer(snapshot.compactWindowOpacity);
      }).catch(() => undefined);
    };
    refreshMetaSettings();
    void api.launcherConfig(true).then(setLauncherConfig).catch(() => undefined);
    const loadAgent = () => void api.agentStatus(false).then(setAgent).catch(() => setAgent(null));
    loadAgent();
    const timer = window.setInterval(loadAgent, 10000);
    return () => {
      window.clearInterval(timer);
      if (compactSaveTimerRef.current !== null) window.clearTimeout(compactSaveTimerRef.current);
    };
  }, [pageActive]);

  // 后台配置/数据变化（空闲时长、记录数、库大小等）自动更新，无需手动刷新
  useDataChange(() => {
    void api.meta().then(setMeta).catch(() => undefined);
    void api.settings().then((snapshot) => {
      const value = snapshot.idleTimeoutMinutes ?? 1;
      setIdleTimeoutMinutes(value);
      setIdleTimeoutInput(String(value));
      applyCompactOpacityFromServer(snapshot.compactWindowOpacity);
    }).catch(() => undefined);
  }, pageActive);

  // 小窗背景透明度：拖动时本地即时显示、停止操作 250ms 后持久化到 settings.json；
  // 拖动期间不接受服务端回推，避免滑块被回读值抢回。
  const applyCompactOpacityFromServer = (value: number | null | undefined) => {
    if (compactInteractingRef.current) return;
    setCompactOpacity(Math.min(1, Math.max(0, value ?? 1)));
  };

  const scheduleCompactOpacitySave = (value: number) => {
    if (compactSaveTimerRef.current !== null) window.clearTimeout(compactSaveTimerRef.current);
    compactSaveTimerRef.current = window.setTimeout(() => {
      compactSaveTimerRef.current = null;
      void api.saveCompactOpacity(value).catch(() => undefined);
    }, 250);
  };

  const saveIdleTimeout = async () => {
    const trimmed = idleTimeoutInput.trim();
    const parsed = Number(trimmed);
    if (!Number.isInteger(parsed) || parsed < 1 || parsed > 1440) {
      setIdleTimeoutMessage('请输入 1-1440 之间的整数分钟数');
      return;
    }
    if (parsed === idleTimeoutMinutes) {
      setIdleTimeoutMessage('当前已是该值');
      return;
    }
    setIdleTimeoutBusy(true);
    setIdleTimeoutMessage('正在保存…');
    try {
      await api.saveIdleTimeout(parsed);
      setIdleTimeoutMinutes(parsed);
      setIdleTimeoutInput(String(parsed));
      setIdleTimeoutMessage('已保存');
    } catch (error) {
      setIdleTimeoutMessage(error instanceof Error ? error.message : '保存失败');
    } finally {
      setIdleTimeoutBusy(false);
    }
  };

  const toggleTaskNotification = () => {
    const next = !taskNotificationEnabled;
    setTaskNotificationEnabled(next);
    localStorage.setItem(TASK_NOTIFICATION_STORAGE, next ? 'on' : 'off');
    window.dispatchEvent(new CustomEvent('shiji:task-notification-change'));
  };

  const refreshLauncherConfig = () =>
    api.launcherConfig(true).then(setLauncherConfig).catch(() => undefined);

  const saveBrowserHotkey = async (modifiers: number, key: number) => {
    setLauncherBusy(true);
    setLauncherMessage('正在保存网页快捷键…');
    try {
      const result = await api.saveBrowserHotkey(modifiers, key);
      await refreshLauncherConfig();
      setLauncherMessage(`已保存网页快捷键 ${result.gesture}`);
    } catch (error) {
      setLauncherMessage(`网页快捷键保存失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const clearBrowserHotkey = async () => {
    if (!launcherConfig?.browserHotkey) return;
    setLauncherBusy(true);
    setLauncherMessage('正在清除网页快捷键…');
    try {
      await api.saveBrowserHotkey(0, 0);
      await refreshLauncherConfig();
      setLauncherMessage('已清除网页快捷键');
    } catch (error) {
      setLauncherMessage(`清除网页快捷键失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const saveIdleHotkey = async (modifiers: number, key: number) => {
    setLauncherBusy(true);
    setLauncherMessage('正在保存空闲快捷键…');
    try {
      const result = await api.saveIdleHotkey(modifiers, key);
      await refreshLauncherConfig();
      setLauncherMessage(`已保存空闲快捷键 ${result.gesture}`);
    } catch (error) {
      setLauncherMessage(`空闲快捷键保存失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const clearIdleHotkey = async () => {
    if (!launcherConfig?.manualIdleHotkey) return;
    setLauncherBusy(true);
    setLauncherMessage('正在清除空闲快捷键…');
    try {
      await api.saveIdleHotkey(0, 0);
      await refreshLauncherConfig();
      setLauncherMessage('已清除空闲快捷键');
    } catch (error) {
      setLauncherMessage(`清除空闲快捷键失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const saveStatusWindowHotkey = async (modifiers: number, key: number) => {
    setLauncherBusy(true);
    setLauncherMessage('正在保存小窗快捷键…');
    try {
      const result = await api.saveStatusWindowHotkey(modifiers, key);
      await refreshLauncherConfig();
      setLauncherMessage(`已保存小窗快捷键 ${result.gesture}`);
    } catch (error) {
      setLauncherMessage(`小窗快捷键保存失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const clearStatusWindowHotkey = async () => {
    if (!launcherConfig?.statusWindowHotkey) return;
    setLauncherBusy(true);
    setLauncherMessage('正在清除小窗快捷键…');
    try {
      await api.saveStatusWindowHotkey(0, 0);
      await refreshLauncherConfig();
      setLauncherMessage('已清除小窗快捷键');
    } catch (error) {
      setLauncherMessage(`清除小窗快捷键失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const toggleStartup = async (enabled: boolean) => {
    setLauncherBusy(true);
    setLauncherMessage(enabled ? '正在开启登录后启动…' : '正在关闭登录后启动…');
    try {
      await api.setStartupEnabled(enabled);
      await refreshLauncherConfig();
      setLauncherMessage(enabled ? '已开启登录后启动' : '已关闭登录后启动');
    } catch (error) {
      setLauncherMessage(`设置失败：${error instanceof Error ? error.message : '未知原因'}`);
    } finally {
      setLauncherBusy(false);
    }
  };

  const previewColor = (color: string) => {
    const normalized = `#${color.replace(/^#/, '').toUpperCase()}`;
    locallyPreviewedAccentRef.current = normalized;
    theme.setAccent(normalized);
    if (theme.accent === normalized) locallyPreviewedAccentRef.current = null;
    void api.saveAppearance(theme.mode, normalized).catch(() => undefined);
  };
  const updatePlane = (clientX: number, clientY: number) => {
    const rect = planeRef.current?.getBoundingClientRect();
    if (!rect) return;
    const x = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
    const y = Math.max(0, Math.min(1, (clientY - rect.top) / rect.height));
    const nextHue = x * 360;
    const nextBrightness = 1 - y;
    setHue(nextHue);
    setBrightness(nextBrightness);
    saveAccentPickerCoordinates(nextHue, saturation);
    const nextColor = hslToHex(nextHue, saturation, nextBrightness);
    previewColor(nextColor);
  };

  const exportTransfer = async (kind: 'usage' | 'settings' | 'full') => {
    setTransferBusy(true);
    setTransferMessage('正在导出…');
    try {
      const result = await api.transferExport(kind);
      setTransferMessage('导出完成');
      window.open(api.transferDownloadUrl(result.path), '_blank', 'noopener,noreferrer');
    } catch (error) {
      setTransferMessage(error instanceof Error ? error.message : '导出失败');
    } finally {
      setTransferBusy(false);
    }
  };

  const previewTransfer = async (file: File) => {
    setTransferBusy(true);
    setTransferMessage('正在上传并分析…');
    try {
      const uploaded = await api.transferUpload(file);
      const preview = await api.transferPreview(uploaded.path, file.name.toLowerCase().endsWith('.json') ? 'settings' : 'full');
      setTransferPreview(preview);
      setPreviewSessionCount(null);
      setTransferMessage('导入预览已生成');
    } catch (error) {
      setTransferMessage(error instanceof Error ? error.message : '导入预览失败');
    } finally {
      setTransferBusy(false);
    }
  };

  const previewTransferSessions = async () => {
    if (!transferPreview) return;
    setTransferBusy(true);
    try {
      const sessions = await api.transferPreviewSessions(transferPreview.filePath);
      setPreviewSessionCount(sessions.length);
      setTransferMessage(`仅查看预览已加载 ${sessions.length.toLocaleString()} 条记录`);
    } catch (error) {
      setTransferMessage(error instanceof Error ? error.message : '预览记录读取失败');
    } finally {
      setTransferBusy(false);
    }
  };

  const importTransfer = async () => {
    if (!transferPreview) return;
    setTransferBusy(true);
    setTransferMessage('正在导入…');
    try {
      await api.transferImport(transferPreview.filePath, 'merge', 'KeepLocal', 'Merge');
      setTransferMessage('导入完成，分类配置已保存');
      setTransferPreview(null);
      setMeta(await api.meta());
    } catch (error) {
      setTransferMessage(error instanceof Error ? error.message : '导入失败');
    } finally {
      setTransferBusy(false);
    }
  };

  return (
    <div className="page">
      <div className="page-header">
        <div>
          <h2>设置</h2>
          <div className="page-subtitle">主题与后台控制已接入网页 · 分类、关键词和白名单请在“分类管理”中操作</div>
        </div>
      </div>

      <div className="panel agent-panel">
        <div className="panel-title">后台记录</div>
        <div className="agent-controls">
          <div className="agent-status-line">
            <span className={`status-pulse${agent?.tracking ? ' active' : ''}`} />
            <strong>{agent?.tracking ? '正在记录' : agent?.running ? '后台已启动但当前未记录' : '后台未运行'}</strong>
            {agent?.activeProcessName && <span className="toolbar-hint">当前：{agent.activeProcessName}</span>}
          </div>
          <div className="agent-actions">
            <button className="toolbar-button" disabled={agentBusy || agent?.running === true} onClick={async () => { setAgentBusy(true); setAgentMessage('正在启动…'); try { await api.startAgent(); const next = await api.agentStatus(true); setAgent(next); setAgentMessage('后台记录已启动'); } catch (error) { setAgentMessage(error instanceof Error ? error.message : '启动失败'); } finally { setAgentBusy(false); } }}>启动后台记录</button>
            <button className="toolbar-button" disabled={agentBusy || !agent?.running} onClick={async () => { setAgentBusy(true); setAgentMessage('正在进入手动空闲…'); try { await api.enterManualIdle(); const next = await api.agentStatus(true); setAgent(next); setAgentMessage(next.isManualIdle ? '已进入手动空闲' : '后台未确认手动空闲状态'); } catch (error) { setAgentMessage(error instanceof Error ? error.message : '操作失败'); } finally { setAgentBusy(false); } }}>进入手动空闲</button>
            <button className="toolbar-button" disabled={agentBusy || !agent?.running} onClick={async () => { setAgentBusy(true); setAgentMessage('正在重启…'); try { await api.restartAgent(); const next = await api.agentStatus(true); setAgent(next); setAgentMessage('后台记录已重启'); } catch (error) { setAgentMessage(error instanceof Error ? error.message : '重启失败'); } finally { setAgentBusy(false); } }}>重启后台记录</button>
            <button className="toolbar-button danger-button" disabled={agentBusy || !agent?.running} onClick={async () => { if (!window.confirm('确定退出后台记录程序吗？')) return; setAgentBusy(true); setAgentMessage('正在退出…'); try { await api.exitAgent(); setAgent(null); setAgentMessage('后台记录已退出，可点击“启动后台记录”重新启动'); } catch (error) { setAgentMessage(error instanceof Error ? error.message : '退出失败'); } finally { setAgentBusy(false); } }}>退出后台记录</button>
          </div>
          {agentMessage && <div className="toolbar-hint agent-message">{agentMessage}</div>}
        </div>
      </div>

      <div className="panel idle-panel">
        <div className="panel-title">空闲判定</div>
        <div className="idle-timeout-row">
          <div className="idle-timeout-label">
            <span>空闲判定时长</span>
            <span className="toolbar-hint">无操作超过该时长即进入空闲状态</span>
          </div>
          <div className="idle-timeout-input">
            <input
              type="number"
              min={1}
              max={1440}
              value={idleTimeoutInput}
              onChange={(event) => setIdleTimeoutInput(event.target.value)}
              disabled={idleTimeoutBusy}
            />
            <span className="idle-timeout-unit">分钟</span>
            <button
              className="toolbar-button"
              disabled={idleTimeoutBusy}
              onClick={() => void saveIdleTimeout()}
            >保存</button>
            <span className="toolbar-hint idle-timeout-current">当前：{idleTimeoutMinutes} 分钟</span>
          </div>
          {idleTimeoutMessage && <div className="toolbar-hint agent-message">{idleTimeoutMessage}</div>}
        </div>
      </div>

      <div className="panel task-notification-settings-panel">
        <div className="panel-title">任务完成提示</div>
        <div className="task-notification-settings-row">
          <div className="task-notification-setting-copy">
            <strong>任务达到目标时长后显示桌面提示</strong>
            <span>任务进度只按有效使用时长计算；此处只控制完成后的提示方式。</span>
          </div>
          <button
            className={`toolbar-button launcher-toggle${taskNotificationEnabled ? ' active' : ''}`}
            onClick={toggleTaskNotification}
            aria-pressed={taskNotificationEnabled}
          >
            {taskNotificationEnabled ? '已开启' : '已关闭'}
          </button>
        </div>
      </div>

      <div className="panel appearance-panel">
        <div className="panel-title">个性化</div>
        <div className="appearance-layout">
          <div className="appearance-mode-column">
            <div className="appearance-label">模式</div>
            <div className="mode-row mode-column">
              <button className={`toolbar-button${mode === 'dark' ? ' active' : ''}`} onClick={() => { setMode('dark'); theme.setMode('dark'); void api.saveAppearance('Dark', theme.colors.accent); }}>深色</button>
              <button className={`toolbar-button${mode === 'light' ? ' active' : ''}`} onClick={() => { setMode('light'); theme.setMode('light'); void api.saveAppearance('Light', theme.colors.accent); }}>浅色</button>
              <button className={`toolbar-button${mode === 'system' ? ' active' : ''}`} onClick={() => { setMode('system'); theme.setMode('system'); void api.saveAppearance('System', theme.colors.accent); }}>跟随系统</button>
            </div>
            <div className="appearance-label distribution-merge-label">分布图合并</div>
            <div className="mode-row mode-column merge-mode-column">
              {[
                ['exact', '精确分段'],
                ['process', '同进程合并'],
                ['continuous', '连续区间合并'],
              ].map(([value, label]) => (
                <button
                  key={value}
                  className={`toolbar-button${distributionMergeMode === value ? ' active' : ''}`}
                  onClick={() => onDistributionMergeModeChange(value as DistributionMergeMode)}
                >
                  {label}
                </button>
              ))}
            </div>
            <div className="appearance-label launcher-section-label">快捷键与启动</div>
            <div className="launcher-rows">
              <div className="launcher-row">
                <span className="launcher-row-name">网页快捷键</span>
                <HotkeyInput
                  value={launcherConfig?.browserHotkey?.gesture ?? null}
                  disabled={launcherBusy}
                  onCapture={(modifiers, key) => void saveBrowserHotkey(modifiers, key)}
                  onClear={() => void clearBrowserHotkey()}
                />
              </div>
              <div className="launcher-row">
                <span className="launcher-row-name">空闲快捷键</span>
                <HotkeyInput
                  value={launcherConfig?.manualIdleHotkey?.gesture ?? null}
                  disabled={launcherBusy}
                  onCapture={(modifiers, key) => void saveIdleHotkey(modifiers, key)}
                  onClear={() => void clearIdleHotkey()}
                />
              </div>
              <div className="launcher-row">
                <span className="launcher-row-name">小窗快捷键</span>
                <HotkeyInput
                  value={launcherConfig?.statusWindowHotkey?.gesture ?? null}
                  disabled={launcherBusy}
                  onCapture={(modifiers, key) => void saveStatusWindowHotkey(modifiers, key)}
                  onClear={() => void clearStatusWindowHotkey()}
                />
              </div>
              <div className="launcher-row">
                <span className="launcher-row-name">开机自启动</span>
                <button
                  className={`toolbar-button launcher-toggle${launcherConfig?.startupEnabled ? ' active' : ''}`}
                  disabled={launcherBusy}
                  onClick={() => void toggleStartup(!launcherConfig?.startupEnabled)}
                >{launcherConfig?.startupEnabled ? '已开启' : '已关闭'}</button>
              </div>
              {launcherMessage && <div className="toolbar-hint agent-message">{launcherMessage}</div>}
            </div>
          </div>
          <div className="appearance-theme-column">
            <div className="appearance-section">
          <div className="appearance-label">主题色</div>
          <div className="theme-palette-editor">
            <div className="theme-palette-main">
              <div
                ref={planeRef}
                className="theme-color-plane"
                onContextMenu={(event) => event.preventDefault()}
                style={{ background: `linear-gradient(to top, #000, transparent 52%, #fff), linear-gradient(to right, hsl(0 100% 50%), hsl(60 100% 50%), hsl(120 100% 50%), hsl(180 100% 50%), hsl(240 100% 50%), hsl(300 100% 50%), hsl(360 100% 50%))` }}
                onPointerDown={(event) => { event.currentTarget.setPointerCapture(event.pointerId); setIsDragging(true); updatePlane(event.clientX, event.clientY); }}
                onPointerMove={(event) => { if (event.buttons === 1 || isDragging) updatePlane(event.clientX, event.clientY); }}
                onPointerUp={() => setIsDragging(false)}
                onPointerCancel={() => setIsDragging(false)}
              >
                <span
                  className="theme-color-marker"
                  style={{
                    left: `max(11px, min(calc(100% - 11px), ${planePoint.x * 100}%))`,
                    top: `max(11px, min(calc(100% - 11px), ${planePoint.y * 100}%))`,
                  }}
                />
              </div>
              <input
                aria-label="颜色深浅度"
                className="theme-palette-slider shade-slider"
                type="range"
                min="0"
                max="1"
                step="0.01"
                value={brightness}
                onChange={(event) => {
                  const value = Number(event.target.value);
                  setBrightness(value);
                  saveAccentPickerCoordinates(hue, saturation);
                  previewColor(hslToHex(hue, saturation, value));
                }}
              />
              <input
                aria-label="饱和度"
                className="theme-palette-slider saturation-slider"
                type="range"
                min="0"
                max="1"
                step="0.01"
                value={saturation}
                style={{ background: `linear-gradient(to right, hsl(${hue} 0% ${brightness * 100}%), hsl(${hue} 100% ${brightness * 100}%))` }}
                onChange={(event) => {
                  const value = Number(event.target.value);
                  setSaturation(value);
                  saveAccentPickerCoordinates(hue, value);
                  previewColor(hslToHex(hue, value, brightness));
                }}
              />
              <div className="panel-opacity-control">
                <div className="panel-opacity-heading">
                  <span>卡片透明度</span>
                  <strong>{Math.round(theme.panelOpacity * 100)}%</strong>
                </div>
                <input
                  aria-label="卡片透明度"
                  className="theme-palette-slider opacity-slider"
                  type="range"
                  min="0"
                  max="1"
                  step="0.01"
                  value={theme.panelOpacity}
                  onChange={(event) => theme.setPanelOpacity(Number(event.target.value))}
                />
              </div>
              <div className="panel-opacity-control">
                <div className="panel-opacity-heading">
                  <span>小窗背景透明度</span>
                  <strong>{Math.round(compactOpacity * 100)}%</strong>
                </div>
                <input
                  aria-label="小窗背景透明度"
                  className="theme-palette-slider opacity-slider"
                  type="range"
                  min="0"
                  max="1"
                  step="0.01"
                  value={compactOpacity}
                  onPointerDown={() => { compactInteractingRef.current = true; }}
                  onPointerUp={() => { compactInteractingRef.current = false; }}
                  onPointerCancel={() => { compactInteractingRef.current = false; }}
                  onKeyDown={() => { compactInteractingRef.current = true; }}
                  onKeyUp={() => { compactInteractingRef.current = false; }}
                  onChange={(event) => {
                    const value = Number(event.target.value);
                    setCompactOpacity(value);
                    scheduleCompactOpacitySave(value);
                  }}
                />
                <div className="toolbar-hint">拖到 0% 时小窗边框与阴影一并消失，仅留文字与状态灯浮在桌面</div>
              </div>
            </div>
            </div>
          </div>
        </div>
      </div>
    </div>

      <div className="panel transfer-panel">
        <div className="panel-title">数据迁移</div>
        <div className="toolbar-hint">使用数据、分类配置和完整备份均由后台代理执行，导入前会先生成预览。</div>
        <div className="agent-actions">
          <button className="toolbar-button" disabled={transferBusy} onClick={() => void exportTransfer('usage')}>导出使用数据</button>
          <button className="toolbar-button" disabled={transferBusy} onClick={() => void exportTransfer('settings')}>导出分类配置</button>
          <button className="toolbar-button" disabled={transferBusy} onClick={() => void exportTransfer('full')}>导出完整备份</button>
          <button className="toolbar-button" disabled={transferBusy} onClick={() => transferInputRef.current?.click()}>导入并预览</button>
          <input ref={transferInputRef} type="file" accept=".json,.zip" hidden onChange={(event) => { const file = event.target.files?.[0]; if (file) void previewTransfer(file); event.currentTarget.value = ''; }} />
        </div>
        {transferPreview && (
          <div className="toolbar-hint">
            {transferPreview.kind} · {transferPreview.totalRecords.toLocaleString()} 条记录 · 新增 {transferPreview.nonConflictCount.toLocaleString()} · 冲突 {transferPreview.conflictCount.toLocaleString()}
            <button className="toolbar-button" disabled={transferBusy} onClick={() => void previewTransferSessions()}>仅查看预览</button>
            {previewSessionCount !== null && <span>已加载 {previewSessionCount.toLocaleString()} 条</span>}
            <button className="toolbar-button active" disabled={transferBusy} onClick={() => void importTransfer()}>合并导入</button>
            <button className="toolbar-button" disabled={transferBusy} onClick={() => { setTransferPreview(null); setPreviewSessionCount(null); }}>取消</button>
          </div>
        )}
        {transferMessage && <div className="toolbar-hint agent-message">{transferMessage}</div>}
      </div>

      <div className="panel info-list">
        <div className="info-row">
          <span>数据源</span>
          <span className="info-value">{meta?.databasePath ?? '—'}</span>
        </div>
        <div className="info-row">
          <span>数据库大小</span>
          <span className="info-value">{meta?.databaseSizeMb ?? 0} MB</span>
        </div>
        <div className="info-row">
          <span>会话记录</span>
          <span className="info-value">{(meta?.sessionCount ?? 0).toLocaleString()} 条</span>
        </div>
        <div className="info-row">
          <span>最早记录</span>
          <span className="info-value">{meta?.earliestDate ?? '—'}</span>
        </div>
        <div className="info-row">
          <span>当前主题色</span>
          <span className="info-value">
            <span className="swatch-dot" style={{ background: theme.colors.accent }} />
            {theme.colors.accent}
          </span>
        </div>
        <div className="info-row">
          <span>主题模式</span>
          <span className="info-value">{theme.mode === 'dark' ? '深色' : theme.mode === 'light' ? '浅色' : '跟随系统'}</span>
        </div>
      </div>
    </div>
  );
}

function hexToHsl(hex: string) {
  const value = hex.replace(/^#/, '');
  if (!/^[0-9a-f]{6}$/i.test(value)) return { hue: 0, saturation: 0, lightness: 0.5 };

  const red = parseInt(value.slice(0, 2), 16) / 255;
  const green = parseInt(value.slice(2, 4), 16) / 255;
  const blue = parseInt(value.slice(4, 6), 16) / 255;
  const max = Math.max(red, green, blue);
  const min = Math.min(red, green, blue);
  const delta = max - min;
  const lightness = (max + min) / 2;
  const saturation = delta === 0 ? 0 : delta / (1 - Math.abs(2 * lightness - 1));
  let hue = 0;

  if (delta > 0) {
    if (max === red) hue = ((green - blue) / delta) % 6;
    else if (max === green) hue = (blue - red) / delta + 2;
    else hue = (red - green) / delta + 4;
    hue *= 60;
    if (hue < 0) hue += 360;
  }

  return { hue, saturation, lightness };
}

function hslToHex(hue: number, saturation: number, lightness: number): string {
  hue = ((hue % 360) + 360) % 360;
  saturation = Math.max(0, Math.min(1, saturation));
  lightness = Math.max(0, Math.min(1, lightness));
  const a = saturation * Math.min(lightness, 1 - lightness);
  const f = (n: number) => {
    const k = (n + hue / 30) % 12;
    const color = lightness - a * Math.max(-1, Math.min(k - 3, Math.min(9 - k, 1)));
    return Math.round(255 * color).toString(16).padStart(2, '0');
  };
  return `${f(0)}${f(8)}${f(4)}`.toUpperCase();
}

export function SubjectStructure({ definitions }: { definitions: SubjectDefinition[] }) {
  const [keyword, setKeyword] = useState('');
  const [majorName, setMajorName] = useState<string | null>(null);
  const [collapsedParents, setCollapsedParents] = useState<Set<string>>(new Set());

  if (definitions.length === 0) {
    return <div className="panel loading">未配置分类</div>;
  }

  const kw = keyword.trim().toLowerCase();
  const hit = (text: string) => kw.length === 0 || text.toLowerCase().includes(kw);
  const branchMatches = (major: SubjectDefinition) =>
    hit(major.name) ||
    (major.children ?? []).some(hit) ||
    (major.parents ?? []).some(
      (parent) => hit(parent.name) || (parent.children ?? []).some(hit)
    );

  const majors = definitions.filter(branchMatches);
  const selectedMajor = majors.find((major) => major.name === majorName) ?? null;
  const selectedParents = (selectedMajor?.parents ?? []).filter(
    (parent) =>
      kw.length === 0 ||
      hit(selectedMajor?.name ?? '') ||
      hit(parent.name) ||
      (parent.children ?? []).some(hit)
  );
  const selectedDirectChildren = (selectedMajor?.children ?? []).filter(
    (child) => kw.length === 0 || hit(selectedMajor?.name ?? '') || hit(child)
  );
  const parentCount = definitions.reduce((sum, major) => sum + (major.parents ?? []).length, 0);
  const childCount = definitions.reduce(
    (sum, major) =>
      sum +
      (major.children ?? []).length +
      (major.parents ?? []).reduce((parentSum, parent) => parentSum + (parent.children ?? []).length, 0),
    0
  );

  const clearSelection = () => {
    setMajorName(null);
    setKeyword('');
  };

  return (
    <div className="subject-manage">
      <div className="subject-manage-toolbar">
        <div className="search-shell">
          <span className="search-symbol">⌕</span>
          <input
            className="search-input"
            value={keyword}
            placeholder="搜索大类、父类或子类"
            onChange={(event) => setKeyword(event.target.value)}
          />
          {keyword && (
            <button className="search-clear" onClick={() => setKeyword('')} aria-label="清除搜索">
              ×
            </button>
          )}
        </div>
        <button className="toolbar-button" onClick={clearSelection}>清除选择</button>
        <span className="toolbar-hint">
          {selectedMajor ? `正在查看：${selectedMajor.name}` : '选择左侧大类查看完整分类结构'}
        </span>
      </div>

      <div className="subject-manage-summary">
        <div className="manage-stat accent-stat">
          <span className="manage-stat-icon">◇</span>
          <div><strong>{majors.length}</strong><span>大类</span></div>
        </div>
        <div className="manage-stat">
          <span className="manage-stat-icon">◈</span>
          <div><strong>{parentCount}</strong><span>父类</span></div>
        </div>
        <div className="manage-stat">
          <span className="manage-stat-icon">✦</span>
          <div><strong>{childCount}</strong><span>子类</span></div>
        </div>
      </div>

      <div className="subject-manage-layout">
        <aside className="panel subject-manage-sidebar">
          <div className="manage-section-heading">
            <div><span className="eyebrow">分类目录</span><strong>大类</strong></div>
            <span className="section-count">{majors.length}</span>
          </div>
          <div className="subject-major-list">
            {majors.map((major, index) => {
              const children = (major.children ?? []).length + (major.parents ?? []).reduce(
                (sum, parent) => sum + (parent.children ?? []).length,
                0
              );
              return (
                <button
                  key={major.name}
                  className={`subject-major-card${major.name === majorName ? ' active' : ''}`}
                  onClick={() => setMajorName(major.name)}
                >
                  <span className="major-index">{String(index + 1).padStart(2, '0')}</span>
                  <span className="major-card-main">
                    <strong className="ellipsis">{major.name}</strong>
                    <small>{(major.parents ?? []).length} 个父类 · {children} 个子类</small>
                  </span>
                  <span className="major-arrow">→</span>
                </button>
              );
            })}
            {majors.length === 0 && <div className="loading">无匹配分类</div>}
          </div>
        </aside>

        <section className="panel subject-manage-detail">
          {selectedMajor ? (
            <div className="subject-manage-detail-content" key={selectedMajor.name}>
              <div className="detail-header">
                <div>
                  <span className="eyebrow">当前分类</span>
                  <h3>{selectedMajor.name}</h3>
                </div>
                <span className="detail-count">{selectedParents.length} 个父类</span>
              </div>
              <div className="parent-card-grid">
                {selectedParents.map((parent) => {
                  const parentKey = `${selectedMajor.name}/${parent.name}`;
                  const allChildren = parent.children ?? [];
                  const children = kw.length === 0 || hit(selectedMajor.name) || hit(parent.name)
                    ? allChildren
                    : allChildren.filter(hit);
                  const isCollapsed = collapsedParents.has(parentKey);
                  return (
                    <article className={`subject-parent-card${isCollapsed ? ' collapsed' : ''}`} key={parent.name}>
                      <div className="parent-card-header">
                        <span className="parent-marker" />
                        <strong>{parent.name}</strong>
                        <span className="parent-card-count">{allChildren.length} 子类</span>
                        <button
                          type="button"
                          className="subject-manage-collapse"
                          aria-label={`${isCollapsed ? '展开' : '折叠'}${parent.name}子类`}
                          aria-expanded={!isCollapsed}
                          onClick={() => {
                            setCollapsedParents((current) => {
                              const next = new Set(current);
                              if (next.has(parentKey)) next.delete(parentKey);
                              else next.add(parentKey);
                              return next;
                            });
                          }}
                        >
                          {isCollapsed ? '＋' : '−'}
                        </button>
                      </div>
                      <div className="child-chip-list">
                        <div className="child-chip-list-inner">
                          {children.map((child) => <span className="child-chip" key={child}>{child}</span>)}
                          {children.length === 0 && <span className="empty-chip">暂无匹配子类</span>}
                        </div>
                      </div>
                    </article>
                  );
                })}
                {selectedDirectChildren.length > 0 && (
                  <article className="subject-parent-card direct-children-card">
                    <div className="parent-card-header">
                      <span className="parent-marker" />
                      <strong>直属子类</strong>
                      <span className="parent-card-count">{selectedDirectChildren.length} 项</span>
                    </div>
                    <div className="child-chip-list">
                      <div className="child-chip-list-inner">
                        {selectedDirectChildren.map((child) => <span className="child-chip" key={child}>{child}</span>)}
                      </div>
                    </div>
                  </article>
                )}
              </div>
              {selectedParents.length === 0 && selectedDirectChildren.length === 0 && (
                <div className="empty-state">该大类暂未配置下级分类</div>
              )}
            </div>
          ) : (
            <div className="subject-manage-empty">
              <div className="empty-orbit">◇</div>
              <h3>浏览分类结构</h3>
              <p>从左侧选择一个大类，查看父类与子类的完整关系。</p>
            </div>
          )}
        </section>
      </div>
    </div>
  );
}
