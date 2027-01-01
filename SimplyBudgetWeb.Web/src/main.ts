import { createApp } from 'vue'
import { createPinia } from 'pinia'
import App from './App.vue'
import router from './router'
import { vuetify } from './plugins/vuetify'
import { initTelemetry } from './services/telemetry'
import { usePwaInstallStore } from './stores/pwaInstall'
import './index.css'

initTelemetry()

const app = createApp(App)
const pinia = createPinia()

app.use(pinia)
// Capture the install prompt before authentication finishes and the header mounts.
usePwaInstallStore(pinia)
app.use(router)
app.use(vuetify)

app.mount('#app')
