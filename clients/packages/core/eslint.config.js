import { yankiConfig } from '@yanki/config/eslint';

export default yankiConfig({
  tsconfigRootDir: import.meta.dirname,
  platformAgnostic: true,
  node: true,
  // Generated from api/openapi/yanki.v1.json by `pnpm gen`.
  extraIgnores: ['src/auth/gen/**'],
});
