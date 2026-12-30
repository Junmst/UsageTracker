import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import { frontendSourceHash } from './verify-frontend.mjs';

export default defineConfig({
  plugins: [react(), {
    name: 'frontend-build-identity',
    generateBundle() {
      this.emitFile({
        type: 'asset',
        fileName: 'frontend-build.json',
        source: JSON.stringify({ sourceHash: frontendSourceHash(), distributionFormatVersion: 2 }),
      });
    },
  }],
  server: {
    port: 5173,
    proxy: {
      '/api': 'http://127.0.0.1:17890',
    },
  },
  build: {
    outDir: '../backend/wwwroot',
    emptyOutDir: true,
  },
});
