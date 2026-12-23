import React from 'react';

export function ModelContextWindow({ tokens }: { tokens?: number | string | null }): React.ReactElement {
  const window = Number(tokens);
  return (
    <div className="flex flex-wrap items-baseline gap-x-2 text-slate-300">
      <span>模型上下文窗口</span>
      <span className="text-slate-400">
        {window > 0 ? `${window.toLocaleString()} tokens（自动获取）` : '尚未获取，暂用预设压缩预算'}
      </span>
    </div>
  );
}
