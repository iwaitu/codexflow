import React, { useState } from 'react';
import type { ModelChoice } from '@shared/ipc';

export function ComposerModelPicker({ model, models, disabled, loading, error, onChange, onRefresh }: {
  model?: string | null; models: ModelChoice[]; disabled: boolean; loading: boolean; error?: string;
  onChange: (model: string) => Promise<void>; onRefresh: () => void;
}): React.ReactElement {
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  return <div className="relative flex min-w-0 items-center gap-1">
    <select aria-label="切换模型" title={failure ?? error ?? '选择用于后续请求的模型（全局设置）'}
      value={model ?? ''} disabled={disabled || saving || loading || models.length === 0}
      className="max-w-[200px] truncate rounded-lg bg-transparent py-1 pl-1 pr-4 text-xs text-slate-300 hover:bg-slate-800 disabled:opacity-50"
      onChange={e => {
        const value = e.target.value; setSaving(true); setFailure(null);
        void onChange(value).catch(e => setFailure(e instanceof Error ? e.message : '模型切换失败。')).finally(() => setSaving(false));
      }}>
      {!model && <option value="">{loading ? '读取模型中…' : '选择模型'}</option>}
      {model && !models.some(m => m.id === model) && <option value={model}>{model}</option>}
      {models.map(m => <option key={m.id} value={m.id}>{m.label}</option>)}
    </select>
    <button type="button" aria-label="刷新模型列表" title={error ?? '刷新模型列表'} disabled={disabled || loading || saving}
      onClick={onRefresh} className="rounded px-1 text-slate-400 hover:text-white disabled:opacity-40">↻</button>
    {(failure || error) && <span role="alert" className="absolute bottom-9 left-0 z-20 w-64 rounded-lg border border-rose-800 bg-slate-950 p-2 text-xs text-rose-300">{failure || error}</span>}
  </div>;
}
