import { yankiConfig } from '@yanki/config/eslint';

export default yankiConfig({
  tsconfigRootDir: import.meta.dirname,
  react: 'web',
  featureBoundaries: 'src/features',
});
