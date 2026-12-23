import React from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ChatGptConnectionState, DesktopBridge } from '../../src/shared/ipc';
import { ChatGptConnectionPanel } from '../../src/renderer/components/ChatGptConnectionPanel';
import { ComposerModelPicker } from '../../src/renderer/components/ComposerModelPicker';

const empty: ChatGptConnectionState = { activeAccountId: null, signingIn: false, error: null, accounts: [] };
function bridge(overrides: Partial<DesktopBridge>) {
  Object.defineProperty(window, 'codexflow', { configurable: true, value: overrides });
}
afterEach(() => vi.useRealTimers());

describe('ChatGPT subscription connection', () => {
  it('opens login through the trusted bridge and refreshes metadata when authorization finishes', async () => {
    const onUpdated = vi.fn();
    const connection = vi.fn().mockResolvedValue({ ok: true, data: empty });
    bridge({ chatGptConnection: connection });
    render(<ChatGptConnectionPanel authMode="ApiKey" disabled={false} onUpdated={onUpdated} />);
    await waitFor(() => expect(connection).toHaveBeenCalledWith('status'));
    connection.mockResolvedValueOnce({ ok: true, data: { ...empty, signingIn: true } });
    fireEvent.click(screen.getByRole('button', { name: 'Continue with ChatGPT' }));
    await screen.findByText(/请在系统浏览器中完成登录/);
    expect(connection).toHaveBeenCalledWith('login', undefined);
    connection.mockResolvedValue({ ok: true, data: { ...empty, activeAccountId: 'account', accounts: [
      { id: 'account', label: 'user@example.test', connected: true, planEnabled: true },
    ] } });
    await waitFor(() => expect(onUpdated).toHaveBeenCalled(), { timeout: 3000 });
    expect(screen.getByText(/已连接 · 已授权订阅/)).toBeInTheDocument();
  });

  it('keeps a declined plan authorization visible and offers explicit API key selection', async () => {
    const connection = vi.fn().mockResolvedValue({ ok: true, data: { ...empty, activeAccountId: 'account', accounts: [
      { id: 'account', label: 'user@example.test', connected: true, planEnabled: false },
    ] } });
    const update = vi.fn().mockResolvedValue({ ok: true });
    const onUpdated = vi.fn();
    bridge({ chatGptConnection: connection, updateModelSettings: update });
    render(<ChatGptConnectionPanel authMode="ChatGPT" disabled={false} onUpdated={onUpdated} />);
    await screen.findByText(/已登录 · 尚未授权订阅/);
    expect(update).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '使用 API Key 连接' }));
    await waitFor(() => expect(onUpdated).toHaveBeenCalled());
    expect(update).toHaveBeenCalledWith({ authMode: 'ApiKey' });
  });
});

describe('composer model picker', () => {
  const models = [{ id: 'model-a', label: 'Model A' }, { id: 'model-b', label: 'Model B' }];
  it('persists selection and shows provider failures without changing the confirmed model', async () => {
    const onChange = vi.fn().mockRejectedValue(new Error('该账号暂时无法使用此模型。'));
    render(<ComposerModelPicker model="model-a" models={models} disabled={false} loading={false}
      onChange={onChange} onRefresh={vi.fn()} />);
    fireEvent.change(screen.getByRole('combobox', { name: '切换模型' }), { target: { value: 'model-b' } });
    await screen.findByRole('alert');
    expect(onChange).toHaveBeenCalledWith('model-b');
    expect(screen.getByRole('combobox')).toHaveValue('model-a');
    expect(screen.getByRole('alert')).toHaveTextContent('该账号暂时无法使用此模型。');
  });

  it('prevents competing switches while saving and disables switching during a running turn', async () => {
    let resolve!: () => void;
    const onChange = vi.fn(() => new Promise<void>(done => { resolve = done; }));
    const { rerender } = render(<ComposerModelPicker model="model-a" models={models} disabled={false}
      loading={false} onChange={onChange} onRefresh={vi.fn()} />);
    fireEvent.change(screen.getByRole('combobox'), { target: { value: 'model-b' } });
    expect(screen.getByRole('combobox')).toBeDisabled();
    await act(async () => resolve());
    rerender(<ComposerModelPicker model="model-b" models={models} disabled loading={false}
      onChange={onChange} onRefresh={vi.fn()} />);
    expect(screen.getByRole('combobox')).toBeDisabled();
  });
});
