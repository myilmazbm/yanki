// Entry of the Yanki web app: services, language, router.
import { createRoot } from 'react-dom/client';
import { detectLocale } from './platform/locale.ts';
import { createAppServices } from './platform/services.tsx';
import { appOrigin, browserFetch, browserNetwork } from './platform/webPlatform.ts';
import { App } from './router/App.tsx';
import { createAppRouter } from './router/router.ts';
import { watchChunkFailures } from './shell/chunks.ts';
import { trackNetwork } from './shell/connection.ts';
import './styles/index.css';

const locale = detectLocale(navigator.languages);
document.documentElement.lang = locale;

const services = createAppServices({ origin: appOrigin(), fetch: browserFetch });
const router = createAppRouter(services);
watchChunkFailures(window);
trackNetwork(browserNetwork);

const container = document.getElementById('root');
if (container === null) throw new Error('index.html has no #root');
createRoot(container).render(<App services={services} locale={locale} router={router} />);
