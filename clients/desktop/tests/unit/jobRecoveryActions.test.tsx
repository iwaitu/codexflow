import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { BackgroundJobCard } from '@renderer/components/BackgroundJobCard';
import { JobsPanel } from '@renderer/components/JobsPanel';
import { apiClient, type BackgroundJob, type CandidateCheck } from '@renderer/lib/apiClient';
import { runJobRecoveryAction, useJobRecoveryActions } from '@renderer/stores/jobRecoveryActions';
import { useAppStore } from '@renderer/stores/useAppStore';

const auth = { baseUrl: 'http://localhost:6411', accessToken: 'test' };
const commit = 'c'.repeat(40);
const failedJob: BackgroundJob = {
  jobId: 'worker-id', sessionId: 'session', status: 'Failed', jobType: 'ForgeWorker', displayTitle: 'T4',
  candidateCommit: commit, attempt: 3, manualRetryCount: 3, maxManualRetries: 3,
};
const working: CandidateCheck = {
  operationId: 'check-1', attempt: 3, commit, status: 'working', stage: 'restore',
  stages: [], startedAtUtc: '2026-12-03T00:00:00Z', reason: null, testCount: null, completedAtUtc: null,
};
const passed: CandidateCheck = {
  ...working, status: 'passed', stage: 'finished', testCount: 76,
  completedAtUtc: '2026-12-03T00:00:15Z',
  stages: [{ name: 'test', exitCode: 0, passed: true, outputSha256: 'test-hash' },
    { name: 'build', exitCode: 0, passed: true, outputSha256: 'build-hash' }],
};

beforeEach(() => {
  vi.restoreAllMocks();
  const store = useAppStore.getState();
  store.setConnection({
    ...auth, instanceId: 'recovery-host', dataDirectory: null, targetBaseUrl: auth.baseUrl,
    controlPlaneAvailable: true, selfApprovalProtection: true, restartCount: 0, lastError: null,
    status: 'ready', mode: 'managed',
  });
  store.setActiveSession('session');
  store.setJobs([failedJob]);
});

describe('job recovery from its original reply', () => {
  it('labels a model transport failure by its exact code and keeps the original diagnostic in details', () => {
    const job = { ...failedJob, candidateCommit: null, failure: {
      code: 'provider_transport_failed', message: 'The upstream connection closed after eight tool calls.',
    } };
    useAppStore.getState().setJobs([job]);
    render(<BackgroundJobCard jobIds={[job.jobId!]} />);
    const header = screen.getByRole('button', { name: /后台作业.*模型服务请求失败/ });
    expect(header).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(header);
    expect(screen.getByText(job.failure.message)).toBeVisible();
    fireEvent.click(header);
    act(() => useAppStore.getState().setJobs([{ ...job, failure: { code: 'other', message: 'provider_transport_failed' } }]));
    expect(screen.getByRole('button', { name: /后台作业.*失败/ })).not.toHaveTextContent('模型服务请求失败');
  });

  it('keeps the existing retry for ordinary jobs with default worker counters', async () => {
    const job = { jobId: 'repair', sessionId: 'session', jobType: 'ArtifactDependencyRepair', status: 'Failed',
      attempt: 0, manualRetryCount: 0, maxManualRetries: 0 };
    const retry = vi.spyOn(apiClient, 'retryJob').mockResolvedValue({ success: true });
    render(<JobsPanel auth={auth} sessionId="session" jobs={[job]} verificationReceipts={{}} executionBackend="Local"
      onVerifyJob={vi.fn()} onJobsMutated={vi.fn()} />);
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: '重试' })); });
    expect(retry).toHaveBeenCalledExactlyOnceWith(auth, 'repair');
    expect(screen.queryByText(/手动重试/)).not.toBeInTheDocument();
  });

  it('keeps the exhausted worker failed while its independent receipt updates, survives reopening, and issues one POST', async () => {
    const hostWorking = { ...failedJob, candidateCheck: working };
    const hostPassed = { ...failedJob, candidateCheck: passed };
    let completeRequest!: (receipt: CandidateCheck) => void;
    const submit = vi.spyOn(apiClient, 'checkCandidate').mockImplementation(() => new Promise(resolve => { completeRequest = resolve; }));
    const list = vi.spyOn(apiClient, 'listJobs').mockResolvedValue([hostWorking]);
    const jobIds = [failedJob.jobId!];
    const original = render(<BackgroundJobCard jobIds={jobIds} />);
    const checkButton = screen.getByRole('button', { name: '复验此提交' });
    const header = screen.getByRole('button', { name: /后台作业/ });
    const clickAgain = () => {
      const target = screen.getByRole('button', { name: '复验此提交' });
      expect(target).toBe(checkButton);
      expect(target).toBeDisabled();
      fireEvent.click(target);
      expect(header).toHaveAttribute('aria-expanded', 'false');
    };
    fireEvent.click(checkButton);
    clickAgain();
    await act(async () => {
      await runJobRecoveryAction(failedJob, 'check');
      completeRequest(working);
    });
    expect(submit).toHaveBeenCalledExactlyOnceWith(auth, {
      sessionId: 'session', jobId: failedJob.jobId, expectedAttempt: 3, expectedCommit: commit,
    });
    const whileWorking = screen.getByRole('button', { name: /后台作业.*原作业受阻.*候选复验中.*还原依赖/ });
    expect(whileWorking).toHaveAttribute('aria-expanded', 'false');
    clickAgain();
    expect(screen.queryByText(/手动重试 3\/3/)).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /重试（剩余/ })).not.toBeInTheDocument();
    list.mockResolvedValue([hostPassed]);
    await act(async () => { await useAppStore.getState().refreshJobs(); });
    clickAgain();
    original.unmount();
    render(<BackgroundJobCard jobIds={jobIds} />);
    const afterReopen = screen.getByRole('button', { name: /后台作业.*原作业受阻 · 候选复验通过（76 项测试）/ });
    expect(afterReopen).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(afterReopen);
    expect(screen.getByText(/手动重试 3\/3/)).toBeVisible();
    expect(screen.getByText(/构建.*通过.*退出码 0/)).toBeVisible();
    expect(screen.getByRole('button', { name: '复验此提交' })).toBeDisabled();
    expect(submit).toHaveBeenCalledTimes(1);
  });

  it('shares retry guidance, in-flight lock and refusal feedback with the jobs panel', async () => {
    const job = { ...failedJob, manualRetryCount: 1, attempt: 2 };
    useAppStore.getState().setJobs([job]);
    let rejectRetry!: (reason: Error) => void;
    const retry = vi.spyOn(apiClient, 'retryJob').mockImplementation(() => new Promise((_resolve, reject) => { rejectRetry = reject; }));
    vi.spyOn(apiClient, 'listJobs').mockResolvedValue([job]);
    render(<><BackgroundJobCard jobIds={[job.jobId!]} />
      <JobsPanel auth={auth} sessionId="session" jobs={[job]} verificationReceipts={{}} executionBackend="Local"
        onVerifyJob={vi.fn()} onJobsMutated={vi.fn()} /></>);
    const card = screen.getByTestId('background-job-card');
    fireEvent.click(within(card).getByRole('button', { name: /后台作业/ }));
    fireEvent.change(within(card).getByRole('textbox', { name: /重试指导/ }), { target: { value: '核对零字节文件。' } });
    fireEvent.click(within(card).getByRole('button', { name: '重试（剩余 2 次）' }));
    for (const button of screen.getAllByRole('button', { name: '重试（剩余 2 次）' })) expect(button).toBeDisabled();
    expect(retry).toHaveBeenCalledWith(auth, job.jobId, {
      expectedAttempt: 2, requestId: expect.any(String), guidance: '核对零字节文件。',
    });
    await act(async () => { rejectRetry(new Error('作业尝试已更新')); });
    expect(screen.getAllByRole('alert')).toHaveLength(2);
    expect(within(card).getByRole('alert')).toHaveTextContent('作业尝试已更新');
    expect(useAppStore.getState().jobs[0]?.manualRetryCount).toBe(1);
    const key = retry.mock.calls[0]?.[2]?.requestId;
    retry.mockResolvedValue({ success: true });
    await act(async () => { fireEvent.click(within(card).getByRole('button', { name: '重试（剩余 2 次）' })); });
    expect(retry.mock.calls[1]?.[2]?.requestId).toBe(key);
  });

  it('rejects stale attempt/commit actions, older receipts, and late worker tool activity', async () => {
    const latest = { ...failedJob, attempt: 4, candidateCommit: 'a'.repeat(40), candidateCheck: passed, status: 'Running' };
    useAppStore.getState().setJobs([latest]);
    const submit = vi.spyOn(apiClient, 'checkCandidate');
    vi.spyOn(apiClient, 'listJobs').mockResolvedValue([latest]);
    await runJobRecoveryAction(failedJob, 'check');
    expect(submit).not.toHaveBeenCalled();
    useAppStore.getState().applySseEvent({ event: 'tool_call', data: { jobId: latest.jobId, attempt: 3, name: 'old-tool' } });
    expect(useAppStore.getState().jobActivity[latest.jobId!]).toBeUndefined();
    render(<BackgroundJobCard jobIds={[latest.jobId!]} />);
    expect(screen.queryByText(/候选复验通过/)).not.toBeInTheDocument();
    expect(useJobRecoveryActions.getState()[latest.jobId!]).toBeUndefined();
  });

  it('shows the current Forge budget and durable interruption details after a refresh', () => {
    const running = { ...failedJob, status: 'Running', candidateCommit: null };
    const store = useAppStore.getState();
    store.setJobs([running]);
    render(<BackgroundJobCard jobIds={[running.jobId!]} />);
    fireEvent.click(within(screen.getByTestId('background-job-card')).getByRole('button', { name: /后台作业/ }));

    act(() => {
      store.applySseEvent({ event: 'task_status', data: {
        type: 'forge_round_started', jobId: running.jobId, attempt: 3, round: 6, roundBudget: 8,
      } });
      store.applySseEvent({ event: 'task_status', data: {
        type: 'forge_round_started', jobId: running.jobId, attempt: 2, round: 7, roundBudget: 8,
      } });
    });
    expect(screen.getByText('第 6/8 轮 · 此后剩余 2 轮')).toBeVisible();

    act(() => store.setJobs([{
      ...running, status: 'FailedRecoveryNeeded', recoveryNeeded: true,
      forgeRun: {
        roundBudget: 8, totalRounds: 8, toolCalls: 10, durationMs: 4000, compactPrompt: false,
        inputTokens: null, cachedInputTokens: null, outputTokens: null,
        advisoryProgress: true, terminationReason: 'MaxRoundsReached', changedFiles: ['App.cs'],
        worktreeRetained: true, lastVerification: { kind: 'dotnet_test', outcome: 'failed', exitCode: 1, passed: null, failed: null },
      },
    }]));
    expect(screen.getByText('已用 8/8 轮')).toBeVisible();
    expect(screen.getByText('最近一次验证 · dotnet_test · 失败')).toBeVisible();
    expect(screen.getByText('工作树保留的改动 · App.cs')).toBeVisible();
    expect(screen.queryByText('第 6/8 轮 · 此后剩余 2 轮')).not.toBeInTheDocument();
  });

  it.each([
    ['NodeImageNotConfigured', 'Node 复验镜像'],
    ['DotNetImageNotConfigured', '.NET 复验镜像'],
    ['OfflineNpmCacheUnavailable', 'npm 离线缓存目录不可用'],
    ['OfflineNpmRestoreFailed', '补齐对应版本的 npm 缓存'],
    ['OfflineNuGetCacheUnavailable', 'NuGet 离线缓存目录不可用'],
    ['ArtifactRestoreFailed', '离线还原依赖失败'],
    ['ArtifactBuildFailed', '构建命令失败'],
    ['ArtifactTestsFailed', '测试命令未成功'],
    ['ArtifactTestEvidenceMissing', 'TRX/JUnit'],
    ['UnsupportedCandidateProjectType', '无法从候选提交中识别受支持的 .NET、Node 或 Python 项目'],
  ])('turns the persisted %s reason into a next step without changing the worker outcome', (reason, advice) => {
    const job = { ...failedJob, attempt: '3', candidateCheck: { ...working, status: 'failed', stage: 'finished', reason } };
    useAppStore.getState().setJobs([job]);
    render(<BackgroundJobCard jobIds={[job.jobId!]} />);
    fireEvent.click(screen.getByRole('button', { name: /后台作业.*原作业受阻.*候选复验失败/ }));
    expect(screen.getByText(new RegExp(advice))).toBeVisible();
    expect(screen.queryByText(reason)).not.toBeInTheDocument();
  });

  it('displays .NET candidate check stages (restore, build, test) on a standalone Forge job', () => {
    const standaloneDotNetJob: BackgroundJob = {
      ...failedJob,
      taskId: '',
      displayTitle: 'Fix NuGet warnings',
      candidateCheck: {
        ...working,
        status: 'passed',
        stage: 'finished',
        testCount: 199,
        completedAtUtc: '2026-12-07T00:00:15Z',
        stages: [
          { name: 'restore', exitCode: 0, passed: true, outputSha256: 'restore-hash' },
          { name: 'build', exitCode: 0, passed: true, outputSha256: 'build-hash' },
          { name: 'test', exitCode: 0, passed: true, outputSha256: 'test-hash' },
        ],
      },
    };
    useAppStore.getState().setJobs([standaloneDotNetJob]);
    render(<BackgroundJobCard jobIds={[standaloneDotNetJob.jobId!]} />);
    const header = screen.getByRole('button', { name: /后台作业.*原作业受阻 · 候选复验通过（199 项测试）/ });
    fireEvent.click(header);
    expect(screen.getByText(/还原依赖.*通过.*退出码 0/)).toBeVisible();
    expect(screen.getByText(/构建.*通过.*退出码 0/)).toBeVisible();
    expect(screen.getByText(/测试.*通过.*退出码 0/)).toBeVisible();
  });

  it.each(['failed', 'interrupted'])('binds an explicit recheck of a %s receipt to the observed operation', async status => {
    const job = { ...failedJob, candidateCheck: { ...working, operationId: 'previous-check', status, stage: 'finished' } };
    useAppStore.getState().setJobs([job]);
    const submit = vi.spyOn(apiClient, 'checkCandidate').mockResolvedValue(working);
    vi.spyOn(apiClient, 'listJobs').mockResolvedValue([{ ...job, candidateCheck: working }]);
    render(<BackgroundJobCard jobIds={[job.jobId!]} />);
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: '复验此提交' })); });
    expect(submit).toHaveBeenCalledExactlyOnceWith(auth, {
      sessionId: 'session', jobId: job.jobId, expectedAttempt: 3, expectedCommit: commit, expectedOperationId: 'previous-check',
    });
    expect(screen.getByRole('button', { name: /候选复验中/ })).toHaveAttribute('aria-expanded', 'false');
  });

  it('hides manual retry/continue/check actions for Development failures with detailed failure info and triggers return to chat', () => {
    const detailedFailureJob: BackgroundJob = {
      ...failedJob,
      manualRetryCount: 1,
      a2aTask: {
        id: 'worker-id:attempt:3',
        contextId: 'session',
        artifacts: [],
        referenceTaskIds: [],
        status: {
          state: 'TASK_STATE_FAILED',
          message: {
            contextId: 'session',
            messageId: 'msg-1',
            role: 'ROLE_AGENT',
            taskId: 'worker-id:attempt:3',
            parts: [{ text: 'blocked' }],
          },
        },
      },
      failure: {
        code: 'worker_reported_blocked',
        kind: 'Quality',
        remedy: 'retry_with_guidance',
        retryable: true,
        message: 'ForgeWorker 报告任务受阻：依赖版本受限',
        evidence: ['工作者自己的说明：需要更换方案'],
      },
    };
    const onReturnToChat = vi.fn();
    useAppStore.getState().setJobs([detailedFailureJob]);

    const { unmount } = render(
      <>
        <BackgroundJobCard jobIds={[detailedFailureJob.jobId!]} />
        <JobsPanel
          auth={auth}
          sessionId="session"
          workMode="Development"
          jobs={[detailedFailureJob]}
          verificationReceipts={{}}
          executionBackend="Local"
          onVerifyJob={vi.fn()}
          onJobsMutated={vi.fn()}
          onReturnToChat={onReturnToChat}
        />
      </>,
    );

    expect(screen.queryByRole('button', { name: '复验此提交' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /重试（剩余/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('textbox', { name: /重试指导/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: '继续执行' })).not.toBeInTheDocument();
    expect(screen.getByText('失败详情已反馈至主会话，由主 Agent 协调调整步骤后重新派发。')).toBeVisible();
    expect(screen.getByText('工作者执行回执')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: '返回主会话' }));
    expect(onReturnToChat).toHaveBeenCalledTimes(1);
    unmount();

    // Pure transient failures and Daily mode keep manual retry controls.
    const transientJob: BackgroundJob = {
      ...failedJob,
      manualRetryCount: 1,
      candidateCommit: null,
      failure: {
        code: 'provider_transport_failed',
        kind: 'Transient',
        remedy: 'retry_as_is',
        retryable: true,
        message: 'Upstream transport failed.',
      },
    };
    useAppStore.getState().setJobs([transientJob]);
    render(
      <JobsPanel
        auth={auth}
        sessionId="session"
        workMode="Development"
        jobs={[transientJob]}
        verificationReceipts={{}}
        executionBackend="Local"
        onVerifyJob={vi.fn()}
        onJobsMutated={vi.fn()}
      />,
    );
    expect(screen.getByRole('button', { name: '重试（剩余 2 次）' })).toBeEnabled();
    expect(screen.getByRole('button', { name: '继续执行' })).toBeEnabled();

    useAppStore.getState().setJobs([detailedFailureJob]);
    render(
      <JobsPanel
        auth={auth}
        sessionId="session"
        workMode="Daily"
        jobs={[detailedFailureJob]}
        verificationReceipts={{}}
        executionBackend="Local"
        onVerifyJob={vi.fn()}
        onJobsMutated={vi.fn()}
      />,
    );
    expect(screen.getAllByRole('button', { name: /重试（剩余/ })).toHaveLength(2);
  });
});
