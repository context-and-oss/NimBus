/// <reference types="vitest" />
import { defineConfig, type Plugin } from 'vite';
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

function nonBlockingStylesheet(): Plugin {
  return {
    name: 'nimbus-non-blocking-stylesheet',
    apply: 'build',
    transformIndexHtml(html) {
      // Promote the built app stylesheet to preload + media="print" so the
      // inline boot shell in index.html paints immediately (FCP) without
      // waiting for the full stylesheet. /prefetch.js and main.tsx flip
      // media="all" once loaded (before React mounts) so there is zero FOUC
      // and zero inline JS (keeping strict CSP script-src 'self').
      return html.replace(
        /<link rel="stylesheet" crossorigin href="(\/assets\/[^"]+\.css)">/g,
        '<link rel="preload" as="style" crossorigin href="$1">' +
          '<link rel="stylesheet" crossorigin href="$1" media="print" data-nb-css="1">' +
          '<noscript><link rel="stylesheet" crossorigin href="$1"></noscript>',
      );
    },
  };
}

export default defineConfig({
  plugins: [
    react(),
    tailwindcss(),
    nonBlockingStylesheet(),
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
      // The Entra ID sign-out. With changeOrigin the WebApp names its own address as the
      // return URL, so the callback and /signed-out are served there, not through this server.
      '/MicrosoftIdentity': {
        target: apiTarget,
        secure: false,
        changeOrigin: true,
      },
    },
  },
  build: {
    outDir: 'build/public',
    // Never inline font files as data: URIs into CSS (violates font-src 'self'
    // CSP and bloats the render-blocking stylesheet with unused unicode subsets).
    assetsInlineLimit: (filePath) =>
      /\.(woff2?|ttf|otf|eot)$/i.test(filePath) ? false : 4096,
    // Don't ship source maps in production builds (they were ~351MB of .map
    // files served from wwwroot). Still emitted for an explicit dev build
    // (`vite build --mode development`).
    sourcemap: process.env.NODE_ENV !== 'production',
    rolldownOptions: {
      output: {
        // Explicit priority-ordered groups so Rolldown never hoists React into
        // the lazy `charts` chunk (which previously forced 430 KB of Recharts
        // onto every initial page load via modulepreload).
        codeSplitting: {
          groups: [
            {
              name: 'vendor',
              priority: 30,
              test: /[\\/]node_modules[\\/](react|react-dom|scheduler|react-router|react-router-dom|@remix-run[\\/]router)[\\/]/,
            },
            {
              name: 'api',
              priority: 20,
              test: /[\\/]src[\\/]api-client[\\/]index\.ts$|[\\/]node_modules[\\/]moment[\\/]/,
            },
            {
              name: 'charts',
              priority: 10,
              test: /[\\/]node_modules[\\/](recharts|recharts-scale|d3-[^\\/]+|victory-vendor|decimal\.js-light|es-toolkit)[\\/]/,
            },
          ],
        },
      },
    },
  },
  test: {
    environment: 'jsdom',
  },
});
