import { describe, expect, it } from 'vitest';
import { toChatMessages } from '../../src/renderer/lib/sessionRecovery';
import { parseSwarmOutput, readSwarmHistory } from '../../src/renderer/lib/swarmProgress';
import { useAppStore } from '../../src/renderer/stores/useAppStore';

const batchId = 'swarm:0123456789abcdef0123456789abcdef';
const tool = 'swarm_delegate';
const output = (seq: number, first: string, second: string) => JSON.stringify({
  kind: 'swarm_progress', version: 1, seq,
  items: [{ label: '时间核对', state: first }, { label: '物资核对', state: second }],
});

describe('daily swarm progress', () => {
  it('keeps each update on the model call and the completed turn, including cancellation and late delivery', () => {
    const store = useAppStore.getState();
    store.startNewConversation('swarm-test');
    const emit = (seq: number, first: string, second: string) => store.applySseEvent({
      event: 'tool_output', data: { tool, commandTaskId: batchId, stdout: output(seq, first, second), throttled: false },
    });
    store.appendOptimisticUserMessage('复核草稿');
    store.applySseEvent({ event: 'tool_call', data: { type: 'tool_call', name: tool, callId: 'model-1' } });
    store.applySseEvent({ event: 'tool_started', data: { type: 'tool_started', name: tool, callId: 'model-1' } });
    emit(1, 'running', 'running');
    emit(2, 'completed', 'running');
    emit(1, 'running', 'running');
    emit(2, 'completed', 'running');
    expect(useAppStore.getState().toolCalls).toHaveLength(1);
    expect(useAppStore.getState().toolCalls[0]).toMatchObject({
      callId: 'model-1', swarmProgress: { seq: 2, items: [{ state: 'completed' }, { state: 'running' }] },
    });
    store.applySseEvent({ event: 'done', data: { type: 'done', source: 'cancelled' } });
    store.appendOptimisticUserMessage('第二轮普通回复');
    emit(3, 'completed', 'completed');
    expect(useAppStore.getState().toolCalls).toEqual([]);
    expect(useAppStore.getState().messages[1]?.swarmProgress?.items.map((item) => item.state))
      .toEqual(['completed', 'cancelled']);
  });

  it('recovers the newest structured output from its own assistant history, independently of large or broken results', () => {
    const history = JSON.stringify({
      results: [{ Result: 'x'.repeat(32000), Truncated: true }],
      outputs: [3, 1, 2].map((seq) => ({
        Tool: tool, CommandTaskId: batchId, Stdout: output(seq, 'completed', seq === 3 ? 'failed' : 'running'),
      })),
    });
    const messages = toChatMessages([
      { id: 'a1', role: 'assistant', content: '', toolCallResult: history },
      { id: 'a2', role: 'assistant', content: '普通回复', toolCallResult: '{' },
    ]);
    expect(messages[0]?.swarmProgress).toMatchObject({ batchId, seq: 3, items: [{ state: 'completed' }, { state: 'failed' }] });
    expect(messages[1]?.swarmProgress).toBeUndefined();
    expect(parseSwarmOutput('run_shell', batchId, output(3, 'completed', 'failed'))).toBeUndefined();
    expect(parseSwarmOutput(tool, 'wrong', output(3, 'completed', 'failed'))).toBeUndefined();
  });

  it('does not attach the finishing batch to a different conversation selected during execution', () => {
    const store = useAppStore.getState();
    store.startNewConversation('swarm-owner');
    store.appendOptimisticUserMessage('复核通知');
    store.applySseEvent({ event: 'tool_output', data: {
      tool, commandTaskId: batchId, stdout: output(1, 'running', 'running'), throttled: false,
    } });
    store.setActiveConversation('separate-history');
    expect(useAppStore.getState().turnConversationId).toBe('swarm-owner');
    store.applySseEvent({ event: 'tool_output', data: {
      tool, commandTaskId: batchId, stdout: output(3, 'completed', 'completed'), throttled: false,
    } });
    store.applySseEvent({ event: 'done', data: { type: 'done', source: 'runtime' } });
    expect(useAppStore.getState().messages.some((message) => message.role === 'assistant')).toBe(false);
    expect(useAppStore.getState().toolCalls).toEqual([]);
  });

  it('derives legacy status only from a valid complete A2A batch', () => {
    const replies = ['COMPLETED', 'FAILED'].map((state, index) => ({
      jsonrpc: '2.0', result: { task: { id: `id-${index}`, status: { state: `TASK_STATE_${state}` } } },
    }));
    const legacy = (truncated: boolean) => JSON.stringify({
      results: [{ ToolName: tool, Success: true, Result: JSON.stringify(replies), Truncated: truncated }],
    });
    expect(readSwarmHistory(legacy(false))?.items).toEqual([{ label: '', state: 'completed' }, { label: '', state: 'failed' }]);
    expect(readSwarmHistory(legacy(true))).toBeUndefined();
  });
});
