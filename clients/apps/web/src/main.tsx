// Entry of the Yanki web app: the UI kit, the data layer's registrations, services, router.
import { createRoot } from 'react-dom/client';
import { networkConnectionSource, setFallbackConnectionSource } from './platform/connection.ts';
import { createAppServices } from './platform/services.tsx';
import { appOrigin, browserFetch, browserNetwork } from './platform/webPlatform.ts';
import { App } from './router/App.tsx';
import { createAppRouter } from './router/router.ts';
import { watchChunkFailures } from './shell/chunks.ts';
import { initUi } from './ui/index.ts';
import './styles/index.css';

// Theme and language on <html>, the screen reader live regions: before the first render.
initUi();

// The chat data layer attaches itself through platform/lifecycle.ts when its module exists
// (m3-web-data owns src/data/**): imported for its registrations only. An eager glob is a static
// import, so the module runs before this file's body.
import.meta.glob('./data/attach.ts', { eager: true });
// The file interface's first load (M4): the window's drop guard, the uploads' engine and stop.
import.meta.glob('./files/attach.ts', { eager: true });
// Features that attach the same way (m3-web-nav: the browser tab's title and notifications),
// after the data layer: their gates sit inside its gate.
import.meta.glob('./features/*/attach.ts', { eager: true });

setFallbackConnectionSource(networkConnectionSource(browserNetwork));
watchChunkFailures(window);

const services = createAppServices({ origin: appOrigin(), fetch: browserFetch });
const router = createAppRouter(services);

const container = document.getElementById('root');
if (container === null) throw new Error('index.html has no #root');
createRoot(container).render(<App services={services} router={router} />);
