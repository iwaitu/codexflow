import { expect, test, _electron as electron } from '@playwright/test';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import type { DesktopBridge } from '../../src/shared/ipc';

const currentDir = dirname(fileURLToPath(import.meta.url));

test('ChatGPT connection appears in settings and composer model changes persist through the control plane', async () => {
  const root = mkdtempSync(join(tmpdir(), 'codexflow-chatgpt-ui-'));
  const app = await electron.launch({
    args: [resolve(currentDir, '../../out/main/index.js'), `--user-data-dir=${join(root, 'profile')}`],
    env: { ...process.env, CODEXFLOW_BACKEND_BIN: resolve(currentDir, 'mock-backend.mjs'),
      CODEXFLOW_DATA_DIR: join(root, 'host-data'), MOCK_CHATGPT_ENABLED: '1' },
  });
  try {
    const page = await app.firstWindow();
    const picker = page.getByRole('combobox', { name: '切换模型' });
    await expect(picker).toBeEnabled({ timeout: 15_000 });
    await expect(picker).toHaveValue('gpt-6.1-terra');
    await expect(page.getByRole('progressbar', { name: '上下文窗口使用率' }).locator('..')).toHaveAttribute('title', /1,050,000 tokens/);
    await picker.selectOption('test-small');
    await expect(picker).toBeEnabled();
    await expect(picker).toHaveValue('test-small');
    await expect(page.getByRole('progressbar', { name: '上下文窗口使用率' }).locator('..')).toHaveAttribute('title', /128,000 tokens/);
    await page.screenshot({ path: '/tmp/codexflow-openai-composer.png' });
    await page.getByRole('button', { name: '设置', exact: true }).click();
    await page.getByRole('button', { name: '模型设置', exact: true }).click();
    await expect(page.getByText('desktop@example.test · 已连接 · 已授权订阅')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Continue with ChatGPT' })).toBeVisible();
    await expect(page.getByRole('button', { name: '使用 API Key 连接' })).toBeVisible();
    await expect(page.getByText('128,000 tokens（自动获取）')).toBeVisible();
    await expect(page.getByLabel('最大上下文长度')).toHaveCount(0);
    await expect(page.locator('input[value="http://10.0.30.247:8001/v1/{1}"]')).toBeDisabled();
    const state = await page.evaluate(() => (globalThis as unknown as { codexflow: DesktopBridge }).codexflow.chatGptConnection('status'));
    expect(state.ok).toBe(true);
    expect(JSON.stringify(state)).not.toContain('access_token');
    expect(JSON.stringify(state)).not.toContain('refresh_token');
    await page.screenshot({ path: '/tmp/codexflow-openai-settings.png' });
  } finally {
    await app.close();
    rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
});
