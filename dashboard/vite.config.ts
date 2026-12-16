import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig, loadEnv } from 'vite'

export default defineConfig(({ mode }) => {
  // From the shell or from .env in the repository root.
  const { DASHBOARD_PORT = '5141', GATEWAY_PORT = '5140' } = loadEnv(mode, '..', ['DASHBOARD_PORT', 'GATEWAY_PORT'])
  return {
    plugins: [react(), tailwindcss()],
    server: {
      port: Number(DASHBOARD_PORT),
      strictPort: true,
      proxy: { '/api': `http://localhost:${GATEWAY_PORT}` },
    },
    // The gateway serves the built dashboard, so there is one thing to deploy.
    build: { outDir: '../src/LlmMeter.Gateway/wwwroot', emptyOutDir: true },
  }
})
