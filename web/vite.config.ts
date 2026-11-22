import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Dev: run the host with --dev (no sign-in, allows this origin), then `npm run dev`.
// Local mode's host listens on 5290 (the Docker instance uses 5300); HOMEBASE_PORT overrides it.
const host = `http://127.0.0.1:${process.env.HOMEBASE_PORT ?? 5290}`;

export default defineConfig({
  plugins: [react()],
  build: {
    outDir: '../src/Homebase.Host/wwwroot',
    emptyOutDir: true,
    chunkSizeWarningLimit: 1200,
  },
  server: {
    port: 5173,
    host: '127.0.0.1',
    // Reached over the tailnet via `tailscale serve --https=5173 http://127.0.0.1:5173`.
    allowedHosts: ['.ts.net'],
    proxy: {
      '/api': { target: host },
    },
  },
});
