import { readFileSync } from 'node:fs';
import { defineConfig } from 'vite';

// Local development uses the same paths and methods as the container.
function localProxy() {
  const config = readFileSync(new URL('./nginx.conf', import.meta.url), 'utf8');
  const routes = config.matchAll(/^\s+~\^(GET|POST):(\/api\/\S+\$)\s+http:\/\/[\w-]+:(\d+);$/gm);
  const proxy = {};
  for (const [, method, pattern, port] of routes) {
    proxy['^' + pattern] = {
      target: 'http://localhost:' + port,
      bypass(req) {
        if (req.method !== method) return false;
      },
    };
  }
  return proxy;
}

export default defineConfig(({ command }) => ({
  build: { outDir: 'dist', emptyOutDir: true },
  server: { port: 5173, proxy: command === 'serve' ? localProxy() : {} },
}));
