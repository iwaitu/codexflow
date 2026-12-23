import React from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { ChatView } from '@renderer/components/ChatView';
import { JobsPanel } from '@renderer/components/JobsPanel';
import { MessageItem } from '@renderer/components/MessageItem';
import type { SwarmProgress } from '@renderer/lib/swarmProgress';
import type { UiToolCall } from '@renderer/lib/sessionRecovery';
import { useAppStore } from '@renderer/stores/useAppStore';
import { usePreferencesStore } from '@renderer/stores/usePreferencesStore';

function createChatProps() {
  return {
    sessionId: 'sess-tool-test',
    conversationId: 'conv-1',
    messages: [{ id: 'm1', role: 'assistant' as const, content: '已完成实测' }],
    messagesTruncated: false,
    streamingContent: '',
    streamingThinking: '',
    isThinkingStreaming: false,
    toolCalls: [],
    pendingApprovals: [],
    controlPlaneAvailable: true,
    onApprovalResolved: vi.fn(),
    onSwitchManaged: vi.fn(),
  };
}

function createSampleToolCalls(): UiToolCall[] {
  return [
    {
      key: 'call-1',
      callId: 'call-1',
      name: 'ivilson_read',
      status: 'completed',
      outputStdout: '',
      outputStderr: '',
      outputTruncated: false,
      suppressedLines: 0,
    },
    {
      key: 'call-2',
      callId: 'call-2',
      name: 'run_shell',
      status: 'completed',
      outputStdout: 'Python 3.12.10',
      outputStderr: '',
      outputTruncated: false,
      suppressedLines: 0,
    },
  ];
}

describe('turn tool visibility lifecycle', () => {
  beforeEach(() => {
    useAppStore.getState().setActiveSession('sess-tool-test');
    usePreferencesStore.getState().resetForTests();
  });

  it('routes a saved artifact verification notice to its conversation and deduplicates it on replay', () => {
    const store = useAppStore.getState();
    useAppStore.setState({ messages: [], asOfEventId: 0 });
    store.setActiveConversation('worker-conversation');
    const data = {
      noticeType: 'artifact_verification',
      content: '作业已执行完成，依赖审计未通过。',
      conversationId: 'main-conversation',
      messageId: 'verification-message_n',
    };
    store.applySseEvent({ id: 1, event: 'system_message', data });
    expect(useAppStore.getState().messages).toHaveLength(0);

    store.setActiveConversation('main-conversation');
    store.applySseEvent({ id: 2, event: 'system_message', data });
    store.applySseEvent({ id: 3, event: 'system_message', data });
    expect(useAppStore.getState().messages).toEqual([
      expect.objectContaining({ id: data.messageId, role: 'system', content: data.content }),
    ]);
  });

  it('tracks tool calls while turn is running and clears them on SSE done', () => {
    const store = useAppStore.getState();

    store.applySseEvent({
      id: 1,
      event: 'tool_call',
      data: { callId: 'c1', name: 'ivilson_read', arguments: { path: 'a.py' } },
    });
    expect(useAppStore.getState().isTurnRunning).toBe(true);
    expect(useAppStore.getState().toolCalls).toHaveLength(1);

    store.applySseEvent({
      id: 2,
      event: 'tool_started',
      data: { callId: 'c1', name: 'ivilson_read' },
    });
    expect(useAppStore.getState().toolCalls[0]?.status).toBe('running');

    store.applySseEvent({
      id: 3,
      event: 'task_status',
      data: { callId: 'c1', name: 'ivilson_read', success: true, result: 'done' },
    });
    expect(useAppStore.getState().toolCalls[0]?.status).toBe('completed');

    store.applySseEvent({
      id: 4,
      event: 'content',
      data: { content: '实测完成' },
    });
    expect(useAppStore.getState().toolCalls).toHaveLength(1);

    store.applySseEvent({
      id: 5,
      event: 'done',
      data: { source: 'UserChat' },
    });

    const afterDone = useAppStore.getState();
    expect(afterDone.isTurnRunning).toBe(false);
    expect(afterDone.toolCalls).toEqual([]);
    const answer = afterDone.messages.find((m) => m.role === 'assistant' && m.content === '实测完成');
    expect(answer).toBeDefined();
    expect(answer).not.toHaveProperty('toolHistory');
  });

  it('replaces each progress summary and saves only the formal reply', () => {
    const store = useAppStore.getState();
    store.applySseEvent({ id: 1, event: 'content', data: { content: '检查服务', replace: true } });
    store.applySseEvent({ id: 2, event: 'thinking_content', data: { content: '核对代理', replace: true, clearContent: true } });
    expect(useAppStore.getState().streamingContent).toBe('');
    expect(useAppStore.getState().streamingThinking).toBe('核对代理');

    store.applySseEvent({ id: 3, event: 'thinking_content', data: { content: '验证 HTTPS', replace: true } });
    expect(useAppStore.getState().streamingThinking).toBe('验证 HTTPS');
    store.applySseEvent({ id: 4, event: 'content', data: { content: '容器已启动', replace: true } });
    store.applySseEvent({ id: 5, event: 'content', data: { content: '修复', replace: true } });
    store.applySseEvent({ id: 6, event: 'content', data: { content: '已完成。' } });
    expect(useAppStore.getState().streamingContent).toBe('修复已完成。');
    expect(useAppStore.getState().streamingThinking).toBe('');

    store.applySseEvent({ id: 7, event: 'done', data: { source: 'UserChat' } });
    expect(useAppStore.getState().messages.at(-1)).toMatchObject({ content: '修复已完成。' });
    expect(useAppStore.getState().messages.at(-1)).not.toHaveProperty('thinkingContent');
  });

  it('shows a live thinking status before text arrives and removes it when the reply starts', () => {
    const props = { ...createChatProps(), isTurnRunning: true };
    const { rerender } = render(<ChatView {...props} isThinkingStreaming />);
    const reply = screen.getByTestId('streaming-assistant-reply');
    expect(within(reply).getByRole('status')).toHaveTextContent('正在思考');
    expect(within(reply).queryByText('正在处理请求...')).not.toBeInTheDocument();

    rerender(<ChatView {...props} isThinkingStreaming streamingThinking="正在核对结果" />);
    expect(within(reply).getByText('思考摘要').closest('details')).toHaveAttribute('open');
    expect(within(reply).getByText('正在核对结果')).toBeVisible();

    rerender(<ChatView {...props} streamingThinking="正在核对结果" />);
    expect(within(reply).getByText('思考摘要').closest('details')).not.toHaveAttribute('open');
    expect(within(reply).queryByRole('status')).not.toBeInTheDocument();

    rerender(<ChatView {...props} streamingContent="核对已完成。" />);
    expect(within(reply).getByText('核对已完成。')).toBeVisible();
    expect(within(reply).queryByText('思考摘要')).not.toBeInTheDocument();
  });

  it('renders real subtask transitions instead of a generic log and keeps completed progress during synthesis', () => {
    const progress: SwarmProgress = {
      batchId: 'swarm:0123456789abcdef0123456789abcdef',
      seq: 2,
      items: [{ label: '时间核对', state: 'completed' }, { label: '物资核对', state: 'running' }],
    };
    const call: UiToolCall = {
      ...createSampleToolCalls()[0]!, name: 'swarm_delegate', status: 'running', swarmProgress: progress,
    };
    const props = { ...createChatProps(), isTurnRunning: true, streamingThinking: ' [thoughtSignature] ' };
    const { rerender } = render(<ChatView {...props} toolCalls={[call]} />);
    expect(screen.getByRole('button', { name: /子代理任务.*已完成 1\/2/ })).toHaveAttribute('aria-expanded', 'true');
    expect(within(screen.getByText('物资核对').closest('li')!).getByText('进行中')).toBeVisible();
    expect(screen.queryByText('swarm_delegate')).not.toBeInTheDocument();
    expect(screen.queryByText('思考过程')).not.toBeInTheDocument();

    const done: SwarmProgress = { ...progress, seq: 3, items: progress.items.map(item => ({ ...item, state: 'completed' })) };
    rerender(<ChatView {...props} toolCalls={[{ ...call, status: 'completed', swarmProgress: done }]} />);
    expect(screen.getByRole('button', { name: /子代理任务.*已完成 2\/2/ })).toHaveAttribute('aria-expanded', 'false');
  });

  it('keeps the reply ahead of its saved card, exposes failures and preserves genuine thinking', () => {
    const message = {
      id: 'answer', role: 'assistant' as const, content: '建议提前签到并补齐座椅。',
      thinkingContent: '[thoughtSignature]',
      swarmProgress: {
        batchId: 'swarm:0123456789abcdef0123456789abcdef', seq: 4,
        items: [{ label: '', state: 'failed' as const }, { label: '物资', state: 'cancelled' as const }],
      },
    };
    const { rerender } = render(<MessageItem message={message} />);
    const toggle = screen.getByRole('button', { name: /子代理任务.*已完成 0\/2.*失败 1.*已取消 1/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    const reply = screen.getByText(message.content);
    expect(reply.compareDocumentPosition(toggle) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    fireEvent.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(within(screen.getByText('子任务 1').closest('li')!).getByText('失败')).toBeVisible();
    expect(within(screen.getByText('物资').closest('li')!).getByText('已取消')).toBeVisible();
    expect(screen.queryByText('思考过程')).not.toBeInTheDocument();
    rerender(<MessageItem message={{ ...message, thinkingContent: '保留原文 [thoughtSignature]' }} />);
    fireEvent.click(screen.getByRole('button', { name: '思考过程' }));
    expect(screen.getByText('保留原文 [thoughtSignature]')).toBeVisible();
  });

  it('places bound jobs below the streaming reply, hides the synthetic tool, and keeps the panel link available', () => {
    const jobId = '01JZMXVWSN8Y2GTP5M3D7EJH1N';
    const call: UiToolCall = {
      ...createSampleToolCalls()[0]!, name: 'background_jobs', status: 'running', jobIds: [jobId],
    };
    useAppStore.setState({ jobs: [], isInspectorOpen: false, inspectorTab: 'files' });
    render(<ChatView {...createChatProps()} isTurnRunning streamingContent="已经派单。" toolCalls={[call]} />);
    const card = screen.getByTestId('background-job-card');
    const toggle = within(card).getByRole('button', { name: /后台作业.*待同步/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(screen.getByText('已经派单。').compareDocumentPosition(card) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(screen.queryByText('background_jobs')).not.toBeInTheDocument();
    act(() => useAppStore.setState({ jobs: [{ jobId, status: 'Running' }] }));
    expect(toggle).toHaveTextContent('运行中');
    fireEvent.click(within(card).getByRole('button', { name: '打开作业面板' }));
    expect(useAppStore.getState().inspectorTab).toBe('jobs');
    expect(useAppStore.getState().isInspectorOpen).toBe(true);
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
  });

  it('tracks only the jobs bound to the original message and exposes waiting and recovery details on demand', () => {
    const idA = '01JZMXVWSN8Y2GTP5M3D7EJH1N';
    const idB = '01JZMXVWSN8Y2GTP5M3D7EJH1P';
    useAppStore.setState({ jobs: [
      { jobId: idA, status: 'Queued', taskId: '解析文件' },
      { jobId: idB, status: 'FailedRecoveryNeeded', taskId: '复核金额', recoveryReason: '恢复检查点' },
      { jobId: 'other', status: 'Cancelled' },
    ] });
    render(<MessageItem message={{ id: 'old-reply', role: 'assistant', content: '收到。', jobIds: [idA, idB] }} />);
    const card = screen.getByTestId('background-job-card');
    const toggle = within(card).getByRole('button', { name: /后台作业.*需恢复.*排队中/ });
    expect(toggle).not.toHaveTextContent('已取消');
    expect(within(card).queryByText('复核金额')).not.toBeInTheDocument();
    act(() => useAppStore.setState({ jobs: [
      { jobId: idA, status: 'WaitingUser', waitingReason: '等待审核附件' },
      { jobId: idB, status: 'Failed', recoveryNeeded: true, recoveryReason: '恢复检查点' },
    ] }));
    expect(toggle).toHaveTextContent('待审批');
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(toggle);
    expect(within(card).getByText('恢复检查点')).toBeVisible();
    expect(within(card).getByText('等待审核附件')).toBeVisible();
    fireEvent.click(toggle);
    act(() => useAppStore.setState({ jobs: [
      { jobId: idB, status: 'Cancelled' }, { jobId: idA, status: 'Completed' },
    ] }));
    expect(toggle).toHaveTextContent('已取消');
    expect(toggle).toHaveTextContent('已完成');
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
  });

  it('shows the human task name and the worker conclusion with local-only formatting inside bounded details', () => {
    const jobId = '01JZMXVWSN8Y2GTP5M3D7EJH1N';
    const result = '**找到 3 个文件。**\n\n<img src="https://example.org/tracker.png"> ![asset](https://example.org/item.png)';
    useAppStore.setState({ jobs: [{
      jobId, status: 'Completed', displayTitle: '临时目录核查', resultExcerpt: result, taskId: jobId,
      latestMessage: 'ExploreWorker used 4 tools.', summary: 'Technical summary',
    }] });
    render(<MessageItem message={{ id: 'reply-with-result', role: 'assistant', content: '已安排核查。', jobIds: [jobId] }} />);
    const card = screen.getByTestId('background-job-card');
    const toggle = within(card).getByRole('button', { name: /临时目录核查.*已完成/ });
    expect(within(card).queryByText(/找到 3 个文件/)).not.toBeInTheDocument();
    fireEvent.click(toggle);
    expect(within(card).getByText('找到 3 个文件。').tagName).toBe('STRONG');
    expect(within(card).queryByRole('img')).not.toBeInTheDocument();
    expect(within(card).queryByText('ExploreWorker used 4 tools.')).not.toBeInTheDocument();
    expect(within(card).getByRole('list')).toHaveClass('h-32', 'overflow-y-auto');
  });

  it('keeps the turn error notice without creating a tool history message', () => {
    const store = useAppStore.getState();

    store.applySseEvent({
      id: 9,
      event: 'tool_started',
      data: { callId: 'c-err', name: 'run_shell' },
    });
    store.applySseEvent({
      id: 10,
      event: 'task_status',
      data: { type: 'tool_result', callId: 'c-err', name: 'run_shell', success: false, result: 'process failed' },
    });
    expect(useAppStore.getState().isTurnRunning).toBe(true);
    expect(useAppStore.getState().toolCalls).toHaveLength(1);
    store.applySseEvent({
      id: 11,
      event: 'error',
      data: { message: '模型调用失败' },
    });

    const afterError = useAppStore.getState();
    expect(afterError.isTurnRunning).toBe(false);
    expect(afterError.toolCalls).toEqual([]);
    expect(afterError.messages).toEqual([]);
    expect(afterError.turnNotice).toBe('模型调用失败');
  });

  it('clears cancelled tools without creating a tool history message', () => {
    const store = useAppStore.getState();
    store.applySseEvent({
      id: 20, event: 'tool_started', data: { callId: 'c-cancel', name: 'computer_act' },
    });
    store.applySseEvent({ id: 21, event: 'done', data: { source: 'cancelled' } });
    const state = useAppStore.getState();
    expect(state.toolCalls).toEqual([]);
    expect(state.messages).toEqual([]);
    expect(state.turnNotice).toBe('本回合已取消。');
  });

  it('shows background tool activity in the jobs sidebar without altering the foreground turn', () => {
    const store = useAppStore.getState();
    const runningJob = { jobId: 'job-1', taskId: 'T1', status: 'Running', latestMessage: '上一次失败' };
    store.setJobs([runningJob]);

    function RunningJobViews() {
      const jobs = useAppStore((state) => state.jobs);
      return (
        <>
          <ChatView {...createChatProps()} isTurnRunning={false} />
          <JobsPanel auth={null} sessionId="sess-tool-test" jobs={jobs} verificationReceipts={{}}
            executionBackend="Local" onVerifyJob={vi.fn()} onJobsMutated={vi.fn()} />
        </>
      );
    }
    render(<RunningJobViews />);
    expect(screen.getByText('作业正在运行，等待工具活动…')).toBeVisible();
    expect(screen.queryByText('上一次失败')).not.toBeInTheDocument();

    act(() => store.applySseEvent({
      id: 1, event: 'tool_call',
      data: { type: 'tool_call', jobId: 'job-1', taskId: 'T1', name: 'ivilson_read', callId: 'bg' },
    }));
    expect(screen.getByText('正在调用 ivilson_read')).toBeVisible();
    expect(useAppStore.getState().isTurnRunning).toBe(false);
    expect(useAppStore.getState().toolCalls).toEqual([]);

    act(() => {
      store.applySseEvent({ id: 2, event: 'tool_call', data: { type: 'tool_call', name: 'ivilson_read', callId: 'chat' } });
      store.applySseEvent({
        id: 3, event: 'task_status',
        data: { type: 'tool_result', jobId: 'job-1', name: 'ivilson_read', success: true, result: 'private output' },
      });
      store.setJobs([runningJob]);
    });
    expect(screen.getByText('最近完成 · ivilson_read')).toBeVisible();
    expect(screen.queryByText('private output')).not.toBeInTheDocument();
    expect(useAppStore.getState().toolCalls[0]?.status).toBe('called');

    act(() => store.applySseEvent({
      id: 4, event: 'error',
      data: { error: 'runtime_error', message: 'background error details', jobId: 'job-1' },
    }));
    expect(screen.getByText('作业遇到运行错误，等待最终结果…')).toBeVisible();
    expect(useAppStore.getState().isTurnRunning).toBe(true);
    expect(useAppStore.getState().turnNotice).toBeNull();

    act(() => store.setJobs([{ ...runningJob, status: 'Failed', latestMessage: '本次作业失败' }]));
    expect(screen.getByText('本次作业失败')).toBeVisible();
    expect(screen.queryByText('作业遇到运行错误，等待最终结果…')).not.toBeInTheDocument();
    expect(useAppStore.getState().jobActivity).toEqual({});
  });

  it('shows the latest shell checkpoint inside a collapsed daily reply', () => {
    const tool: UiToolCall = {
      ...createSampleToolCalls()[1]!,
      status: 'running',
      outputStdout: '证书已签发\n正在等待 HTTPS 就绪',
    };
    render(<ChatView {...createChatProps()} workMode="Daily" isTurnRunning toolCalls={[tool]} />);
    const reply = screen.getByTestId('streaming-assistant-reply');
    expect(within(reply).getByText('正在等待 HTTPS 就绪')).toBeVisible();
    expect(within(reply).queryByText('证书已签发')).not.toBeInTheDocument();
    fireEvent.click(within(reply).getByRole('button', { name: /运行命令/ }));
    expect(within(reply).getByText(/证书已签发/)).toBeVisible();
  });

  it('shows friendly tool names with distinct icons and preserves the raw name on hover', () => {
    const examples = [
      ['run_shell', '运行命令', 'terminal'],
      ['browser_navigate', '打开网页', 'globe'],
      ['computer_screenshot', '屏幕截图', 'camera'],
      ['ivilson_read', '读取文件', 'file-text'],
      ['mcp__example__verify', 'mcp__example__verify', 'plug'],
    ] as const;
    const toolCalls = examples.map(([name]) => ({ ...createSampleToolCalls()[0]!, key: name, name, status: 'running' as const }));
    render(<ChatView {...createChatProps()} isTurnRunning toolCalls={toolCalls} />);
    const reply = screen.getByTestId('streaming-assistant-reply');
    for (const [name, label, icon] of examples) {
      const row = within(reply).getByRole('button', { name: `${label} 运行中` });
      expect(row).toHaveAttribute('title', name);
      expect(row.querySelector(`svg.lucide-${icon}[aria-hidden="true"]`)).toBeInTheDocument();
    }
  });

  it('renders pending and running tools inside the streaming reply and removes them when finished', () => {
    const toolCalls: UiToolCall[] = [
      ...createSampleToolCalls(),
      { ...createSampleToolCalls()[0]!, key: 'in-flight', name: 'computer_act', status: 'running', outputStdout: '正在检查窗口' },
      { ...createSampleToolCalls()[0]!, key: 'asked', name: 'computer_screen_info', status: 'called' },
      { ...createSampleToolCalls()[0]!, key: 'failed', name: 'computer_screenshot', status: 'failed', outputStderr: 'capture failed' },
    ];
    const baseProps = { ...createChatProps(), toolCalls, workMode: 'Daily' as const, streamingContent: '正文保持原位' };

    const { rerender } = render(<ChatView {...baseProps} isTurnRunning={true} />);
    expect(screen.queryByTitle('ivilson_read')).not.toBeInTheDocument();
    expect(screen.queryByTitle('run_shell')).not.toBeInTheDocument();
    const bubble = screen.getByTestId('streaming-assistant-reply');
    const reply = within(bubble).getByText('正文保持原位');
    const runningTool = within(bubble).getByRole('button', { name: /操作桌面/ });
    expect(runningTool).toBeVisible();
    expect(runningTool).toHaveAttribute('title', 'computer_act');
    expect(runningTool.querySelector('.lucide-mouse-pointer-2')).toBeInTheDocument();
    fireEvent.click(runningTool);
    expect(within(bubble).getByText('正在检查窗口')).toBeVisible();
    expect(within(bubble).getByText('查看屏幕')).toBeVisible();
    expect(screen.queryByTestId('turn-tool-dock')).not.toBeInTheDocument();
    expect(screen.queryByText('屏幕截图')).not.toBeInTheDocument();
    expect(screen.queryByText('capture failed')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /工具历史/ })).not.toBeInTheDocument();

    const finished = toolCalls.map((tool) => ({ ...tool, status: 'completed' as const }));
    rerender(<ChatView {...baseProps} toolCalls={finished} isTurnRunning={true} />);
    expect(screen.queryByText('操作桌面')).not.toBeInTheDocument();
    expect(screen.queryByText('查看屏幕')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /工具历史/ })).not.toBeInTheDocument();

    rerender(<ChatView {...baseProps} toolCalls={[...finished, { ...toolCalls[2]!, key: 'next', name: 'next_tool' }]} isTurnRunning />);
    expect(within(bubble).getByText('next_tool')).toBeVisible();
    expect(screen.getByText('正文保持原位')).toBe(reply);
    rerender(<ChatView {...baseProps} isTurnRunning={false} />);
    expect(screen.queryByTitle('ivilson_read')).not.toBeInTheDocument();
    expect(screen.queryByText('操作桌面')).not.toBeInTheDocument();
  });
});
