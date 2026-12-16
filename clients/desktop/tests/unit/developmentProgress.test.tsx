import React from 'react';
import { render, screen } from '@testing-library/react';
import { expect, it, vi } from 'vitest';
import { ChatView } from '../../src/renderer/components/ChatView';
import { useAppStore } from '../../src/renderer/stores/useAppStore';

it('keeps live session work after streaming and uses the latest matching plan attempt only', () => {
  const plan = {
    goal: '修复部署', version: '2', markdownHash: 'hash', planArtifactId: 'p', status: 'Executing',
    hostRefusal: null, markdown: '', updatedAtUtc: '', tasks: ['构建', '上线'].map((title, i) => ({
      title, id: String(i), status: 'Pending', dependencies: [], taskType: '', description: '', resultNotes: null,
    })),
  };
  const base = { sessionId: 's', taskId: '1', planArtifactId: 'p', planVersion: '2', planHash: 'hash' };
  const jobs = [
    { ...base, jobId: 'other', sessionId: 'x', status: 'Running', displayTitle: '其他会话' },
    { ...base, jobId: 'old', planVersion: '1', status: 'Completed' },
    { ...base, jobId: 'retry', status: 'Running', displayTitle: '部署服务', progress: 42 },
    { ...base, jobId: 'first', status: 'Failed' },
    { ...base, jobId: 'build', taskId: '0', status: 'Completed' },
  ];
  useAppStore.getState().setJobs(jobs);
  const view = (workMode: 'Daily' | 'Development', streamingContent = '') => (
    <ChatView sessionId="s" conversationId={null} messages={[]} streamingContent={streamingContent}
      streamingThinking="" isThinkingStreaming={false} isTurnRunning={!!streamingContent}
      toolCalls={[]} pendingApprovals={[]} controlPlaneAvailable workMode={workMode}
      executionPlan={plan} jobs={jobs} hasCurrentPlan onApprovalResolved={vi.fn()} onSwitchManaged={vi.fn()} />
  );
  const { rerender, unmount } = render(view('Development', '准备上线'));
  expect(screen.getByText('修复部署')).toBeTruthy();
  expect(screen.getByRole('progressbar').getAttribute('aria-valuenow')).toBe('1');
  expect(screen.getByText('运行中')).toBeTruthy();
  rerender(view('Development'));
  expect(screen.getByText('部署服务')).toBeTruthy();
  expect(screen.getByText(/42%/)).toBeTruthy();
  expect(screen.queryByText('其他会话')).toBeNull();
  rerender(view('Daily'));
  expect(screen.queryByLabelText('开发进度')).toBeNull();
  unmount();
  useAppStore.getState().setJobs([]);
});
