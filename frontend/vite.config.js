import vue from '@vitejs/plugin-vue'
import { fileURLToPath } from 'node:url'
import { defineConfig, searchForWorkspaceRoot } from 'vite'

const frontendRoot = fileURLToPath(new URL('.', import.meta.url))
const brandDirectory = fileURLToPath(new URL('../marketing/brand/', import.meta.url))

const proxy = {
  '/api': 'http://localhost:5080',
}

export default defineConfig({
  plugins: [vue()],
  server: { proxy, fs: { allow: [searchForWorkspaceRoot(frontendRoot), brandDirectory] } },
  preview: { proxy },
})
