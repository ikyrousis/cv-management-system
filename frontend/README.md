# Frontend

React SPA built with Vite and tested with Vitest. The root `README.md` documents the full stack.

## Scripts

Run from this directory:

- `npm start`: Vite dev server on `http://localhost:3000` (pinned via `strictPort`). The API must be running on `http://localhost:5293` for the app to load data.
- `npm test`: Vitest in jsdom, executing the `*.test.js` files colocated under `src/`.
- `npm run build`: production bundle into `build/`, which is the folder `Dockerfile` copies into the nginx image.
- `npm run preview`: serve the built bundle locally.

## Layout constraints

`vite.config.js` is configured to accept this tree as it is; do not simplify it by renaming files:

- Sources are `.js` files containing JSX, handled by the React plugin's `include` plus the esbuild JSX loader override.
- Imports are rooted at `src/` (`jsconfig.json` paths), mirrored by the `components`, `services` and `testing` aliases in the config, and also resolved by Vitest through the same file.
- The dev server keeps port 3000 because the compose stack, the README and the allowed origin in `appsettings.Development.json` all assume it.

Tests colocated in `src/` are excluded from the bundle automatically: they are never imported by an entry module.
