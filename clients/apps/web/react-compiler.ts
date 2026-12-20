import babel from '@rolldown/plugin-babel';
import { reactCompilerPreset } from '@vitejs/plugin-react';

/**
 * The React Compiler as the production build runs it: its one switch and its options. The build
 * (`vite.config.ts`) and the component tests of every package whose modules the build compiles
 * (this application's `vitest.config.ts` and `packages/hooks/vitest.config.ts`) take the plugin
 * from here, so the tests run the code a user gets. The compiler memoizes what it takes for pure:
 * a component that read changing state through a plain function during render passed its tests
 * without the compiler and showed a stale value in the built application (m5-e2e-calls, P52 f).
 * `test/compiler-guard.test.tsx` and the hooks' `test/compiler-guard.test.tsx` fail when the tests
 * run without it, and the first also when the build's configuration does not take it from here.
 */
export const REACT_COMPILER_OPTIONS = {} as const;

/** The plugin's own name, so the guard can find this plugin in the build's configuration. */
export const REACT_COMPILER_PLUGIN = 'yanki:react-compiler';

export function reactCompiler() {
  return babel({ presets: [reactCompilerPreset(REACT_COMPILER_OPTIONS)] }).then((plugin) =>
    Object.assign(plugin, { name: REACT_COMPILER_PLUGIN }),
  );
}
