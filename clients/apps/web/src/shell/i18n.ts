import type { Catalog } from '../platform/i18n.tsx';
import { en } from './i18n.en.ts';
import { tr } from './i18n.tr.ts';
import type { ShellMessages } from './i18n.tr.ts';

export const shellMessages: Catalog<ShellMessages> = { tr, en };
