import path from 'node:path';
import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Constraints a contributor needs before editing this file:
// - Sources are .js files containing JSX (the project keeps its original file names, so the
//   build must accept them), which needs both the React plugin and the esbuild JSX loader
//   override: Vite's esbuild step does not parse JSX in .js files by default.
// - src/ imports are rooted at src/ (jsconfig.json baseUrl), so Vite needs matching aliases.
// - frontend/Dockerfile copies the build output from /app/build, so outDir stays "build"
//   instead of Vite's default "dist".
// - The documented development URL is http://localhost:3000, so the dev server keeps that port.
// - Node 26 defines its own localStorage global, which is undefined without
//   --localstorage-file and shadows the one jsdom provides. The test workers therefore run
//   with Node's web storage disabled. Remove the flag once Vitest handles this itself.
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
    },
  },
  build: {
    outDir: 'build',
  },
  server: {
    port: 3000,
    strictPort: true,
  },
  test: {
    environment: 'jsdom',
    setupFiles: './src/setupTests.js',
    execArgv: ['--no-experimental-webstorage'],
  },
});