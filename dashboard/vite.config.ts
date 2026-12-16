import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    port: 5141,
    strictPort: true,
    proxy: { '/api': 'http://localhost:5140' },
  },
  // The gateway serves the built dashboard, so there is one thing to deploy.
  build: { outDir: '../src/LlmMeter.Gateway/wwwroot', emptyOutDir: true },
})
