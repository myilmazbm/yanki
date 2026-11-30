// Entry of the Yanki web app.
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import './styles/index.css';

const container = document.getElementById('root');
if (container === null) throw new Error('index.html has no #root');
createRoot(container).render(<StrictMode />);
