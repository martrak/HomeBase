import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import '@fontsource-variable/figtree';
import '@fontsource-variable/fredoka';
import './styles/tokens.css';
import './styles/base.css';
import './styles/buttons.css';
import './styles/layout.css';
import './styles/sheet.css';
import App from './App';
import { EnvBanner } from './components/EnvBanner';

// The service worker shows push notifications (Settings > Account > Notifications).
if ('serviceWorker' in navigator) void navigator.serviceWorker.register('/sw.js').catch(() => {});

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <EnvBanner />
    <App />
  </StrictMode>,
);
