import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [react()],
  server: {
    port: 3000,
    strictPort: true,
    proxy: { '/api': process.env.CREDIT_SCORE_API_TARGET ?? 'http://127.0.0.1:5180' },
  },
})
