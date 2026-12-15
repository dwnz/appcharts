import { fileURLToPath, URL } from 'node:url'
import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import tailwindcss from '@tailwindcss/vite'

// Builds into the API's wwwroot, which serves it. In dev, /api is proxied to the API.
export default defineConfig({
  plugins: [vue(), tailwindcss()],
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) }
  },
  build: {
    outDir: '../wwwroot',
    emptyOutDir: true
  },
  server: {
    proxy: { '/api': 'http://localhost:5080' }
  }
})
