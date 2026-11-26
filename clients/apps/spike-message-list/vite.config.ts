import { defineConfig } from 'vite';

// Production build only matters for `measure`; `dev` is for looking at the page by hand.
// JSX is compiled by Vite's built-in transform (automatic runtime, from tsconfig "jsx").
export default defineConfig({
  build: { target: 'es2022', sourcemap: true },
});
