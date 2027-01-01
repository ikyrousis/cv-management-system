import path from 'node:path';
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Constraints a contributor needs before editing this file:
// - Sources are .js files containing JSX (the project keeps its original file names, so the
//   build must accept them), which needs both the React plugin and the esbuild JSX loader
//   override: Vite's esbuild step does not parse JSX in .js files by default.
// - src/ imports are rooted at src/ (the explicit `paths` in jsconfig.json), so Vite needs
//   matching aliases.
// - frontend/Dockerfile copies the build output from /app/build, so outDir stays "build"
//   instead of Vite's default "dist".
// - The documented development URL is http://localhost:3000, so the dev server keeps that port.
// - Tests run on Vitest 5, which isolates the jsdom window's localStorage from Node's own
//   webstorage global (Node 26 defines one that shadows jsdom's), so no worker flag is needed.
export default defineConfig({
  plugins: [react({ include: /\.(js|jsx)$/ })],
  esbuild: {
    loader: 'jsx',
    include: /src\/.*\.js$/,
    exclude: [],
  },
  optimizeDeps: {
    esbuildOptions: {
      loader: {
        '.js': 'jsx',
      },
    },
  },
  resolve: {
    alias: {
      components: path.resolve(__dirname, 'src/components'),
      services: path.resolve(__dirname, 'src/services'),
      testing: path.resolve(__dirname, 'src/testing'),
    },
  },
  build: {
    outDir: 'build',
  },
  server: {
    port: 3000,
    strictPort: true,
    // Development mirror of the compose nginx rule: the app calls relative /api paths and
    // the dev server forwards them to the API's published host port, so one code path
    // (baseURL '/api') works in dev and in the deployed stack alike.
    proxy: {
      '/api': 'http://localhost:5293',
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: './src/setupTests.js',
  },
});