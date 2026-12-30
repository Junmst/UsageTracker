import React from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import PageErrorBoundary from './components/PageErrorBoundary';
import { installClientDiagnostics } from './lib/diagnostics';
import './styles.css';

installClientDiagnostics();

createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <PageErrorBoundary page="shell"><App /></PageErrorBoundary>
  </React.StrictMode>
);
