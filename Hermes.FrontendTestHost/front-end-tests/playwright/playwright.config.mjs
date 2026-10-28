// Playwright suite for Hermes: the real app (Hermes.FrontendTestHost: real Program.cs, in-memory data, fake Windows
// user) driven in a real browser. Local-only, like SDS Finder's; see README.md.
//   npm --prefix .\Hermes.FrontendTestHost run test:frontend:playwright
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';
import { defineConfig } from '@playwright/test';

const here = path.dirname(fileURLToPath(import.meta.url));
const hostProject = path.resolve(here, '..', '..', 'Hermes.FrontendTestHost.csproj');

// Built into its own folder (bin/ and obj/ inside are gitignored), so it never fights a copy of Hermes that is
// running in Visual Studio / IIS Express over locked files in Hermes\bin.
const buildFolder = path.join(here, '.build');
const hostDll = path.join(buildFolder, 'bin', 'Hermes.FrontendTestHost', 'debug', 'Hermes.FrontendTestHost.dll');

// One host per role, using the real AD group names from appsettings.json, so the real policies decide:
//   user             Hermes Shipping           - every page but Admin
//   customer-service Hermes Customer Service   - Admin, but only its Customer Requirements tab
//   admin            Hermes Admin              - every Admin tab, Metrics included
const userPort = Number(process.env.HERMES_PLAYWRIGHT_USER_PORT || 5321);
const customerServicePort = Number(process.env.HERMES_PLAYWRIGHT_CUSTOMER_SERVICE_PORT || 5322);
const adminPort = Number(process.env.HERMES_PLAYWRIGHT_ADMIN_PORT || 5323);

const startHost = (port, roles) => `dotnet "${hostDll}" --port ${port} --roles "${roles}"`;
const hostLog = process.env.HERMES_FRONTEND_TEST_HOST_LOG === 'true' ? 'pipe' : 'ignore';

export default defineConfig({
  testDir: here,
  outputDir: path.join(here, 'test-results'),
  timeout: 60_000,
  expect: { timeout: 15_000 },
  // Each host has one in-memory database shared by its tests; tests that depend on tracking look only for what
  // they did themselves, so tests can run side by side.
  fullyParallel: true,
  workers: process.env.CI ? 1 : 4,
  retries: 0,
  reporter: [['list'], ['html', { outputFolder: path.join(here, 'playwright-report'), open: 'never' }]],
  use: {
    // Edge is on every Indium Windows machine, so nothing needs downloading. PLAYWRIGHT_CHANNEL=chromium uses
    // Playwright's own browser instead (after `npx playwright install chromium`); =chrome uses installed Chrome.
    channel: process.env.PLAYWRIGHT_CHANNEL || 'msedge',
    viewport: { width: 1600, height: 1000 },
    // Copy link and Copy summary write to the clipboard, and the tests read it back.
    permissions: ['clipboard-read', 'clipboard-write'],
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [
    {
      name: 'user',
      testMatch: ['shared/**/*.spec.mjs', 'user/**/*.spec.mjs'],
      use: { baseURL: `http://localhost:${userPort}/` },
    },
    {
      name: 'customer-service',
      testMatch: ['customer-service/**/*.spec.mjs'],
      use: { baseURL: `http://localhost:${customerServicePort}/` },
    },
    {
      name: 'admin',
      testMatch: ['shared/**/*.spec.mjs', 'admin/**/*.spec.mjs'],
      use: { baseURL: `http://localhost:${adminPort}/` },
    },
  ],
  // Started in order and each waited for, so the first one builds and the others reuse the build.
  webServer: [
    {
      command: `dotnet build "${hostProject}" --artifacts-path "${buildFolder}" -nologo -v q && ${startHost(userPort, 'Hermes Shipping')}`,
      url: `http://localhost:${userPort}/guide`,
      timeout: 240_000,
      reuseExistingServer: false,
      stdout: hostLog,
      stderr: 'pipe',
    },
    {
      command: startHost(customerServicePort, 'Hermes Customer Service'),
      url: `http://localhost:${customerServicePort}/guide`,
      timeout: 120_000,
      reuseExistingServer: false,
      stdout: hostLog,
      stderr: 'pipe',
    },
    {
      command: startHost(adminPort, 'Hermes Admin'),
      url: `http://localhost:${adminPort}/guide`,
      timeout: 120_000,
      reuseExistingServer: false,
      stdout: hostLog,
      stderr: 'pipe',
    },
  ],
});
