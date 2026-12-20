// @vitest-environment node
// The build takes the React Compiler from react-compiler.ts, the definition the component tests run
// (compiler-guard.test.tsx, P52 f). This fails when the build's configuration drops it or puts a
// compiler of its own back (inline, with options the tests do not use). Node, not jsdom: the build's
// configuration is a Node module.
import { expect, test } from 'vitest';
import { REACT_COMPILER_PLUGIN } from '../react-compiler.ts';
import buildConfig from '../vite.config.ts';

/** The names of the build's plugins, with Vite's nesting (arrays, promises) taken apart. */
async function pluginNames(option: unknown): Promise<string[]> {
  const value: unknown = await option;
  if (Array.isArray(value)) return (await Promise.all(value.map(pluginNames))).flat();
  if (typeof value === 'object' && value !== null && 'name' in value)
    return [String((value as { name: unknown }).name)];
  return [];
}

test('the build compiles with the definition the tests run, and runs no other Babel pass', async () => {
  const names = await pluginNames(buildConfig.plugins);
  expect(names.filter((name) => name === REACT_COMPILER_PLUGIN)).toHaveLength(1);
  // An inline `babel({ presets: [reactCompilerPreset(...)] })` comes under the plugin's own name.
  expect(names).not.toContain('@rolldown/plugin-babel');
});
