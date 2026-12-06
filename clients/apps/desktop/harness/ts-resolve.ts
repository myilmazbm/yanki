// Lets the harness import the web end-to-end flows' own steps (clients/apps/web/e2e/flows: the texts, the chat and
// file steps) under plain Node. The workspace packages those steps reach (`@yanki/i18n`, the web application's message
// catalogs) write their relative imports with `.js` for files that are `.ts` on disk, which a bundler or Playwright's
// loader resolves and Node does not. This hook tries the `.ts` file when a relative `.js` one is missing; nothing else
// is changed. Imported first by every entry of the harness (main.ts, measure.ts).
import { registerHooks } from 'node:module';

registerHooks({
  resolve(specifier, context, nextResolve) {
    try {
      return nextResolve(specifier, context);
    } catch (error) {
      if (!specifier.startsWith('.') || !specifier.endsWith('.js')) throw error;
      return nextResolve(`${specifier.slice(0, -3)}.ts`, context);
    }
  },
});
