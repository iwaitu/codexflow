import { expect, test, _electron as electron } from '@playwright/test';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const currentDir = dirname(fileURLToPath(import.meta.url));

function isPidAlive(pid: number): boolean {
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
}

test('the clone URL field displays full standard and long URLs without clipping', async () => {
  const root = mkdtempSync(join(tmpdir(), 'codexflow-clone-dialog-'));
  const app = await electron.launch({
    args: [resolve(currentDir, '../../out/main/index.js'), `--user-data-dir=${join(root, 'profile')}`],
    env: { ...process.env, CODEXFLOW_BACKEND_BIN: resolve(currentDir, 'mock-backend.mjs'),
      CODEXFLOW_DATA_DIR: join(root, 'host-data') },
  });
  try {
    const page = await app.firstWindow();
    await page.getByRole('button', { name: '克隆 Git 仓库', exact: true }).click();
    const input = page.getByRole('dialog').getByRole('textbox', { name: '仓库 HTTPS 地址' });
    await expect(input).toBeFocused();
    await expect(input).toHaveCSS('font-size', '14px');
    await expect(input).toHaveCSS('line-height', '24px');

    const checkTextSpace = async (minHeight = 24) => {
      const bounds = (await input.boundingBox())!;
      const frame = (await input.locator('..').boundingBox())!;
      const topSpace = bounds.y - frame.y;
      const bottomSpace = frame.y + frame.height - bounds.y - bounds.height;
      const overflow = await input.evaluate((el) => ({
        scrollWidth: el.scrollWidth,
        clientWidth: el.clientWidth,
        scrollHeight: el.scrollHeight,
        clientHeight: el.clientHeight,
      }));
      expect(bounds.height).toBeGreaterThanOrEqual(minHeight);
      expect(topSpace).toBeGreaterThanOrEqual(8);
      expect(bottomSpace).toBeGreaterThanOrEqual(8);
      expect(Math.abs(topSpace - bottomSpace)).toBeLessThanOrEqual(1);
      expect(overflow.scrollWidth).toBeLessThanOrEqual(overflow.clientWidth);
      expect(overflow.scrollHeight).toBeLessThanOrEqual(overflow.clientHeight);
    };

    await checkTextSpace();
    const url = 'https://github.com/iwaitu/codexflow.queryruntime.engine.git';
    await input.fill(url);
    await expect(input).toHaveValue(url);
    await checkTextSpace();

    const longUrl = 'https://github.com/example-organization/very-long-repository-name-with-extra-segments-for-wrapping.git';
    await input.fill(longUrl);
    await expect(input).toHaveValue(longUrl);
    await checkTextSpace(48);
  } finally {
    await app.close();
    rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
});

for (const mode of ['Daily', 'Development'] as const) {
  test(`consecutive tool calls appear inside the ${mode} assistant reply without moving its text`, async () => {
    const root = mkdtempSync(join(tmpdir(), 'codexflow-inline-tools-'));
    const app = await electron.launch({
      args: [resolve(currentDir, '../../out/main/index.js'), `--user-data-dir=${join(root, 'profile')}`],
      env: {
        ...process.env,
        CODEXFLOW_BACKEND_BIN: resolve(currentDir, 'mock-backend.mjs'),
        CODEXFLOW_DATA_DIR: join(root, 'host-data'),
        MOCK_TOOL_SEQUENCE: '1',
        MOCK_WORK_MODE: mode,
        MOCK_TOOL_DELAY_MS: '1300',
      },
    });
    try {
      const page = await app.firstWindow();
      await expect(page.getByTestId('composer-work-mode-badge')).toHaveText(mode === 'Daily' ? '日常模式' : '开发模式');
      const input = page.locator('textarea').first();
      await input.fill('核对三个项目');
      await input.press('Enter');
      const marker = page.getByText('正文位置观察点', { exact: true });
      const reply = page.getByTestId('streaming-assistant-reply');
      await expect(reply.getByText('正文位置观察点', { exact: true })).toBeVisible();
      await expect(marker).toBeInViewport();
      const top = (await marker.boundingBox())!.y;
      const toolNames = mode === 'Daily'
        ? ['run_shell', 'browser_navigate', 'list_authorized_directory']
        : ['read_builtin_skill', 'list_authorized_directory', 'tool_search'];
      for (const name of toolNames) {
        const tool = reply.locator(`button[data-tool-name="${name}"]`);
        await expect(tool).toBeVisible();
        await expect(tool).toContainText('运行中');
        expect(Math.abs((await marker.boundingBox())!.y - top)).toBeLessThanOrEqual(1);
        await expect(tool).toHaveCount(0);
        expect(Math.abs((await marker.boundingBox())!.y - top)).toBeLessThanOrEqual(1);
      }
    } finally {
      await app.close();
      rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  });
}

for (const expanded of [false, true]) {
  test(`a background job finishes on its original ${expanded ? 'expanded' : 'collapsed'} card while the next reply stays anchored`, async () => {
    const root = mkdtempSync(join(tmpdir(), 'codexflow-job-card-'));
    const app = await electron.launch({
      args: [resolve(currentDir, '../../out/main/index.js'), `--user-data-dir=${join(root, 'profile')}`],
      env: {
        ...process.env,
        CODEXFLOW_BACKEND_BIN: resolve(currentDir, 'mock-backend.mjs'),
        CODEXFLOW_DATA_DIR: join(root, 'host-data'),
        MOCK_BACKGROUND_JOB_TURNS: '1',
        MOCK_JOB_DELAY_MS: '2500',
      },
    });
    try {
      const page = await app.firstWindow();
      const input = page.locator('textarea').first();
      await input.fill('派发目录核查');
      await input.press('Enter');
      const card = page.getByTestId('background-job-card');
      await expect(card).toContainText(/运行|执行中/);
      if (expanded) await card.getByRole('button', { expanded: false }).click();
      await input.fill('继续下一轮核查');
      await input.press('Enter');
      const marker = page.getByText('第二轮正文观察点', { exact: true });
      await expect(marker).toBeInViewport();
      const top = (await marker.boundingBox())!.y;
      await expect(card).toContainText('完成');
      expect(Math.abs((await marker.boundingBox())!.y - top)).toBeLessThanOrEqual(1);
      await expect(page.getByTestId('streaming-assistant-reply')).toBeVisible();
      await expect(page.getByText('后台结果摘要', { exact: true })).toHaveCount(0);
      await expect(page.getByTestId('streaming-assistant-reply')).toHaveCount(0);
      await page.reload();
      await expect(card).toHaveCount(1);
      await expect(card).toContainText('完成');
      const original = page.locator('[data-index]').filter({ hasText: '已派发目录核查' });
      await expect(original.getByTestId('background-job-card')).toHaveCount(1);
    } finally {
      await app.close();
      rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
  });
}

test('The execution plan stays below the overview and remains accessible in a narrow window', async () => {
  const tempRoot = mkdtempSync(join(tmpdir(), 'codexflow-e2e-layout-'));
  const mainEntry = resolve(currentDir, '../../out/main/index.js');
  const stateFile = join(tempRoot, 'backend-state.json');
  writeFileSync(stateFile, JSON.stringify({
    currentPlan: {
      planArtifactId: 'layout-plan',
      version: '1',
      markdownHash: 'layout-hash',
      status: 'ReadyForApproval',
      markdown: '这是右栏中的计划正文。',
      tasks: [
        { id: 'T1', title: '验证任务步骤的位置', status: 'Pending' },
        ...Array.from({ length: 24 }, (_, i) => ({
          id: `T${i + 2}`, title: `另外的执行任务 ${i + 2}`, status: 'Pending',
        })),
      ],
    },
    messages: [{
      id: 'layout-reply',
      role: 'assistant',
      content: [
        ...Array.from({ length: 45 }, (_, i) => `回复段落 ${i + 1}。`),
        '这是 AI 回复的末尾。',
      ].join('\n\n'),
    }],
    jobs: [{
      jobId: 'layout-job',
      sessionId: 'sess-mock-1',
      jobType: 'ForgeWorker',
      taskId: 'T1',
      planArtifactId: 'layout-plan',
      planVersion: '1',
      planHash: 'layout-hash',
      status: 'Completed',
    }],
  }));
  const electronApp = await electron.launch({
    args: [mainEntry, `--user-data-dir=${join(tempRoot, 'profile')}`],
    env: {
      ...process.env,
      CODEXFLOW_BACKEND_BIN: resolve(currentDir, 'mock-backend.mjs'),
      CODEXFLOW_DATA_DIR: join(tempRoot, 'host-data'),
      MOCK_STATE_FILE: stateFile,
    },
  });

  try {
    const page = await electronApp.firstWindow();
    await page.setViewportSize({ width: 2400, height: 900 });

    const sidebar = page.locator('#conversation-sidebar');
    const overview = sidebar.getByRole('complementary', { name: '会话概览' });
    const plan = sidebar.getByRole('region', { name: '执行计划' });
    const chat = page.locator('.conversation-scroll');
    await expect(overview).toBeVisible();
    await expect(plan.getByText('验证任务步骤的位置', { exact: false })).toBeVisible();
    await expect(plan.getByText('Completed', { exact: true })).toBeVisible();
    await expect(plan.getByText(/^后台作业/)).toHaveCount(0);
    await expect(chat.getByTestId('plan-approval-card')).toHaveCount(0);
    const overviewBox = (await overview.boundingBox())!;
    const planBox = (await plan.boundingBox())!;
    const chatBox = (await chat.boundingBox())!;
    const composerBox = (await page.getByPlaceholder(/输入任务或指令/).boundingBox())!;
    expect(planBox.y - (overviewBox.y + overviewBox.height)).toBeGreaterThanOrEqual(12);
    expect(planBox.x).toBe(overviewBox.x);
    expect(planBox.width).toBe(overviewBox.width);
    expect(planBox.width).toBeGreaterThanOrEqual(360);
    expect(composerBox.width).toBeLessThanOrEqual(896);
    expect(chatBox.x + chatBox.width).toBeLessThan(planBox.x);
    await chat.evaluate((node) => { node.scrollTop = node.scrollHeight; });
    await expect(chat.getByText('这是 AI 回复的末尾。')).toBeInViewport();
    expect((await plan.boundingBox())?.y).toBe(planBox.y);
    const chatScrollTop = await chat.evaluate((node) => node.scrollTop);
    expect(await plan.evaluate((node) => {
      node.scrollTop = node.scrollHeight;
      return node.scrollTop;
    })).toBeGreaterThan(0);
    expect((await overview.boundingBox())?.y).toBe(overviewBox.y);
    expect(await chat.evaluate((node) => node.scrollTop)).toBe(chatScrollTop);
    await plan.evaluate((node) => { node.scrollTop = 0; });

    await overview.getByRole('button', { name: /^作业/ }).click();
    const inspector = page.getByTestId('workspace-inspector');
    await expect(inspector.getByTestId('job-panel-item-layout-job')).toBeVisible();
    await expect(overview).toBeHidden();
    await expect(plan).toBeVisible();
    await page.getByRole('button', { name: '收起右侧栏' }).click();
    await expect(overview).toBeVisible();

    await page.setViewportSize({ width: 1000, height: 720 });
    const toggle = page.getByRole('button', { name: '执行计划', exact: true });
    await expect(sidebar).toBeHidden();
    await toggle.click();
    await expect(toggle).toHaveAttribute('aria-expanded', 'true');
    await expect(plan.getByRole('button', { name: '批准并执行' })).toBeEnabled();
    await plan.getByText('计划正文', { exact: true }).click();
    await expect(plan.getByText('这是右栏中的计划正文。')).toBeVisible();
    await page.keyboard.press('Escape');
    await expect(sidebar).toBeHidden();
    await expect(toggle).toBeFocused();
  } finally {
    await electronApp.close();
    rmSync(tempRoot, { recursive: true, force: true });
  }
});

test('Electron MVP cold start, security isolation, permission rule revoke, approval flow, crash & snapshot recovery, and clean process-tree shutdown', async () => {
  const tempRoot = mkdtempSync(join(tmpdir(), 'codexflow-e2e-'));
  const pidFile = join(tempRoot, 'backend.pids');
  const childPidFile = join(tempRoot, 'backend-children.pids');
  const stateFile = join(tempRoot, 'backend-state.json');
  const dataDir = join(tempRoot, 'host-data');
  const desktopRoot = resolve(currentDir, '../..');
  const mainEntry = resolve(desktopRoot, 'out/main/index.js');
  const mockBackend = resolve(currentDir, 'mock-backend.mjs');

  const electronApp = await electron.launch({
    args: [mainEntry],
    env: {
      ...process.env,
      CODEXFLOW_BACKEND_BIN: mockBackend,
      CODEXFLOW_DATA_DIR: dataDir,
      MOCK_PID_FILE: pidFile,
      MOCK_CHILD_PID_FILE: childPidFile,
      MOCK_STATE_FILE: stateFile,
    },
  });

  const pageErrors: string[] = [];
  const cspErrors: string[] = [];

  try {
    const page = await electronApp.firstWindow();
    page.on('console', (msg) => {
      if (msg.type() === 'error' && msg.text().includes('Content Security Policy')) {
        cspErrors.push(msg.text());
      }
    });
    page.on('pageerror', (err) => {
      pageErrors.push(err.message);
    });
    await page.setViewportSize({ width: 1100, height: 800 });
    await page.waitForLoadState('domcontentloaded');

    // 1. Verify renderer has NO controlToken anywhere on window or bridge response, and baseUrl is pinned proxy
    const bridgeAudit = await page.evaluate(async () => {
      const bridge = (globalThis as unknown as {
        codexflow: { getBackendConnection: () => Promise<Record<string, unknown>> };
      }).codexflow;
      const conn = await bridge.getBackendConnection();
      return {
        keys: Object.keys(bridge),
        hasControlTokenInConn: 'controlToken' in conn,
        serialized: JSON.stringify(conn),
        baseUrl: conn.baseUrl,
        targetBaseUrl: conn.targetBaseUrl,
      };
    });
    expect(bridgeAudit.hasControlTokenInConn).toBe(false);
    expect(bridgeAudit.keys).not.toContain('controlToken');
    expect(bridgeAudit.serialized).not.toContain('controlToken');

    await expect(page.getByPlaceholder(/输入任务或指令/)).toBeEnabled({ timeout: 15_000 });

    // 2. B5 E2E: Open Settings -> 始终允许规则 -> revoke seeded rule by real backend `id`
    await page.getByRole('button', { name: '设置' }).click();
    await page.getByRole('button', { name: '始终允许规则' }).click();
    await expect(page.getByText('dotnet.exe dotnet --info')).toBeVisible({ timeout: 5_000 });
    await page.getByTitle('撤销规则').click();
    await expect(page.getByText('规则已撤销。')).toBeVisible({ timeout: 5_000 });
    await expect(page.getByText('dotnet.exe dotnet --info')).toHaveCount(0);
    await page.keyboard.press('Escape');

    // 3. Send chat message -> triggers command approval card -> approve via control-plane IPC
    const textarea = page.getByPlaceholder(/输入任务或指令/);
    await textarea.fill('请运行 dotnet --version');
    await page.getByRole('button', { name: '发送' }).click();

    await expect(page.getByTestId('tool-approval-card-appr-e2e-1')).toBeVisible({ timeout: 10_000 });
    await page.getByRole('button', { name: '允许一次' }).click();

    await expect(page.getByText('命令已批准并在本地执行完成。').first()).toBeVisible({ timeout: 10_000 });
    await page.getByRole('button', { name: '打开右侧栏' }).click();
    const jobInspector = page.getByTestId('workspace-inspector');
    await jobInspector.getByRole('button', { name: /^作业/ }).click();
    await expect(jobInspector.getByTestId('unverified-isolation-badge')).toBeVisible();
    await page.getByRole('button', { name: '收起右侧栏' }).click();

    // 4. B7: Manual restart via IPC kills previous backend + grandchild cleanly WITHOUT spawning duplicate instances
    await page.evaluate(async () => {
      const bridge = (globalThis as unknown as {
        codexflow: { restartBackend: () => Promise<Record<string, unknown>> };
      }).codexflow;
      await bridge.restartBackend();
    });

    await expect
      .poll(
        () => {
          if (!existsSync(pidFile)) return 0;
          return readFileSync(pidFile, 'utf-8').trim().split(/\r?\n/).filter(Boolean).length;
        },
        { timeout: 15_000 },
      )
      .toBe(2);

    // Proof that manual restart killed instance 1 and its grandchild without leaving them running
    const pidsAfterRestart = readFileSync(pidFile, 'utf-8')
      .trim()
      .split(/\r?\n/)
      .map((s) => Number.parseInt(s, 10));
    const childPidsAfterRestart = readFileSync(childPidFile, 'utf-8')
      .trim()
      .split(/\r?\n/)
      .map((s) => Number.parseInt(s, 10));
    expect(pidsAfterRestart).toHaveLength(2);
    expect(isPidAlive(pidsAfterRestart[0]!)).toBe(false);
    expect(isPidAlive(childPidsAfterRestart[0]!)).toBe(false);

    // Recovered state from NEW backend /snapshot must display server-injected recovery marker!
    await expect(page.getByText('快照恢复新增消息-epoch2').first()).toBeVisible({ timeout: 10_000 });
    await expect(page.getByText('命令已批准并在本地执行完成。').first()).toBeVisible();

    // Verify pinned proxy origin stayed identical while target backend port changed
    const secondConn = await page.evaluate(async () => {
      const bridge = (globalThis as unknown as {
        codexflow: { getBackendConnection: () => Promise<Record<string, unknown>> };
      }).codexflow;
      return bridge.getBackendConnection();
    });
    expect(secondConn.baseUrl).toBe(bridgeAudit.baseUrl);
    expect(secondConn.targetBaseUrl).not.toBe(bridgeAudit.targetBaseUrl);

    // 5. Simulate unexpected crash (SIGKILL backend #2) -> verify automatic backoff restart (#3) & snapshot recovery
    process.kill(pidsAfterRestart[1]!, 'SIGKILL');
    await expect
      .poll(
        () => {
          if (!existsSync(pidFile)) return 0;
          return readFileSync(pidFile, 'utf-8').trim().split(/\r?\n/).filter(Boolean).length;
        },
        { timeout: 15_000 },
      )
      .toBe(3);

    await expect(page.getByText('快照恢复新增消息-epoch2').first()).toBeVisible({ timeout: 10_000 });

    // F3: Product crash cleanup must have already terminated the orphaned grandchild from crashed backend #2!
    const childPidsAfterCrash = readFileSync(childPidFile, 'utf-8')
      .trim()
      .split(/\r?\n/)
      .map((s) => Number.parseInt(s, 10));
    expect(childPidsAfterCrash.length).toBeGreaterThanOrEqual(3);
    expect(isPidAlive(childPidsAfterCrash[1]!)).toBe(false);

    // 6. Click "新建会话", verify thread appears as "新会话", send message, and verify SSE auto-title update
    await page.getByRole('button', { name: '新建会话' }).click();
    await expect(page.getByRole('button', { name: '新会话', exact: true })).toBeVisible({ timeout: 5_000 });
    await textarea.fill('验证重启后新端口通信');
    await page.getByRole('button', { name: '发送' }).click();
    await expect(page.getByText('收到重启后请求: 验证重启后新端口通信').first()).toBeVisible({ timeout: 10_000 });
    const renamedConversation = page.getByRole('button', { name: '会话标题已总结', exact: true });
    await expect(renamedConversation).toBeVisible({ timeout: 10_000 });

    // 7. P5 Workspace Inspector: toggle Files & Changes tabs
    await page.getByRole('button', { name: '打开右侧栏' }).click();
    const inspector = page.getByTestId('workspace-inspector');
    await expect(inspector).toBeVisible({ timeout: 5_000 });
    await inspector.getByRole('button', { name: '文件', exact: true }).click();
    await expect(inspector.getByText('README.md').first()).toBeVisible({ timeout: 5_000 });
    await inspector.getByRole('button', { name: /^变更(?: \(\d+\))?$/ }).click();
    await expect(inspector.getByText('+# CodexFlow')).toBeVisible({ timeout: 5_000 });

    // 8. Switch to "插件与 Skill" hub & verify tree collapse/expand on sidebar
    await page.getByRole('button', { name: '插件与 Skill' }).click();
    await expect(page.getByTestId('business-skills-hub')).toBeVisible({ timeout: 5_000 });
    await expect(page.getByRole('button', { name: /接入新插件/ })).toBeEnabled();
    await page.getByRole('button', { name: '工作区对话' }).click();
    await expect(renamedConversation).toBeVisible({ timeout: 5_000 });
    await page.getByRole('button', { name: '折叠 默认工作区' }).click();
    await expect(renamedConversation).toHaveCount(0);
    await page.getByRole('button', { name: '展开 默认工作区' }).click();
    await expect(renamedConversation).toBeVisible({ timeout: 5_000 });

    // 9. P5 Enhancements: Command Palette (Ctrl+K), Theme Toggle, and Language Switch
    await page.keyboard.press('Control+k');
    await expect(page.getByTestId('command-palette-modal')).toBeVisible({ timeout: 5_000 });
    await page.getByTestId('command-palette-input').fill('主题');
    await page.getByTestId('command-item-toggle-theme').click();
    await expect(page.locator('html')).toHaveClass(/light/);

    await page.getByTestId('status-language-toggle').click();
    await expect(page.locator('html')).toHaveAttribute('lang', 'en-US');
    await expect(page.getByRole('button', { name: 'Plugins & Skills' })).toBeVisible();

    // Switch back to dark & zh-CN before exit
    await page.getByTestId('status-language-toggle').click();
    await page.getByTestId('status-theme-toggle').click();
    await expect(page.locator('html')).toHaveClass(/dark/);
    await expect(page.locator('html')).toHaveAttribute('lang', 'zh-CN');

    expect(cspErrors).toEqual([]);
    expect(pageErrors).toEqual([]);
  } finally {
    await electronApp.close();

    // 7. B8 & F3: Strictly verify ALL backend processes AND ALL grandchild processes (including crashed instance #2) have exited!
    await new Promise((r) => setTimeout(r, 600));
    for (const file of [pidFile, childPidFile]) {
      if (existsSync(file)) {
        const pids = readFileSync(file, 'utf-8')
          .trim()
          .split(/\r?\n/)
          .map((s) => Number.parseInt(s, 10))
          .filter((n) => Number.isFinite(n));
        for (const pid of pids) {
          expect(isPidAlive(pid)).toBe(false);
        }
      }
    }

    rmSync(tempRoot, { recursive: true, force: true });
  }
});
