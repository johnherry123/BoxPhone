import { defineConfig } from 'vite';

export default defineConfig({
  root: '.',
  publicDir: 'public',
  server: {
    port: 5173,
    proxy: {
      '/api':    { target: 'http://localhost:5000', changeOrigin: true },
      '/hub':    { target: 'http://localhost:5000', ws: true, changeOrigin: true },
      '/ws':     { target: 'http://localhost:5000', ws: true, changeOrigin: true },
      '/health': { target: 'http://localhost:5000', changeOrigin: true }
    }
  },
  build: {
    outDir: 'dist',
    target: 'es2022',
    rollupOptions: {
      input: 'index.html'
    }
  }
});

