import { afterEach, describe, expect, it, vi } from 'vitest';
import { parseJobLinks, readJobLinks } from '../../src/renderer/lib/jobLinks';
import { apiClient } from '../../src/renderer/lib/apiClient';
import { toChatMessages } from '../../src/renderer/lib/sessionRecovery';
import { useAppStore } from '../../src/renderer/stores/useAppStore';

const job = '01JZMXVWSN8Y2GTP5M3D7EJH1N';
const secondJob = '01JZMXVWSN8Y2GTP5M3D7EJH1P';
const batch = 'jobs:0123456789abcdef0123456789abcdef';
const tool = 'background_jobs';
let sequence = 0;
const send = (event: string, data: Record<string, unknown>) => useAppStore.getState().applySseEvent({ id: ++sequence, event, data });
const output = (ids: string[], commandTaskId = batch) => send('tool_output', { tool, commandTaskId, stdout: JSON.stringify(ids) });

describe('background job links', () => {
  afterEach(() => {
    useAppStore.setState(useAppStore.getInitialState(), true);
    vi.restoreAllMocks();
  });

  it('reads only canonical, bounded host links and ignores tool-result or message text', () => {
    expect(parseJobLinks(tool, batch, JSON.stringify([job, job, secondJob]))?.ids).toEqual([job, secondJob]);
    for (const id of [job.toLowerCase(), '8' + job.slice(1), 'I' + job.slice(1), job.slice(1)]) {
      expect(parseJobLinks(tool, batch, JSON.stringify([id]))).toBeUndefined();
    }
    expect(parseJobLinks(tool, batch.toUpperCase(), JSON.stringify([job]))).toBeUndefined();
    expect(parseJobLinks('run_shell', batch, JSON.stringify([job]))).toBeUndefined();
    expect(parseJobLinks(tool, batch, JSON.stringify(Array(33).fill(job)))).toBeUndefined();
    const result = JSON.stringify({ results: [{ ToolName: tool, Result: job }] });
    expect(readJobLinks(result)).toBeUndefined();
    const history = JSON.stringify({ outputs: [[job, secondJob], [job]].map((ids) => ({
      Tool: tool, CommandTaskId: batch, Stdout: JSON.stringify(ids),
    })) });
    const common = { id: 'm', content: job, toolCallResult: history };
    expect(toChatMessages([{ ...common, role: 'user' }])[0]?.jobIds).toBeUndefined();
    expect(toChatMessages([{ ...common, role: 'assistant', content: '' }])[0]?.jobIds).toEqual([job, secondJob]);
  });

  it('keeps two jobs on the dispatching reply across duplicate, late, and out-of-order events', () => {
    const store = useAppStore.getState();
    store.startNewConversation('plan');
    store.appendOptimisticUserMessage('执行计划');
    output([job]);
    output([job, secondJob]);
    output([job]);
    output([job, secondJob]);
    expect(useAppStore.getState().toolCalls.map((call) => call.jobIds)).toEqual([[job, secondJob]]);
    send('done', { source: 'UserChat' });
    store.appendOptimisticUserMessage('第二轮');
    output([job, secondJob]);
    send('content', { content: '正文' });
    for (const event of ['setconversationid', 'thinking_content', 'content', 'tool_call', 'error', 'done']) {
      send(event, { outcomeJobId: job, conversationId: 'unrelated', content: '已完成', source: 'TaskCompleted' });
    }
    send('done', { jobId: job });
    send('done', { outcomeJobId: secondJob.slice(0, -1) + 'Q', outcomeConversationId: 'different-conversation' });
    send('system_message', { jobId: job, noticeType: 'worker_progress', content: '后台进度' });
    send('system_message', { jobId: job, noticeType: 'background_job_changed', content: '' });
    const state = useAppStore.getState();
    expect(state).toMatchObject({ isTurnRunning: true, streamingContent: '正文', toolCalls: [], activeConversationId: 'plan' });
    expect(state.messages.map((message) => message.jobIds)).toEqual([undefined, [job, secondJob], undefined]);
    send('system_message', { jobId: job, noticeType: 'user_action', content: '需要审批' });
    send('system_message', { jobId: 'unbound', noticeType: 'worker_progress', content: '独立任务通知' });
    expect(useAppStore.getState().messages.slice(-2).map((message) => message.content)).toEqual(['需要审批', '独立任务通知']);
  });

  it('retains authoritative job links even when the dispatching chat errors before prose', () => {
    const store = useAppStore.getState();
    store.startNewConversation('work');
    store.appendOptimisticUserMessage('执行');
    output([job]);
    send('error', { error: 'stream failed' });
    expect(useAppStore.getState().messages.at(-1)).toMatchObject({ role: 'assistant', jobIds: [job], jobBatchId: batch });
  });

  it('shows a saved worker completion once in its own conversation without ending a foreground reply', () => {
    const store = useAppStore.getState();
    store.startNewConversation('work');
    store.setJobs([{ jobId: job, status: 'Completed', attempt: 2 }]);
    store.appendOptimisticUserMessage('正在处理另一项请求');
    send('content', { content: '前台回复' });

    const outcome = { outcomeJobId: job, outcomeConversationId: 'work', outcomeSummaryOnly: true };
    send('content', { ...outcome, content: '尚未保存的后台片段' });
    send('done', outcome);
    const summary = {
      ...outcome,
      noticeType: 'worker_completion_summary',
      jobId: job,
      attempt: 2,
      messageId: 'persisted-completion_a',
      content: '修复已完成，测试通过。',
    };
    send('system_message', { ...summary, conversationId: 'other' });
    send('system_message', { ...summary, attempt: 1, messageId: 'stale-completion_a', conversationId: 'work' });
    expect(useAppStore.getState().messages).toHaveLength(1);
    send('system_message', { ...summary, conversationId: 'work' });
    send('system_message', { ...summary, conversationId: 'work' });

    expect(useAppStore.getState()).toMatchObject({ isTurnRunning: true, streamingContent: '前台回复' });
    expect(useAppStore.getState().messages).toHaveLength(2);
    expect(useAppStore.getState().messages.at(-1)).toMatchObject({ id: summary.messageId, role: 'assistant', content: summary.content });
  });

  it('shows a saved worker failure summary once in its own conversation and refreshes jobs and plan', () => {
    const store = useAppStore.getState();
    store.startNewConversation('work');
    useAppStore.setState({
      activeSessionId: 'work',
      connection: { ...useAppStore.getInitialState().connection!, status: 'ready', baseUrl: 'http://localhost', accessToken: 'test' },
    });
    const listJobsSpy = vi.spyOn(apiClient, 'listJobs').mockResolvedValue([{ jobId: job, status: 'Queued', attempt: 1 }]);
    const getPlanSpy = vi.spyOn(apiClient, 'getPlan').mockResolvedValue({
      planArtifactId: 'plan-1',
      version: '1',
      markdownHash: 'markdown',
      status: 'ReadyForApproval',
      goal: 'Adjust step',
      markdown: '# Plan',
      tasks: [],
      hostRefusal: null,
      updatedAtUtc: '2026-12-10T00:00:00Z',
    });
    store.setJobs([{ jobId: job, status: 'Queued', attempt: 1 }]);
    store.appendOptimisticUserMessage('正在处理另一项请求');
    send('content', { content: '前台回复' });

    const outcome = { outcomeJobId: job, outcomeConversationId: 'work', outcomeSummaryOnly: true };
    send('content', { ...outcome, content: '尚未保存的失败协调片段' });
    send('done', outcome);
    const summary = {
      ...outcome,
      noticeType: 'worker_failure_summary',
      jobId: job,
      attempt: 1,
      messageId: 'persisted-failure_a',
      content: '已调整任务步骤并重新派发后台作业。',
    };
    send('system_message', { ...summary, conversationId: 'other' });
    send('system_message', { ...summary, attempt: 0, messageId: 'stale-failure_a', conversationId: 'work' });
    expect(useAppStore.getState().messages).toHaveLength(1);
    send('system_message', { ...summary, conversationId: 'work' });
    send('system_message', { ...summary, conversationId: 'work' });

    expect(useAppStore.getState()).toMatchObject({ isTurnRunning: true, streamingContent: '前台回复' });
    expect(useAppStore.getState().messages).toHaveLength(2);
    expect(useAppStore.getState().messages.at(-1)).toMatchObject({ id: summary.messageId, role: 'assistant', content: summary.content });
    expect(listJobsSpy).toHaveBeenCalled();
    expect(getPlanSpy).toHaveBeenCalled();
  });

  it('links the same job to two distinct turns and ignores a late batch before and after the second dispatch', () => {
    const store = useAppStore.getState();
    const nextBatch = 'jobs:ffffffffffffffffffffffffffffffff';
    store.startNewConversation('work');
    store.appendOptimisticUserMessage('执行 T4');
    output([job]);
    send('done', { source: 'UserChat' });
    store.appendOptimisticUserMessage('重新验收 T4 的候选提交');
    output([job, secondJob]); // A late extension of the completed turn does not own this turn.
    expect(useAppStore.getState().toolCalls).toHaveLength(0);
    output([job], nextBatch);
    output([job, secondJob], nextBatch);
    output([job]);
    expect(useAppStore.getState().toolCalls).toMatchObject([{ key: nextBatch, jobIds: [job, secondJob] }]);
    send('content', { content: '已有通过的复验回执' });
    send('done', { source: 'UserChat' });
    const live = useAppStore.getState().messages.filter(message => message.role === 'assistant');
    const links = [{ jobBatchId: batch, jobIds: [job] }, { jobBatchId: nextBatch, jobIds: [job, secondJob] }];
    expect(live).toMatchObject(links);
    const persisted = links.map(({ jobBatchId, jobIds }, i) => ({
      id: String(i), role: 'assistant', content: live[i]!.content,
      toolCallResult: JSON.stringify({ outputs: [{ tool, commandTaskId: jobBatchId, stdout: JSON.stringify(jobIds) }] }),
    }));
    expect(toChatMessages(persisted)).toMatchObject(links);
  });

  it('prevents an older jobs response from overwriting a newer status update', async () => {
    useAppStore.setState({
      activeSessionId: 'work', connection: { ...useAppStore.getInitialState().connection!, baseUrl: 'http://localhost', accessToken: 'test' },
    });
    let resolveOld!: (value: { jobId: string; status: string }[]) => void;
    const list = vi.spyOn(apiClient, 'listJobs')
      .mockImplementationOnce(() => new Promise((resolve) => { resolveOld = resolve; }))
      .mockResolvedValueOnce([{ jobId: job, status: 'Completed' }]);
    const old = useAppStore.getState().refreshJobs();
    send('system_message', { jobId: job, noticeType: 'background_job_changed', content: '' });
    expect(list).toHaveBeenCalledTimes(2);
    resolveOld([{ jobId: job, status: 'Running' }]);
    await old;
    expect(useAppStore.getState().jobs[0]?.status).toBe('Completed');
  });
});
