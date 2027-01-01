<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { useDisplay, useTheme } from 'vuetify'
import { useAuthStore } from '@/stores/auth'
import { usePwaInstallStore } from '@/stores/pwaInstall'

const THEME_STORAGE_KEY = 'SimplyBudgetWebTheme'

const route = useRoute()
const authStore = useAuthStore()
const pwaInstall = usePwaInstallStore()
const theme = useTheme()
const { xs: phone } = useDisplay()
const moreOpen = ref(false)
const moreActive = computed(() => ['/history', '/settings', '/import'].includes(route.path))
const taskTitle = computed(() => navItems.find(item => item.to === route.path)?.title ?? 'Simply Budget')

watch(() => route.fullPath, () => {
  moreOpen.value = false
})

function monthDestination(path: string) {
  return { path, query: route.query.month ? { month: route.query.month } : {} }
}

const isDark = computed(() => theme.global.name.value === 'dark')

const navItems = [
  { title: 'Budget', to: '/budget', icon: 'mdi-cash-multiple' },
  { title: 'Expenses', to: '/history', icon: 'mdi-history' },
  { title: 'Pending Expenses', to: '/pending-expenses', icon: 'mdi-receipt-text-clock' },
  { title: 'Receipts', to: '/receipts', icon: 'mdi-receipt-text-check' },
  { title: 'Settings', to: '/settings', icon: 'mdi-cog' },
  { title: 'Import', to: '/import', icon: 'mdi-file-import' },
]

function toggleTheme() {
  const newMode = isDark.value ? 'light' : 'dark'
  theme.global.name.value = newMode
  localStorage.setItem(THEME_STORAGE_KEY, newMode)
}
</script>

<template>
  <v-app-bar :height="phone ? 56 : 64" :class="{ 'phone-task-header': phone }">
    <v-toolbar-title :aria-live="phone ? 'polite' : undefined">
      <span v-if="phone">{{ taskTitle }}</span>
      <v-btn v-else to="/budget" variant="text" class="text-h6 text-none">Simply Budget</v-btn>
    </v-toolbar-title>

    <template v-if="!phone">
    <v-spacer />

    <v-btn
      icon
      :aria-label="isDark ? 'Switch to light mode' : 'Switch to dark mode'"
      @click="toggleTheme"
    >
      <v-icon>{{ isDark ? 'mdi-white-balance-sunny' : 'mdi-weather-night' }}</v-icon>
    </v-btn>

    <template v-if="authStore.isAuthenticated">
      <span v-if="authStore.displayName" class="mx-2">{{ authStore.displayName }}</span>
      <v-btn @click="authStore.logout()">Sign out</v-btn>
    </template>
    <v-btn v-else @click="authStore.login()">Sign in</v-btn>
    </template>

    <v-btn
      v-if="pwaInstall.mode"
      id="install-app-button"
      class="me-2"
      variant="text"
      :icon="phone || undefined"
      :loading="pwaInstall.installing"
      aria-label="Install app"
      @click="pwaInstall.mode === 'native' && pwaInstall.promptInstall()"
    >
      <v-icon>mdi-download</v-icon>
      <span v-if="!phone" class="ms-2">Install app</span>
    </v-btn>
  </v-app-bar>

  <v-dialog
    v-if="pwaInstall.mode === 'ios' || pwaInstall.mode === 'android'"
    activator="#install-app-button"
    aria-labelledby="install-app-title"
    max-width="440"
  >
    <template #default="{ isActive }">
      <v-card>
        <v-card-title id="install-app-title">Install Simply Budget</v-card-title>
        <v-card-text v-if="pwaInstall.mode === 'ios'">
          In Safari, open the Share menu and choose <strong>Add to Home Screen</strong>.
          If you see <strong>Open as Web App</strong>, leave it on, then tap <strong>Add</strong>.
        </v-card-text>
        <v-card-text v-else>
          Open your browser menu and choose <strong>Install app</strong> or <strong>Add to Home screen</strong>,
          then follow the prompts.
        </v-card-text>
        <v-card-actions>
          <v-btn min-height="44" @click="isActive.value = false">Close</v-btn>
        </v-card-actions>
      </v-card>
    </template>
  </v-dialog>

  <v-navigation-drawer
    v-if="authStore.isAuthenticated && !phone"
    expand-on-hover
    rail
    permanent
  >
    <v-list density="compact" nav color="primary">
      <v-list-item
        v-for="item in navItems"
        :key="item.to"
        :to="item.to"
        :prepend-icon="item.icon"
        :title="item.title"
      />
    </v-list>
  </v-navigation-drawer>

  <v-bottom-navigation v-if="authStore.isAuthenticated && phone" grow height="64" class="phone-navigation">
    <v-btn :to="monthDestination('/budget')" :active="route.path === '/budget'" aria-label="Budget">
      <v-icon>mdi-cash-multiple</v-icon><span>Budget</span>
    </v-btn>
    <v-btn :to="monthDestination('/pending-expenses')" :active="route.path === '/pending-expenses'" aria-label="Pending Expenses">
      <v-icon>mdi-receipt-text-clock</v-icon><span class="phone-navigation-label">Pending Expenses</span>
    </v-btn>
    <v-btn to="/receipts" :active="route.path === '/receipts'" aria-label="Receipts">
      <v-icon>mdi-receipt-text-check</v-icon><span>Receipts</span>
    </v-btn>
    <v-btn :active="moreActive" aria-label="More" aria-haspopup="dialog" @click="moreOpen = true">
      <v-icon>mdi-dots-horizontal</v-icon><span>More</span>
    </v-btn>
  </v-bottom-navigation>

  <v-dialog v-model="moreOpen" max-width="440">
    <v-card title="More">
      <v-card-text class="text-wrap">{{ authStore.displayName }}</v-card-text>
      <v-list aria-label="More destinations and account" color="primary">
        <v-list-item :to="monthDestination('/history')" title="Expenses" prepend-icon="mdi-history" />
        <v-list-item to="/settings" title="Settings" prepend-icon="mdi-cog" />
        <v-list-item to="/import" title="Import" prepend-icon="mdi-file-import" />
        <v-list-item :title="isDark ? 'Switch to light mode' : 'Switch to dark mode'" prepend-icon="mdi-theme-light-dark" @click="toggleTheme" />
        <v-list-item v-if="authStore.isAuthenticated" title="Sign out" prepend-icon="mdi-logout" @click="authStore.logout()" />
        <v-list-item v-else title="Sign in" @click="authStore.login()" />
      </v-list>
      <v-card-actions><v-btn min-height="44" @click="moreOpen = false">Close</v-btn></v-card-actions>
    </v-card>
  </v-dialog>

  <v-main>
    <v-container :class="phone ? 'py-3 phone-content' : 'py-6'">
      <router-view />
    </v-container>
  </v-main>
</template>

<style scoped>
.phone-task-header {
  padding-top: env(safe-area-inset-top);
  height: calc(56px + env(safe-area-inset-top)) !important;
}
.phone-navigation {
  padding-bottom: env(safe-area-inset-bottom);
  height: calc(64px + env(safe-area-inset-bottom)) !important;
}
.phone-navigation :deep(.v-btn) {
  min-width: 0;
  min-height: 44px;
}
.phone-navigation :deep(.v-btn--active) {
  color: rgb(var(--v-theme-primary));
}
.phone-navigation-label {
  white-space: normal;
  line-height: 1;
  text-align: center;
}
.phone-content {
  padding-top: calc(12px + env(safe-area-inset-top));
  padding-bottom: calc(24px + env(safe-area-inset-bottom));
}
.phone-content :deep([aria-label="Add Transaction"]) {
  bottom: calc(88px + env(safe-area-inset-bottom)) !important;
  right: 16px !important;
}
:deep(.v-btn:focus-visible), :deep(.v-list-item:focus-visible) {
  outline: 2px solid currentColor;
  outline-offset: -3px;
}
</style>
