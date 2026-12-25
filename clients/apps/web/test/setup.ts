// Runs before every test file (vitest.config.ts).
//
// A sentence the application also announces stands in the page twice from 50 ms after it was said
// (`src/ui/announcer.ts` fills its live region then): a text query made in time finds one element,
// a late one "multiple elements". A text query means what the person sees, so it passes over the
// regions. A test of what is announced reads the region itself (`[data-announcer="polite"]`).
import { configure } from '@testing-library/react';

configure({ defaultIgnore: 'script, style, [data-announcer]' });
