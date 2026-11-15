import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Dev: run the host with --dev (no sign-in, allows this origin), then `npm run dev`.
const host = 'http://127.0.0.1:5280';

export default defineConfig({
  plugins: [react()],
  build: {
    outDir: '../src/Homebase.Host/wwwroot',
    emptyOutDir: true,
    chunkSizeWarningLimit: 1200,
  },
  server: {
    port: 5173,
    proxy: {
      '/api': { target: host },
      '/ws': { target: host.replace('http', 'ws'), ws: true },
    },
  },
});
