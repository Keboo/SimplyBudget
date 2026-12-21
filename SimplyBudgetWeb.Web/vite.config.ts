import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import vuetify from 'vite-plugin-vuetify'
import path from 'path'

// Get backend URL from Aspire service discovery or fallback
// Aspire sets environment variables in the format: services__{service-name}__{protocol}__{index}
// For a service named "SimplyBudgetWeb-backend", it would be services__SimplyBudgetWeb-backend__https__0 or services__SimplyBudgetWeb-backend__http__0
// On Linux, Aspire may use REACTAPP_BACKEND_HTTP format instead
// Prefer HTTP to avoid dev-certificate trust issues (especially in CI environments)
// BACKEND_URL is set in production builds via CI/CD (from Terraform outputs)
const backendUrl = process.env.BACKEND_URL
  || process.env['services__SimplyBudgetWeb-backend__http__0'] 
  || process.env['services__SimplyBudgetWeb-backend__https__0'] 
  || process.env.REACTAPP_BACKEND_HTTP
  || process.env.REACTAPP_BACKEND_HTTPS  
  || process.env.services__backend__http__0 
  || process.env.services__backend__https__0 
  || 'https://localhost:5001'

// https://vite.dev/config/
export default defineConfig({
  plugins: [
    vue(),
    vuetify({ autoImport: true })
  ],
  resolve: {
    alias: {
      '@': path.resolve(import.meta.dirname, './src'),
    },
  },
  define: {
    '__API_BASE_URL__': JSON.stringify(backendUrl),
    '__APPLICATIONINSIGHTS_CONNECTION_STRING__': JSON.stringify(process.env.APPLICATIONINSIGHTS_CONNECTION_STRING || ''),
    '__ENTRA_CLIENT_ID__': JSON.stringify(process.env.ENTRA_CLIENT_ID || ''),
    '__ENTRA_TENANT_ID__': JSON.stringify(process.env.ENTRA_TENANT_ID || ''),
  },
  server: {
    host: process.env.VITE_HOST_URL || 'localhost',
    port: parseInt(process.env.PORT || '5173'),
    proxy: {
      '/api': {
        target: backendUrl,
        changeOrigin: true,
        secure: false,
        cookieDomainRewrite: 'localhost',
      },
      '/hubs': {
        target: backendUrl,
        changeOrigin: true,
        secure: false,
        ws: true,
        cookieDomainRewrite: 'localhost',
      },
    },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    sourcemap: true,
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            {
              name: 'receipt-vision',
              test: /@techstark[\\/]opencv-js/,
            },
          ],
        },
      },
    },
  },
})
