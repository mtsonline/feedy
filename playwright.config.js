// Browser tests: whole workflows in Chromium, with axe (WCAG 2.2 AA) on every view.
import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: 'tests/e2e',
  workers: 1, // one shared server and Redis
  timeout: 90_000,
  forbidOnly: !!process.env.CI,
  reporter: process.env.CI ? [['list'], ['github']] : 'list',
  use: {
    baseURL: 'http://localhost:8093',
    actionTimeout: 15_000,
    navigationTimeout: 30_000,
    locale: 'de-AT',
    launchOptions: process.env.PW_CHROMIUM_PATH ? { executablePath: process.env.PW_CHROMIUM_PATH } : {},
  },
  webServer: {
    command: 'sh tests/e2e/serve.sh',
    url: 'http://localhost:8093/healthz',
    timeout: 120_000,
    reuseExistingServer: false,
    stdout: 'ignore',
    stderr: 'pipe',
  },
});
