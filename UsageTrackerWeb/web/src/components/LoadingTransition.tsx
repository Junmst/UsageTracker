import { useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react';
import OrbitLoader from './OrbitLoader';

function LoadingOverlay() {
  const overlayRef = useRef<HTMLDivElement>(null);
  const [scale, setScale] = useState(1);

  useLayoutEffect(() => {
    const overlay = overlayRef.current;
    const region = overlay?.parentElement;
    if (!region) return undefined;

    const updateSize = () => {
      const bounds = region.getBoundingClientRect();
      const nextScale = Math.max(0.15, Math.min(1, bounds.width * 0.86 / 720, bounds.height * 0.9 / 720));
      setScale((current) => Math.abs(current - nextScale) < 0.002 ? current : nextScale);
    };

    updateSize();
    const observer = new ResizeObserver(updateSize);
    observer.observe(region);
    return () => observer.disconnect();
  }, []);

  return (
    <div
      ref={overlayRef}
      className="loading-transition-overlay"
      aria-hidden="true"
      style={{ '--loading-orbit-scale': scale } as CSSProperties}
    >
      <OrbitLoader />
    </div>
  );
}

interface Props {
  loading: boolean;
  children: ReactNode;
  className?: string;
}

export function LoadingFallback({ className = '' }: { className?: string }) {
  return (
    <div className={`loading-transition is-loading${className ? ` ${className}` : ''}`}>
      <LoadingOverlay />
    </div>
  );
}

export default function LoadingTransition({ loading, children, className = '' }: Props) {
  return (
    <div className={`loading-transition${className ? ` ${className}` : ''}${loading ? ' is-loading' : ''}`}>
      <div className="loading-transition-content">{children}</div>
      {loading && (
        <LoadingOverlay />
      )}
    </div>
  );
}
