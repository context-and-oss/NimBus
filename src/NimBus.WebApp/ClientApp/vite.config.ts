/// <reference types="vitest" />
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import { compression } from 'vite-plugin-compression2';
import path from 'path';
import fs from 'fs';

// Check if HTTPS certificates exist
const certPath = './devcert.crt';
const keyPath = './devcert.key';
const httpsConfig =
  fs.existsSync(certPath) && fs.existsSync(keyPath)
    ? { cert: fs.readFileSync(certPath), key: fs.readFileSync(keyPath) }
    : undefined;

// When running under Aspire, use the injected service URL; otherwise fall back to the default
const apiTarget =
  process.env.services__webapp__https__0 ||
  process.env.services__webapp__http__0 ||
  'https://localhost:18443';

export default defineConfig({
  plugins: [
    react(),
    tailwindcss(),
    // Emit `.br` + `.gz` siblings for every text asset (js/css/html/svg/json)
    // over 1 KB. The PrecompressedStaticFileMiddleware in Startup.cs serves
    // the precompressed file when the client's Accept-Encoding allows it;
    // otherwise it falls back to dynamic response compression. Skipped under
    // `vite dev`; runs on `build`. (vite-plugin-compression2 rather than
    // DIS's vite-plugin-compression: under Vite 8/rolldown the latter's
    // two-instance setup emits no .gz because its module-level mtime cache
    // makes the second instance skip every file.)
    compression({ algorithms: ['brotliCompress', 'gzip'], threshold: 1024 }),
  ],
  resolve: {
    alias: {
      'api-client': path.resolve(import.meta.dirname, './src/api-client'),
      components: path.resolve(import.meta.dirname, './src/components'),
      pages: path.resolve(import.meta.dirname, './src/pages'),
      hooks: path.resolve(import.meta.dirname, './src/hooks'),
      functions: path.resolve(import.meta.dirname, './src/functions'),
      lib: path.resolve(import.meta.dirname, './src/lib'),
      models: path.resolve(import.meta.dirname, './src/models'),
    },
  },
  server: {
    port: 3001,
    https: httpsConfig,
    proxy: {
      '/api': {
        target: apiTarget,
        secure: false,
        changeOrigin: true,
      },
      '/hubs': {
        target: apiTarget,
        secure: false,
        changeOrigin: true,
        ws: true,
      },
      '/login': {
        target: apiTarget,
        secure: false,
        changeOrigin: true,
      },
      '/logout': {
        target: apiTarget,
        secure: false,
        changeOrigin: true,
      },
    },
  },
  build: {
    outDir: 'build/public',
    // Don't ship source maps in production builds (they were ~351MB of .map
    // files served from wwwroot). Still emitted for an explicit dev build
    // (`vite build --mode development`).
    sourcemap: process.env.NODE_ENV !== 'production',
    rollupOptions: {
      output: {
        manualChunks(id) {
          if (/node_modules[\\/](react|react-dom|react-router-dom)[\\/]/.test(id)) {
            return 'vendor';
          }
          // The NSwag-generated api-client (and moment, which only it pulls in)
          // is dynamic-imported from the entry chain; pin its chunk name and
          // composition so it stays cache-stable across deploys.
          if (/[\\/]src[\\/]api-client[\\/]/.test(id) || /node_modules[\\/]moment[\\/]/.test(id)) {
            return 'api';
          }
          // Keep page-specific heavy libs out of the eager vendor/main chunk so
          // they only load with the route that uses them (Failed / Metrics).
          if (/node_modules[\\/]recharts[\\/]/.test(id)) {
            return 'charts';
          }
        },
      },
    },
  },
  test: {
    environment: 'jsdom',
  },
});
