import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { DistributionChartRow, DistributionSessionInfo } from '../lib/api';
import { buildSegmentEndIndex, findSegmentRange } from '../lib/timeDistribution';
import {
  formatClock,
  formatDurationShort,
  getChineseWeekday,
  getDayStart,
  parseDateKey,
} from '../lib/format';

// ─── 镜像 TimeDistributionControl 常量 ───
const HEADER_HEIGHT = 36;
const DATE_COLUMN_WIDTH = 142;
const ROW_HEIGHT = 58;
const BOTTOM_PADDING = 10;
const DAY_MINUTES = 1440;
const EDGE_MARGIN_MINUTES = 20;
const TIMELINE_START_MINUTES = -EDGE_MARGIN_MINUTES;
const TIMELINE_END_MINUTES = DAY_MINUTES + EDGE_MARGIN_MINUTES;
const TIMELINE_MINUTES = TIMELINE_END_MINUTES - TIMELINE_START_MINUTES;
const MIN_ZOOM = 0.96;
const DEFAULT_ZOOM = 1.27;
const DEFAULT_START_MINUTES = 150;
const MAX_ZOOM = 15;
// 按设备像素限制离屏缓存，避免高 DPR 时实际内存放大四倍。
const MAX_CACHE_PIXELS = 16_000_000;
const MAX_CACHE_DIMENSION = 16384;
const MIN_BAR_WIDTH = 2;
const BATCHED_BAR_WIDTH = 4;
const SPRITE_MAX_BAR_WIDTH = 256;
// 最多约 17 MB（DPR 2、256×34），避免长期缩放后缓存无限增长。
const MAX_SPRITE_CACHE_ENTRIES = 64;

export interface DistributionTheme {
  panel: string;
  border: string;
  textSecondary: string;
  accent: string;
  accentSoft: string;
  textPrimary: string;
}

interface PreparedSession {
  id: string;
  processName: string;
  windowTitle: string;
  subject: string | null;
}

type RowSegments = { session: PreparedSession; startMin: number; endMin: number }[][];

interface ViewState {
  zoom: number;
  offsetX: number;
  offsetY: number;
}

export type { DistributionMergeMode } from '../lib/timeDistribution';

function getTimeScaleStep(zoom: number): number {
  if (zoom >= 10) return 10;
  if (zoom >= 6) return 15;
  if (zoom >= 4) return 30;
  if (zoom >= 3) return 60;
  if (zoom >= 2.5) return 60;
  if (zoom >= 1.2) return 120;
  return 240;
}

function clamp(value: number, min: number, max: number): number {
  return value < min ? min : value > max ? max : value;
}

function minuteToWorldX(minutes: number, baseWidth: number): number {
  return ((minutes - TIMELINE_START_MINUTES) / TIMELINE_MINUTES) * baseWidth;
}

function worldXToMinutes(worldX: number, baseWidth: number): number {
  return TIMELINE_START_MINUTES + (worldX / baseWidth) * TIMELINE_MINUTES;
}

function roundRect(
  ctx: CanvasRenderingContext2D,
  x: number,
  y: number,
  width: number,
  height: number,
  radius: number
): void {
  ctx.beginPath();
  appendRoundRectPath(ctx, x, y, width, height, radius);
}

function appendRoundRectPath(
  ctx: CanvasRenderingContext2D,
  x: number,
  y: number,
  width: number,
  height: number,
  radius: number
): void {
  const r = Math.min(radius, width / 2, height / 2);
  ctx.moveTo(x + r, y);
  ctx.lineTo(x + width - r, y);
  ctx.quadraticCurveTo(x + width, y, x + width, y + r);
  ctx.lineTo(x + width, y + height - r);
  ctx.quadraticCurveTo(x + width, y + height, x + width - r, y + height);
  ctx.lineTo(x + r, y + height);
  ctx.quadraticCurveTo(x, y + height, x, y + height - r);
  ctx.lineTo(x, y + r);
  ctx.quadraticCurveTo(x, y, x + r, y);
  ctx.closePath();
}

function fillGradientBar(
  ctx: CanvasRenderingContext2D,
  x: number,
  y: number,
  width: number,
  height: number,
  accent: string,
  accentSoft: string
): void {
  const r = Math.min(6, width / 2, height / 2);
  const gradient = ctx.createLinearGradient(x, y, x + width, y + height);
  gradient.addColorStop(0, accent);
  gradient.addColorStop(0.55, accent);
  gradient.addColorStop(1, accentSoft);
  ctx.fillStyle = gradient;
  ctx.globalAlpha = 0.98;
  roundRect(ctx, x, y, width, height, r);
  ctx.fill();
  if (width >= 7) {
    ctx.globalAlpha = 0.42;
    ctx.strokeStyle = accentSoft;
    ctx.lineWidth = 1;
    roundRect(ctx, x + 0.5, y + 0.5, Math.max(1, width - 1), Math.max(1, height - 1), r);
    ctx.stroke();
  }
  ctx.globalAlpha = 1;
}

// 按宽度分桶复用精灵图：极窄分段保持真实圆角，同时不会为每个像素宽度各建一张画布。
function spriteWidthFor(width: number): number {
  if (width <= 4) return Math.max(MIN_BAR_WIDTH, Math.round(width));
  if (width <= 16) return Math.round(width / 2) * 2;
  if (width <= 64) return Math.round(width / 4) * 4;
  return Math.round(width / 8) * 8;
}

function getGradientSprite(
  width: number,
  height: number,
  accent: string,
  accentSoft: string,
  dpr: number,
  spriteCache: Map<string, HTMLCanvasElement>
): HTMLCanvasElement | null {
  const logicalWidth = spriteWidthFor(width);
  const logicalHeight = Math.max(1, Math.round(height));
  const key = `${accent}|${accentSoft}|${dpr.toFixed(2)}|${logicalHeight}|${logicalWidth}`;
  const cached = spriteCache.get(key);
  if (cached) return cached;

  if (spriteCache.size >= MAX_SPRITE_CACHE_ENTRIES) {
    spriteCache.clear();
  }

  const sprite = document.createElement('canvas');
  sprite.width = Math.max(1, Math.round(logicalWidth * dpr));
  sprite.height = Math.max(1, Math.round(logicalHeight * dpr));
  const spriteContext = sprite.getContext('2d');
  if (!spriteContext) return null;

  spriteContext.setTransform(
    sprite.width / logicalWidth,
    0,
    0,
    sprite.height / logicalHeight,
    0,
    0
  );
  fillGradientBar(spriteContext, 0, 0, logicalWidth, logicalHeight, accent, accentSoft);
  spriteCache.set(key, sprite);
  return sprite;
}

function fillBarLod(
  ctx: CanvasRenderingContext2D,
  x: number,
  y: number,
  width: number,
  height: number,
  accent: string,
  accentSoft: string,
  dpr: number,
  spriteCache: Map<string, HTMLCanvasElement>
): void {
  const clampedWidth = Math.max(MIN_BAR_WIDTH, width);

  if (clampedWidth <= SPRITE_MAX_BAR_WIDTH) {
    const sprite = getGradientSprite(clampedWidth, height, accent, accentSoft, dpr, spriteCache);
    if (sprite) {
      ctx.globalAlpha = 1;
      ctx.drawImage(sprite, x, y, clampedWidth, height);
      return;
    }
  }

  fillGradientBar(ctx, x, y, clampedWidth, height, accent, accentSoft);
}

interface Props {
  active?: boolean;
  dates: string[];
  chartRows: DistributionChartRow[];
  sessions: DistributionSessionInfo[];
  height?: number | string;
  theme: DistributionTheme;
}

export default function TimeDistribution({
  active = true,
  dates,
  chartRows,
  sessions,
  height = 560,
  theme,
}: Props) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const viewRef = useRef<ViewState>({ zoom: DEFAULT_ZOOM, offsetX: 0, offsetY: 0 });
  const defaultViewInitializedRef = useRef(false);
  const rafRef = useRef<number | null>(null);
  const draggingRef = useRef(false);
  const pointerRef = useRef({ x: 0, y: 0, offsetX: 0, offsetY: 0, lastX: 0, lastY: 0, lastTime: 0 });
  const inertiaRef = useRef({ x: 0, y: 0, frame: null as number | null });
  const wheelRef = useRef({ deltaX: 0, deltaY: 0, zoomDelta: 0, mouseX: 0, frame: null as number | null });
  const zoomingRef = useRef(false);
  const cacheRef = useRef<{
    canvas: HTMLCanvasElement;
    zoom: number;
    version: number;
    rowsReady: number;
  } | null>(null);
  const spriteCacheRef = useRef<Map<string, HTMLCanvasElement>>(new Map());
  const rebuildTimerRef = useRef<number | null>(null);
  const cacheFrameRef = useRef<number | null>(null);
  const cacheGenerationRef = useRef(0);
  const zoomAnimationRef = useRef<number | null>(null);
  const tooltipElementRef = useRef<HTMLDivElement>(null);

  const [zoomLabel, setZoomLabel] = useState(DEFAULT_ZOOM);
  const zoomLabelRef = useRef(DEFAULT_ZOOM);
  const [dragging, setDragging] = useState(false);
  const [tooltip, setTooltip] = useState<{
    x: number;
    y: number;
    title: string;
    sessionId: string;
    process: string;
    subject: string | null;
    range: string;
    duration: string;
  } | null>(null);

  // 最新日期在最上面：后端返回升序，这里倒序
  const orderedDates = useMemo(() => [...dates].reverse().map(parseDateKey), [dates]);

  useEffect(() => {
    spriteCacheRef.current.clear();
  }, [theme.accent, theme.accentSoft]);

  // Rust returns business-day clipping and merged segments; only map them to canvas coordinates.
  const rowSegments = useMemo<RowSegments>(
    () => {
      const sessionById = new Map(sessions.map((session) => [session.id, session]));
      return [...chartRows].reverse().map((row) => row.segments.flatMap((segment) => {
        const session = sessionById.get(segment.sessionId);
        return session ? [{
          startMin: segment.startMin,
          endMin: segment.endMin,
          session: {
            id: session.id,
            processName: session.processName,
            windowTitle: session.windowTitle,
            subject: session.manualSubject ?? null,
          },
        }] : [];
      }));
    },
    [chartRows, sessions]
  );
  const rowEndIndexes = useMemo(() => rowSegments.map(buildSegmentEndIndex), [rowSegments]);

  const cancelCacheBuild = useCallback(() => {
    cacheGenerationRef.current++;
    if (cacheFrameRef.current !== null) cancelAnimationFrame(cacheFrameRef.current);
    cacheFrameRef.current = null;
  }, []);

  const rowTotals = useMemo(() => [...chartRows].reverse().map((row) => row.seconds * 1000), [chartRows]);

  const getMetrics = useCallback(() => {
    const canvas = canvasRef.current;
    if (!canvas) return null;
    const viewportWidth = Math.max(0, canvas.clientWidth - DATE_COLUMN_WIDTH);
    const viewportHeight = Math.max(0, canvas.clientHeight - HEADER_HEIGHT);
    if (viewportWidth <= 0 || viewportHeight <= 0) return null;
    return {
      canvas,
      viewportWidth,
      viewportHeight,
      baseWidth: viewportWidth,
      worldHeight: orderedDates.length * ROW_HEIGHT + BOTTOM_PADDING,
    };
  }, [orderedDates.length]);

  const clampView = useCallback(
    (view: ViewState): ViewState => {
      const metrics = getMetrics();
      if (!metrics) return view;
      const maxOffsetX = Math.max(0, metrics.baseWidth - metrics.viewportWidth / view.zoom);
      const maxOffsetY = Math.max(0, metrics.worldHeight - metrics.viewportHeight);
      return {
        zoom: clamp(view.zoom, MIN_ZOOM, MAX_ZOOM),
        offsetX: clamp(view.offsetX, 0, maxOffsetX),
        offsetY: clamp(view.offsetY, 0, maxOffsetY),
      };
    },
    [getMetrics]
  );

  const getDefaultView = useCallback((): ViewState => {
    const metrics = getMetrics();
    if (!metrics) return { zoom: DEFAULT_ZOOM, offsetX: 0, offsetY: 0 };
    const maxOffsetX = Math.max(0, metrics.baseWidth - metrics.viewportWidth / DEFAULT_ZOOM);
    const startOffsetX = minuteToWorldX(DEFAULT_START_MINUTES, metrics.baseWidth);
    return {
      zoom: DEFAULT_ZOOM,
      offsetX: clamp(startOffsetX, 0, maxOffsetX),
      offsetY: 0,
    };
  }, [getMetrics]);

  // 世界空间内容绘制到离屏缓存（网格 + 会话条，不含高亮）
  const buildCache = useCallback(() => {
    cancelCacheBuild();
    const generation = cacheGenerationRef.current;
    const metrics = getMetrics();
    if (!metrics) return;
    const view = viewRef.current;
    const deviceDpr = Math.min(window.devicePixelRatio || 1, 2);
    const worldWidth = Math.ceil(metrics.baseWidth * view.zoom);
    const worldHeight = Math.ceil(metrics.worldHeight);
    const dpr = Math.min(deviceDpr, Math.sqrt(MAX_CACHE_PIXELS / (worldWidth * worldHeight)));
    if (dpr < 1 ||
        worldWidth * dpr > MAX_CACHE_DIMENSION || worldHeight * dpr > MAX_CACHE_DIMENSION) {
      cacheRef.current = null;
      return;
    }

    // Never resize the currently displayed cache while its replacement is incomplete.
    const cache = document.createElement('canvas');
    cache.width = Math.round(worldWidth * dpr);
    cache.height = Math.round(worldHeight * dpr);
    const ctx = cache.getContext('2d');
    if (!ctx) return;
    const rowCanvas = document.createElement('canvas');
    rowCanvas.width = cache.width;
    rowCanvas.height = Math.ceil(ROW_HEIGHT * dpr);
    const rowContext = rowCanvas.getContext('2d');
    if (!rowContext) return;

    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    rowContext.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, worldWidth, worldHeight);

    const minuteStep = getTimeScaleStep(view.zoom);

    // 交替行底色先绘制，网格线和会话条保持清晰可见。
    ctx.globalAlpha = 1;
    for (let row = 0; row < orderedDates.length; row++) {
      if (row % 2 === 1) {
        ctx.fillStyle = theme.panel;
        ctx.globalAlpha = 0.22;
        ctx.fillRect(0, row * ROW_HEIGHT, worldWidth, ROW_HEIGHT);
      }
    }

    // 垂直网格线：主刻度更清晰，背景保持轻盈。
    ctx.strokeStyle = theme.border;
    ctx.lineWidth = 1;
    ctx.globalAlpha = 0.62;
    ctx.beginPath();
    for (let minutesOffset = 0; minutesOffset <= DAY_MINUTES; minutesOffset += minuteStep) {
      const x = minuteToWorldX(minutesOffset, metrics.baseWidth) * view.zoom;
      ctx.moveTo(x, 0);
      ctx.lineTo(x, worldHeight);
    }
    ctx.stroke();
    ctx.strokeStyle = theme.accentSoft;
    ctx.globalAlpha = 0.9;
    ctx.beginPath();
    const x = minuteToWorldX(TIMELINE_START_MINUTES, metrics.baseWidth) * view.zoom;
    ctx.moveTo(x, 0);
    ctx.lineTo(x, worldHeight);
    ctx.stroke();

    // 水平网格线，帮助快速横向追踪日期。
    ctx.globalAlpha = 0.48;
    ctx.lineWidth = 0.7;
    ctx.beginPath();
    for (let row = 1; row <= orderedDates.length; row++) {
      const y = row * ROW_HEIGHT;
      ctx.moveTo(0, y);
      ctx.lineTo(worldWidth, y);
    }
    ctx.stroke();
    ctx.globalAlpha = 1;

    // 会话条
    const barHeight = Math.max(8, Math.min(ROW_HEIGHT - 10, 34));
    const scale = (minutes: number) => minuteToWorldX(minutes, metrics.baseWidth) * view.zoom;
    const cacheEntry = { canvas: cache, zoom: view.zoom, version: 1, rowsReady: 0 };
    cacheRef.current = cacheEntry;
    renderRef.current();
    let row = 0;
    let segmentIndex = 0;
    const drawBatch = () => {
      cacheFrameRef.current = null;
      if (generation !== cacheGenerationRef.current) return;
      const deadline = performance.now() + 4;
      let drawn = 0;
      while (row < rowSegments.length) {
        if (segmentIndex === 0) rowContext.clearRect(0, 0, worldWidth, ROW_HEIGHT);
        const barTop = (ROW_HEIGHT - barHeight) / 2;
        let hasBatchedBars = false;
        const flushBatchedBars = () => {
          if (!hasBatchedBars) return;
          rowContext.fillStyle = theme.accent;
          rowContext.globalAlpha = 0.98;
          rowContext.fill();
          rowContext.globalAlpha = 1;
          rowContext.beginPath();
          hasBatchedBars = false;
        };
        rowContext.beginPath();
        while (segmentIndex < rowSegments[row].length) {
          const segment = rowSegments[row][segmentIndex++];
          const x = scale(segment.startMin);
          const width = Math.max(2, scale(segment.endMin) - scale(segment.startMin) - 1);
          if (width <= BATCHED_BAR_WIDTH) {
            if (!hasBatchedBars) rowContext.beginPath();
            appendRoundRectPath(rowContext, x + 0.5, barTop, width, barHeight, 6);
            hasBatchedBars = true;
          } else {
            flushBatchedBars();
            fillBarLod(
              rowContext,
              x + 0.5,
              barTop,
              width,
              barHeight,
              theme.accent,
              theme.accentSoft,
              dpr,
              spriteCacheRef.current
            );
          }
          if (++drawn % 128 === 0 && performance.now() >= deadline) {
            flushBatchedBars();
            cacheFrameRef.current = requestAnimationFrame(drawBatch);
            return;
          }
        }
        flushBatchedBars();
        ctx.drawImage(rowCanvas, 0, row * ROW_HEIGHT, worldWidth, ROW_HEIGHT);
        row++;
        segmentIndex = 0;
        cacheEntry.rowsReady = row;
        if (performance.now() >= deadline) {
          renderRef.current();
          cacheFrameRef.current = requestAnimationFrame(drawBatch);
          return;
        }
      }

    renderRef.current();
    };
    cacheFrameRef.current = requestAnimationFrame(drawBatch);
  }, [cancelCacheBuild, getMetrics, orderedDates.length, rowSegments, theme.accent, theme.accentSoft, theme.border, theme.panel]);

  const scheduleRebuild = useCallback(() => {
    cancelCacheBuild();
    if (rebuildTimerRef.current !== null) {
      window.clearTimeout(rebuildTimerRef.current);
    }
    rebuildTimerRef.current = window.setTimeout(() => {
      rebuildTimerRef.current = null;
      buildCache();
      renderRef.current?.();
    }, 140);
  }, [buildCache, cancelCacheBuild]);

  const render = useCallback(() => {
    const metrics = getMetrics();
    const canvas = metrics?.canvas;
    const ctx = canvas?.getContext('2d');
    if (!metrics || !canvas || !ctx) return;

    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const width = canvas.clientWidth;
    const canvasHeight = canvas.clientHeight;
    const pixelWidth = Math.round(width * dpr);
    const pixelHeight = Math.round(canvasHeight * dpr);
    if (canvas.width !== pixelWidth || canvas.height !== pixelHeight) {
      canvas.width = pixelWidth;
      canvas.height = pixelHeight;
    }

    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, width, canvasHeight);

    const { viewportWidth, viewportHeight, baseWidth } = metrics;
    const view = viewRef.current;

    ctx.fillStyle = theme.panel;
    ctx.fillRect(0, 0, width, canvasHeight);
    ctx.fillStyle = theme.panel;
    ctx.fillRect(0, 0, width, HEADER_HEIGHT);
    ctx.fillStyle = theme.panel;
    ctx.globalAlpha = 0.96;
    ctx.fillRect(0, HEADER_HEIGHT, DATE_COLUMN_WIDTH, viewportHeight);
    ctx.globalAlpha = 1;

    ctx.strokeStyle = theme.border;
    ctx.lineWidth = 1;
    ctx.globalAlpha = 0.9;
    ctx.beginPath();
    ctx.moveTo(DATE_COLUMN_WIDTH - 0.5, 0);
    ctx.lineTo(DATE_COLUMN_WIDTH - 0.5, canvasHeight);
    ctx.moveTo(0, HEADER_HEIGHT - 0.5);
    ctx.lineTo(width, HEADER_HEIGHT - 0.5);
    ctx.stroke();
    ctx.globalAlpha = 1;

    // ── 图表区 ──
    ctx.save();
    ctx.beginPath();
    ctx.rect(DATE_COLUMN_WIDTH, HEADER_HEIGHT, viewportWidth, viewportHeight);
    ctx.clip();
    ctx.translate(DATE_COLUMN_WIDTH, HEADER_HEIGHT);

    const drawUncachedBars = (uncachedStartRow: number) => {
      const barHeight = Math.max(8, Math.min(ROW_HEIGHT - 10, 34));
      const firstRow = Math.max(uncachedStartRow, Math.floor(view.offsetY / ROW_HEIGHT));
      const lastRow = Math.min(
        orderedDates.length - 1,
        Math.ceil((view.offsetY + viewportHeight) / ROW_HEIGHT)
      );
      const startMin = worldXToMinutes(view.offsetX - MIN_BAR_WIDTH / view.zoom, baseWidth);
      const endMin = worldXToMinutes(view.offsetX + viewportWidth / view.zoom, baseWidth);
      for (let row = firstRow; row <= lastRow; row++) {
        const screenY = row * ROW_HEIGHT - view.offsetY;
        const barTop = screenY + (ROW_HEIGHT - barHeight) / 2;
        const segments = rowSegments[row] ?? [];
        const [first, last] = findSegmentRange(segments, rowEndIndexes[row] ?? [], startMin, endMin);
        let hasBatchedBars = false;
        const flushBatchedBars = () => {
          if (!hasBatchedBars) return;
          ctx.fillStyle = theme.accent;
          ctx.globalAlpha = 0.98;
          ctx.fill();
          ctx.globalAlpha = 1;
          ctx.beginPath();
          hasBatchedBars = false;
        };
        ctx.beginPath();
        for (let index = first; index < last; index++) {
          const segment = segments[index];
          const worldX = minuteToWorldX(segment.startMin, baseWidth);
          const screenX = (worldX - view.offsetX) * view.zoom;
          const screenWidth = (minuteToWorldX(segment.endMin, baseWidth) - worldX) * view.zoom;
          if (screenX + screenWidth < 0 || screenX > viewportWidth) continue;
          const barWidth = Math.max(MIN_BAR_WIDTH, screenWidth - 1);
          if (barWidth <= BATCHED_BAR_WIDTH) {
            if (!hasBatchedBars) ctx.beginPath();
            appendRoundRectPath(ctx, screenX + 0.5, barTop, barWidth, barHeight, 6);
            hasBatchedBars = true;
            continue;
          }
          flushBatchedBars();
          fillBarLod(
            ctx,
            screenX + 0.5,
            barTop,
            barWidth,
            barHeight,
            theme.accent,
            theme.accentSoft,
            dpr,
            spriteCacheRef.current
          );
        }
        flushBatchedBars();
      }
    };

    const cache = cacheRef.current;
    const cacheMatchesZoom = cache && Math.abs(cache.zoom - view.zoom) < 0.0001;
    if (cache && cache.canvas.width > 0 && !zoomingRef.current && cacheMatchesZoom) {
      // 只有缓存比例与当前视图一致时才使用离屏缓存，避免缩放结束后的旧缓存重采样虚化。
      // 缓存内部坐标是已经乘过 zoom 的世界坐标，所以 sourceX 必须再乘 zoom
      const cacheDpr = cache.canvas.height / metrics.worldHeight;
      const cacheZoom = cache.zoom;
      const sourceX = view.offsetX * cacheZoom * cacheDpr;
      const sourceY = view.offsetY * cacheDpr;
      const sourceW = viewportWidth * (cacheZoom / view.zoom) * cacheDpr;
      const sourceH = viewportHeight * cacheDpr;
      ctx.drawImage(
        cache.canvas,
        sourceX,
        sourceY,
        sourceW,
        sourceH,
        0,
        0,
        viewportWidth,
        viewportHeight
      );
      if (cache.rowsReady < orderedDates.length) drawUncachedBars(cache.rowsReady);
    } else {
      // 未命中：只画可见行，成本与视口大小成正比
      const minuteStep = getTimeScaleStep(view.zoom);
      ctx.strokeStyle = theme.border;
      ctx.lineWidth = 1;
      ctx.beginPath();
      for (let minutesOffset = 0; minutesOffset <= DAY_MINUTES; minutesOffset += minuteStep) {
        const worldX = minuteToWorldX(minutesOffset, baseWidth);
        const screenX = (worldX - view.offsetX) * view.zoom;
        if (screenX < -1 || screenX > viewportWidth + 1) continue;
        ctx.moveTo(screenX, 0);
        ctx.lineTo(screenX, viewportHeight);
      }
      ctx.stroke();
      ctx.strokeStyle = theme.accentSoft;
      ctx.globalAlpha = 0.9;
      ctx.beginPath();
      const worldX = minuteToWorldX(TIMELINE_START_MINUTES, baseWidth);
      const screenX = (worldX - view.offsetX) * view.zoom;
      if (screenX >= -1 && screenX <= viewportWidth + 1) {
        ctx.moveTo(screenX, 0);
        ctx.lineTo(screenX, viewportHeight);
      }
      ctx.stroke();

      ctx.save();
      ctx.globalAlpha = 0.4;
      ctx.lineWidth = 0.5;
      ctx.beginPath();
      for (let row = 1; row <= orderedDates.length; row++) {
        const screenY = row * ROW_HEIGHT - view.offsetY;
        if (screenY < -1 || screenY > viewportHeight + 1) continue;
        ctx.moveTo(0, screenY);
        ctx.lineTo(viewportWidth, screenY);
      }
      ctx.stroke();
      ctx.restore();

      drawUncachedBars(0);
    }

    ctx.restore();

    // ── 表头 ──
    ctx.save();
    ctx.beginPath();
    ctx.rect(DATE_COLUMN_WIDTH, 0, viewportWidth, HEADER_HEIGHT);
    ctx.clip();
    ctx.translate(DATE_COLUMN_WIDTH, 0);
    const minuteStep = getTimeScaleStep(view.zoom);
    ctx.strokeStyle = theme.border;
    ctx.lineWidth = 1;
    ctx.beginPath();
    for (let minutesOffset = 0; minutesOffset <= DAY_MINUTES; minutesOffset += minuteStep) {
      const worldX = minuteToWorldX(minutesOffset, baseWidth);
      const screenX = (worldX - view.offsetX) * view.zoom;
      if (screenX < -1 || screenX > viewportWidth + 1) continue;
      ctx.moveTo(screenX, HEADER_HEIGHT - 6);
      ctx.lineTo(screenX, HEADER_HEIGHT);
    }
    ctx.stroke();
    ctx.strokeStyle = theme.accentSoft;
    ctx.globalAlpha = 0.9;
    ctx.beginPath();
    const boundaryWorldX = minuteToWorldX(TIMELINE_START_MINUTES, baseWidth);
    const boundaryScreenX = (boundaryWorldX - view.offsetX) * view.zoom;
    if (boundaryScreenX >= -1 && boundaryScreenX <= viewportWidth + 1) {
      ctx.moveTo(boundaryScreenX, 0);
      ctx.lineTo(boundaryScreenX, HEADER_HEIGHT);
    }
    ctx.stroke();
    ctx.globalAlpha = 1;
    ctx.fillStyle = theme.textSecondary;
    ctx.font = '11px "PingFang SC", "HarmonyOS Sans SC", "Microsoft YaHei", system-ui, sans-serif';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'top';
    const rangeStart = getDayStart(new Date()).getTime();
    for (let minutesOffset = 0; minutesOffset <= DAY_MINUTES; minutesOffset += minuteStep) {
      const worldX = minuteToWorldX(minutesOffset, baseWidth);
      const screenX = (worldX - view.offsetX) * view.zoom;
      if (screenX < -80 || screenX > viewportWidth + 80) continue;
      const time = new Date(rangeStart + minutesOffset * 60000);
      const text =
        minuteStep >= 60
          ? `${time.getHours().toString().padStart(2, '0')}:00`
          : formatClock(time);
      ctx.fillText(text, screenX, 8);
    }
    ctx.restore();

    // ── 日期列 ──
    ctx.save();
    ctx.beginPath();
    ctx.rect(0, HEADER_HEIGHT, DATE_COLUMN_WIDTH, viewportHeight);
    ctx.clip();
    ctx.translate(0, HEADER_HEIGHT);
    ctx.textAlign = 'left';
    ctx.textBaseline = 'top';
    const firstRow = Math.max(0, Math.floor(view.offsetY / ROW_HEIGHT) - 1);
    const lastRow = Math.min(
      orderedDates.length - 1,
      Math.ceil((view.offsetY + viewportHeight) / ROW_HEIGHT) + 1
    );
    for (let row = firstRow; row <= lastRow; row++) {
      const screenY = row * ROW_HEIGHT - view.offsetY;
      const date = orderedDates[row];
      const dateText = `${date.getMonth() + 1}月${date.getDate()}日`;
      const weekday = getChineseWeekday(date);
      ctx.fillStyle = theme.textPrimary;
      ctx.font = '600 13px "PingFang SC", "HarmonyOS Sans SC", "Microsoft YaHei", system-ui, sans-serif';
      ctx.globalAlpha = 0.96;
      ctx.fillText(dateText, 12, screenY + 8);
      ctx.fillStyle = theme.textSecondary;
      ctx.font = '11px "PingFang SC", "HarmonyOS Sans SC", "Microsoft YaHei", system-ui, sans-serif';
      ctx.globalAlpha = 0.78;
      ctx.fillText(weekday, 12, screenY + 27);
      ctx.fillStyle = theme.accent;
      ctx.font = '600 10px "PingFang SC", "HarmonyOS Sans SC", "Microsoft YaHei", system-ui, sans-serif';
      ctx.globalAlpha = 0.92;
      ctx.fillText(formatDurationShort(rowTotals[row] / 1000), 82, screenY + 27);
    }
    ctx.globalAlpha = 1;
    ctx.restore();

  }, [
    getMetrics,
    orderedDates,
    rowSegments,
    rowEndIndexes,
    rowTotals,
    theme.accent,
    theme.accentSoft,
    theme.border,
    theme.panel,
    theme.textPrimary,
    theme.textSecondary,
  ]);

  const renderRef = useRef(render);
  renderRef.current = render;

  const scheduleRender = useCallback(() => {
    if (!active || rafRef.current !== null) return;
    rafRef.current = requestAnimationFrame(() => {
      rafRef.current = null;
      renderRef.current();
    });
  }, [active]);

  useEffect(() => {
    if (!active) return;
    scheduleRender();
  }, [active, scheduleRender, rowSegments, orderedDates, theme]);

  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const observer = new ResizeObserver(() => {
      if (!active) return;
      if (!defaultViewInitializedRef.current && canvas.clientWidth > DATE_COLUMN_WIDTH) {
        viewRef.current = getDefaultView();
        zoomLabelRef.current = DEFAULT_ZOOM;
        setZoomLabel(DEFAULT_ZOOM);
        defaultViewInitializedRef.current = true;
      }
      cacheRef.current = null;
      cancelCacheBuild();
      scheduleRender();
      scheduleRebuild();
    });
    observer.observe(canvas);
    return () => observer.disconnect();
  }, [active, cancelCacheBuild, getDefaultView, scheduleRender, scheduleRebuild]);

  useEffect(() => {
    if (!active) return;
    cacheRef.current = null;
    scheduleRender();
    scheduleRebuild();
    return cancelCacheBuild;
  }, [
    active,
    cancelCacheBuild,
    rowSegments,
    scheduleRender,
    scheduleRebuild,
    theme.accent,
    theme.accentSoft,
    theme.border,
    theme.panel,
  ]);

  useEffect(() => {
    if (active) return;
    cancelCacheBuild();
    if (rafRef.current !== null) {
      cancelAnimationFrame(rafRef.current);
      rafRef.current = null;
    }
    if (rebuildTimerRef.current !== null) {
      window.clearTimeout(rebuildTimerRef.current);
      rebuildTimerRef.current = null;
    }
    if (wheelRef.current.frame !== null) {
      cancelAnimationFrame(wheelRef.current.frame);
      wheelRef.current.frame = null;
      wheelRef.current.deltaX = 0;
      wheelRef.current.deltaY = 0;
      wheelRef.current.zoomDelta = 0;
      zoomingRef.current = false;
    }
    if (inertiaRef.current.frame !== null) {
      cancelAnimationFrame(inertiaRef.current.frame);
      inertiaRef.current.frame = null;
    }
    inertiaRef.current.x = 0;
    inertiaRef.current.y = 0;
  }, [active, cancelCacheBuild]);

  useEffect(
    () => () => {
      if (rafRef.current !== null) cancelAnimationFrame(rafRef.current);
      if (rebuildTimerRef.current !== null) window.clearTimeout(rebuildTimerRef.current);
      if (wheelRef.current.frame !== null) cancelAnimationFrame(wheelRef.current.frame);
      if (zoomAnimationRef.current !== null) cancelAnimationFrame(zoomAnimationRef.current);
      cancelCacheBuild();
      if (inertiaRef.current.frame !== null) cancelAnimationFrame(inertiaRef.current.frame);
    },
    []
  );

  const hitTest = useCallback(
    (mouseX: number, mouseY: number) => {
      const metrics = getMetrics();
      if (!metrics) return null;
      const view = viewRef.current;
      const row = Math.floor((mouseY - HEADER_HEIGHT + view.offsetY) / ROW_HEIGHT);
      if (row < 0 || row >= rowSegments.length) return null;
      const worldX = view.offsetX + (mouseX - DATE_COLUMN_WIDTH) / view.zoom;
      const targetMinutes = worldXToMinutes(worldX, metrics.baseWidth);
      const segments = rowSegments[row];
      const [first, last] = findSegmentRange(segments, rowEndIndexes[row], targetMinutes, targetMinutes);
      for (let index = first; index < last; index++) {
        const segment = segments[index];
        if (targetMinutes >= segment.startMin && targetMinutes <= segment.endMin) {
          return { row, segment };
        }
      }
      return null;
    },
    [getMetrics, rowSegments, rowEndIndexes]
  );

  const stopInertia = () => {
    if (inertiaRef.current.frame !== null) {
      cancelAnimationFrame(inertiaRef.current.frame);
      inertiaRef.current.frame = null;
    }
    inertiaRef.current.x = 0;
    inertiaRef.current.y = 0;
  };

  const handlePointerDown = (event: React.PointerEvent<HTMLCanvasElement>) => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    stopInertia();
    canvas.setPointerCapture(event.pointerId);
    const rect = canvas.getBoundingClientRect();
    const x = event.clientX - rect.left;
    const y = event.clientY - rect.top;
    draggingRef.current = true;
    setDragging(true);
    pointerRef.current = {
      x,
      y,
      offsetX: viewRef.current.offsetX,
      offsetY: viewRef.current.offsetY,
      lastX: x,
      lastY: y,
      lastTime: performance.now(),
    };
  };

  const handlePointerMove = (event: React.PointerEvent<HTMLCanvasElement>) => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const rect = canvas.getBoundingClientRect();
    const mouseX = event.clientX - rect.left;
    const mouseY = event.clientY - rect.top;

    if (draggingRef.current) {
      const dx = mouseX - pointerRef.current.x;
      const dy = mouseY - pointerRef.current.y;
      const now = performance.now();
      const elapsed = Math.max(8, now - pointerRef.current.lastTime);
      const velocityScale = Math.min(2.2, 16 / elapsed);
      inertiaRef.current.x = (-((mouseX - pointerRef.current.lastX) / viewRef.current.zoom) * velocityScale);
      inertiaRef.current.y = (-(mouseY - pointerRef.current.lastY) * velocityScale);
      pointerRef.current.lastX = mouseX;
      pointerRef.current.lastY = mouseY;
      pointerRef.current.lastTime = now;
      viewRef.current = clampView({
        zoom: viewRef.current.zoom,
        offsetX: pointerRef.current.offsetX - dx / viewRef.current.zoom,
        offsetY: pointerRef.current.offsetY - dy,
      });
      scheduleRender();
      return;
    }

    if (mouseX < DATE_COLUMN_WIDTH || mouseY < HEADER_HEIGHT) {
      setTooltip(null);
      return;
    }

    const hit = hitTest(mouseX, mouseY);
    if (!hit) {
      setTooltip(null);
      return;
    }
    const start = new Date(
      getDayStart(orderedDates[hit.row]).getTime() + hit.segment.startMin * 60000
    );
    const end = new Date(
      getDayStart(orderedDates[hit.row]).getTime() + hit.segment.endMin * 60000
    );
    const title = hit.segment.session.windowTitle || hit.segment.session.processName;
    const range = `${formatClock(start)} – ${formatClock(end)}`;
    const subject = hit.segment.session.subject;
    if (tooltipElementRef.current) {
      tooltipElementRef.current.style.left = `${Math.min(mouseX + 14, 620)}px`;
      tooltipElementRef.current.style.top = `${mouseY + 16}px`;
    }
    setTooltip((previous) => {
      if (previous?.sessionId === hit.segment.session.id && previous.title === title &&
          previous.process === hit.segment.session.processName && previous.subject === subject &&
          previous.range === range) return previous;
      return {
        x: mouseX,
        y: mouseY,
        sessionId: hit.segment.session.id,
        title,
        process: hit.segment.session.processName,
        subject,
        range,
        duration: formatDurationShort((hit.segment.endMin - hit.segment.startMin) * 60),
      };
    });
  };

  const endDrag = (event: React.PointerEvent<HTMLCanvasElement>) => {
    if (!draggingRef.current) return;
    draggingRef.current = false;
    setDragging(false);
    canvasRef.current?.releasePointerCapture(event.pointerId);

    const rect = canvasRef.current?.getBoundingClientRect();
    const mouseX = rect ? event.clientX - rect.left : pointerRef.current.lastX;
    const mouseY = rect ? event.clientY - rect.top : pointerRef.current.lastY;
    const moved = Math.hypot(mouseX - pointerRef.current.x, mouseY - pointerRef.current.y) > 4;
    if (!moved && Math.abs(inertiaRef.current.x) < 0.02 && Math.abs(inertiaRef.current.y) < 0.02) {
      return;
    }

    if (Math.abs(inertiaRef.current.x) < 0.02 && Math.abs(inertiaRef.current.y) < 0.02) return;
    const animateInertia = () => {
      const inertia = inertiaRef.current;
      const friction = 0.9;
      inertia.x *= friction;
      inertia.y *= friction;
      if (Math.abs(inertia.x) < 0.02 && Math.abs(inertia.y) < 0.02) {
        stopInertia();
        return;
      }
      viewRef.current = clampView({
        zoom: viewRef.current.zoom,
        offsetX: viewRef.current.offsetX + inertia.x,
        offsetY: viewRef.current.offsetY + inertia.y,
      });
      scheduleRender();
      inertia.frame = requestAnimationFrame(animateInertia);
    };
    inertiaRef.current.frame = requestAnimationFrame(animateInertia);
  };

  const handleWheel = useCallback(
    (event: WheelEvent) => {
      const canvas = canvasRef.current;
      if (!canvas) return;
      event.preventDefault();
      const rect = canvas.getBoundingClientRect();
      const wheel = wheelRef.current;
      const metrics = getMetrics();
      wheel.mouseX = clamp(
        event.clientX - rect.left - DATE_COLUMN_WIDTH,
        0,
        metrics?.viewportWidth ?? 0
      );

      // Do not let a previous drag's inertia compete with the wheel gesture.
      if (inertiaRef.current.frame !== null) {
        cancelAnimationFrame(inertiaRef.current.frame);
        inertiaRef.current.frame = null;
      }
      inertiaRef.current.x = 0;
      inertiaRef.current.y = 0;

      const wheelScale = 0.26;
      if (event.ctrlKey || event.metaKey) {
        zoomingRef.current = true;
        wheel.zoomDelta += event.deltaY * wheelScale;
      } else if (event.shiftKey) {
        // 浏览器通常把 Shift+滚轮转换为 deltaY，显式映射到横向偏移。
        wheel.deltaX += (event.deltaX || event.deltaY) * wheelScale;
      } else if (Math.abs(event.deltaX) > Math.abs(event.deltaY)) {
        wheel.deltaX += event.deltaX * wheelScale;
      } else {
        wheel.deltaY += event.deltaY * wheelScale;
      }

      if (wheel.frame !== null) return;
      const animate = () => {
        wheel.frame = requestAnimationFrame(animate);
        const current = viewRef.current;
        const smoothing = 0.27;
        // Consume the tail in one step; discarding tiny residuals made some
        // high-resolution trackpad / modified-wheel gestures appear ignored.
        const consume = (delta: number) => Math.abs(delta) < 0.08 ? delta : delta * smoothing;
        const pendingX = consume(wheel.deltaX);
        const pendingY = consume(wheel.deltaY);
        const pendingZoom = consume(wheel.zoomDelta);
        wheel.deltaX -= pendingX;
        wheel.deltaY -= pendingY;
        wheel.zoomDelta -= pendingZoom;

        const hasMovement = Math.abs(wheel.deltaX) > 0.005 ||
          Math.abs(wheel.deltaY) > 0.005 || Math.abs(wheel.zoomDelta) > 0.005 ||
          Math.abs(pendingX) > 0 || Math.abs(pendingY) > 0 || Math.abs(pendingZoom) > 0;
        if (!hasMovement) {
          cancelAnimationFrame(wheel.frame);
          wheel.frame = null;
          wheel.deltaX = 0;
          wheel.deltaY = 0;
          wheel.zoomDelta = 0;
          if (zoomingRef.current) {
            zoomingRef.current = false;
            scheduleRebuild();
            scheduleRender();
          }
          return;
        }

        const nextZoom = pendingZoom === 0
          ? current.zoom
          : clamp(current.zoom * Math.pow(1.0018, -pendingZoom), MIN_ZOOM, MAX_ZOOM);
        const zoomRatio = nextZoom / current.zoom;
        const worldXBefore = current.offsetX + wheel.mouseX / current.zoom;
        viewRef.current = clampView({
          zoom: nextZoom,
          offsetX: pendingZoom === 0 ? current.offsetX + pendingX : worldXBefore - wheel.mouseX / nextZoom + pendingX,
          offsetY: current.offsetY + pendingY,
        });
        if (Math.abs(nextZoom - zoomLabelRef.current) >= 0.01) {
          zoomLabelRef.current = nextZoom;
          setZoomLabel(nextZoom);
        }
        scheduleRender();
        if (Math.abs(zoomRatio - 1) > 0.0001) scheduleRebuild();
      };
      wheel.frame = requestAnimationFrame(animate);
    },
    [clampView, getMetrics, scheduleRender, scheduleRebuild]
  );

  // React 的 onWheel 是被动监听，preventDefault 无效，这里手动挂非被动监听
  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    canvas.addEventListener('wheel', handleWheel, { passive: false });
    return () => canvas.removeEventListener('wheel', handleWheel);
  }, [handleWheel]);

  const animateViewTo = (target: ViewState) => {
    if (zoomAnimationRef.current !== null) cancelAnimationFrame(zoomAnimationRef.current);
    const start = { ...viewRef.current };
    const startedAt = performance.now();
    const duration = 360;
    const ease = (value: number) => 1 - Math.pow(1 - value, 3);
    const step = (now: number) => {
      const progress = Math.min(1, (now - startedAt) / duration);
      const eased = ease(progress);
      viewRef.current = clampView({
        zoom: start.zoom + (target.zoom - start.zoom) * eased,
        offsetX: start.offsetX + (target.offsetX - start.offsetX) * eased,
        offsetY: start.offsetY + (target.offsetY - start.offsetY) * eased,
      });
      const currentZoom = viewRef.current.zoom;
      zoomLabelRef.current = currentZoom;
      setZoomLabel(currentZoom);
      scheduleRender();
      if (progress < 1) {
        zoomAnimationRef.current = requestAnimationFrame(step);
      } else {
        zoomAnimationRef.current = null;
        scheduleRebuild();
      }
    };
    zoomAnimationRef.current = requestAnimationFrame(step);
  };

  const applyZoom = (factor: number) => {
    animateViewTo(clampView({ ...viewRef.current, zoom: viewRef.current.zoom * factor }));
  };

  const resetView = () => {
    animateViewTo(getDefaultView());
  };

  return (
    <div className="distribution-panel panel">
      <div className="distribution-toolbar">
        <button className="toolbar-button" onClick={() => applyZoom(1 / 1.3)}>
          缩小
        </button>
        <button className="toolbar-button" onClick={() => applyZoom(1.3)}>
          放大
        </button>
        <button className="toolbar-button" onClick={resetView}>
          重置
        </button>
        <span className="toolbar-hint">
          {zoomLabel.toFixed(2)}× · 滚轮上下移动 · Ctrl+滚轮缩放 · Shift+滚轮水平移动
        </span>
      </div>
      <div className="distribution-viewport" style={{ height }}>
        <canvas
          ref={canvasRef}
          className={`distribution-canvas${dragging ? ' dragging' : ''}`}
          style={{ height: '100%' }}
          onPointerDown={handlePointerDown}
          onPointerMove={handlePointerMove}
          onPointerUp={endDrag}
          onPointerCancel={endDrag}
          onPointerLeave={() => setTooltip(null)}
        />
        {tooltip && (
          <div
            ref={tooltipElementRef}
            className="tooltip"
            style={{ left: Math.min(tooltip.x + 14, 620), top: tooltip.y + 16 }}
          >
            <div className="title">{tooltip.title}</div>
            <div className="meta">
              <div>{tooltip.process}</div>
              {tooltip.subject && <div>分类：{tooltip.subject}</div>}
              <div>
                {tooltip.range} · {tooltip.duration}
              </div>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}
