import React, { useCallback, useEffect, useState } from 'react';
import type { ChatGptAction, ChatGptConnectionState } from '@shared/ipc';

export function ChatGptConnectionPanel({ authMode, disabled, onUpdated }: {
  authMode: string; disabled: boolean; onUpdated: () => void;
}): React.ReactElement {
  const [state, setState] = useState<ChatGptConnectionState | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const load = useCallback(async () => {
    const result = await window.codexflow.chatGptConnection('status');
    if (result.ok && result.data) setState(result.data);
  }, []);
  useEffect(() => { if (!disabled) void load().catch(() => setError('无法读取 ChatGPT 连接状态。')); }, [disabled, load]);
  useEffect(() => {
    if (!state?.signingIn) return;
    const timer = window.setInterval(() => {
      void window.codexflow.chatGptConnection('status').then(result => {
        if (result.ok && result.data) {
          setState(result.data);
          if (!result.data.signingIn) onUpdated();
        }
      }).catch(() => setError('无法读取登录结果，请重试。'));
    }, 1500);
    return () => window.clearInterval(timer);
  }, [state?.signingIn, onUpdated]);
  const act = async (action: ChatGptAction, id?: string) => {
    setBusy(true); setError(null);
    try {
      const result = await window.codexflow.chatGptConnection(action, id);
      if (!result.ok || !result.data) throw new Error(result.errorMessage ?? 'ChatGPT 连接操作失败。');
      setState(result.data);
      if (action !== 'login') onUpdated();
    } catch (e) { setError(e instanceof Error ? e.message : 'ChatGPT 连接操作失败。'); }
    finally { setBusy(false); }
  };
  const active = state?.accounts.find(a => a.id === state.activeAccountId);
  const button = 'rounded-lg border border-slate-600 px-3 py-2 text-slate-100 hover:bg-slate-800 disabled:opacity-40';
  return <section aria-label="ChatGPT 订阅连接" className="space-y-3 rounded-xl border border-slate-700 bg-slate-900/60 p-3">
    <div className="font-medium text-slate-100">ChatGPT 订阅</div>
    <p className="text-slate-400">使用 ChatGPT 账号登录并授权订阅额度。可用模型与额度以账号授权为准。</p>
    {active && <p className="text-slate-300">{active.label} · {active.connected ? active.planEnabled ? '已连接 · 已授权订阅' : '已登录 · 尚未授权订阅' : '已退出'}</p>}
    {state && state.accounts.length > 0 && <label className="block text-slate-300">已保存账号
      <select aria-label="ChatGPT 账号" disabled={disabled || busy || state.signingIn} value={state.activeAccountId ?? ''}
        onChange={e => {
          const account = state.accounts.find(a => a.id === e.target.value);
          void act(account?.connected && account.planEnabled ? 'select' : 'login', e.target.value);
        }} className="ml-2 max-w-full rounded bg-slate-950 p-2">
        {!state.activeAccountId && <option value="">选择账号</option>}
        {state.accounts.map((a, i) => <option key={a.id} value={a.id}>{a.label} · {i + 1}{a.connected && a.planEnabled ? '' : ' · 需登录授权'}</option>)}
      </select></label>}
    <div className="flex flex-wrap gap-2">
      <button type="button" className={button} disabled={disabled || busy || state?.signingIn}
        onClick={() => void act('login', state?.activeAccountId ?? undefined)}>Continue with ChatGPT</button>
      {state?.signingIn && <button type="button" className={button} disabled={busy} onClick={() => void act('cancel')}>取消登录</button>}
      {active && <button type="button" className={button} disabled={disabled || busy || state?.signingIn} onClick={() => void act('login')}>添加账号</button>}
      {active?.connected && authMode !== 'ChatGPT' && <button type="button" className={button} disabled={disabled || busy}
        onClick={() => void act('select', active.id)}>使用此订阅</button>}
      {active?.connected && <button type="button" className={button} disabled={disabled || busy} onClick={() => void act('logout')}>退出账号</button>}
      {authMode === 'ChatGPT' && <button type="button" className={button} disabled={disabled || busy || state?.signingIn}
        onClick={() => { setBusy(true); setError(null); void window.codexflow.updateModelSettings({ authMode: 'ApiKey' })
          .then(result => { if (!result.ok) throw new Error(result.errorMessage); onUpdated(); })
          .catch(() => setError('切换 API Key 连接失败。')).finally(() => setBusy(false)); }}>使用 API Key 连接</button>}
      <button type="button" className={button} onClick={() => void window.codexflow.openExternal('https://chatgpt.com/settings/usage')}>查看订阅用量</button>
    </div>
    {state?.signingIn && <p role="status" className="text-sky-300">请在系统浏览器中完成登录，完成后将自动更新。</p>}
    {(error || state?.error) && <p role="alert" className="text-rose-300">{error || state?.error}</p>}
    {active?.connected && !active.planEnabled && <p className="text-amber-300">请重新登录并同意使用 ChatGPT 订阅额度。</p>}
  </section>;
}
