import React, { useState } from 'react';
import { parseStdioServers } from './mcpStdio';

const field = 'mt-1 w-full rounded-lg border border-slate-700 bg-slate-950 px-3 py-1.5 font-mono text-xs text-slate-100';
const smallButton = 'rounded-lg border border-slate-700 px-3 py-1.5 text-xs text-slate-200 hover:bg-slate-800';

export function StdioFields({ initialCommand = '', onName }: {
  initialCommand?: string;
  onName?: (name: string) => void;
}) {
  const [source, setSource] = useState('');
  const [servers, setServers] = useState<ReturnType<typeof parseStdioServers>>([]);
  const [error, setError] = useState('');
  const [command, setCommand] = useState(initialCommand);
  const [args, setArgs] = useState('');
  const [env, setEnv] = useState('');
  const [cwd, setCwd] = useState('');
  const [trusted, setTrusted] = useState(false);

  const apply = ({ name, config }: (typeof servers)[number]) => {
    setCommand(config.command);
    setArgs(JSON.stringify(config.args));
    setEnv(JSON.stringify(config.env));
    setCwd(config.cwd ?? '');
    setTrusted(false);
    if (name) onName?.(name);
    setSource('');
    setServers([]);
    setError('');
  };

  const load = (text: string) => {
    setError('');
    setServers([]);
    setTrusted(false);
    try {
      const entries = parseStdioServers(text);
      if (entries.length === 1) apply(entries[0]!);
      else setServers(entries);
    } catch (err) {
      setError((err as Error).message);
    }
  };

  return (
    <div className="space-y-3 text-xs text-slate-300 md:col-span-2">
      <details className="rounded-lg border border-slate-700 px-3 py-2">
        <summary className="cursor-pointer text-indigo-300">导入 MCP JSON 文件或粘贴配置</summary>
        <p className="mt-2 text-slate-400">支持 mcpServers、servers 或单个服务。每次导入一个，只读取 command、args、env 和 cwd。</p>
        <textarea aria-label="MCP JSON 配置" className={field} rows={3} spellCheck={false}
          placeholder='{"mcpServers":{"demo":{"command":"node","args":["/path/server.js"]}}}'
          value={source} onChange={(e) => { setSource(e.target.value); setServers([]); setError(''); }} />
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <button type="button" className={smallButton} onClick={() => load(source)}>解析配置</button>
          <label className={`${smallButton} cursor-pointer focus-within:ring-2 focus-within:ring-indigo-400`}>
            选择 JSON 文件
            <input type="file" accept=".json,application/json" aria-label="选择 MCP JSON 文件" className="sr-only"
              onChange={async (e) => {
                const file = e.target.files?.[0];
                e.target.value = '';
                if (!file) return;
                setTrusted(false);
                setServers([]);
                if (file.size > 262144) { setError('请选择不超过 256 KiB 的配置文件。'); return; }
                try { load(await file.text()); } catch { setError('无法读取配置文件。'); }
              }} />
          </label>
        </div>
        {servers.length > 0 && <div className="mt-2 flex flex-wrap items-center gap-2">
          选择服务
          {servers.map((server) => <button key={server.name} type="button" className={smallButton}
            onClick={() => apply(server)}>{server.name}</button>)}
        </div>}
        {error && <p role="alert" className="mt-2 text-rose-300">{error}</p>}
      </details>
      <div className="grid gap-3 md:grid-cols-2" onChange={() => setTrusted(false)}>
        <label>启动命令
          <input required name="command" className={field} placeholder="npx、uvx 或程序绝对路径" value={command}
            onChange={(e) => setCommand(e.target.value)} />
        </label>
        <label>工作目录（可选）
          <input name="cwd" className={field} placeholder="绝对路径，默认使用用户主目录" value={cwd}
            onChange={(e) => setCwd(e.target.value)} />
        </label>
        <label>参数（JSON 数组）
          <textarea name="args" className={field} rows={2} spellCheck={false} placeholder='["-y","example-mcp-server"]'
            value={args} onChange={(e) => setArgs(e.target.value)} />
        </label>
        <label>环境变量（JSON 对象）
          <textarea name="env" className={field} rows={2} autoComplete="off" spellCheck={false} placeholder='{"API_KEY":"…"}'
            value={env} onChange={(e) => setEnv(e.target.value)} />
        </label>
      </div>
      <label className="flex items-start gap-2 leading-5 text-amber-200">
        <input required name="trusted" type="checkbox" className="mt-1" checked={trusted} onChange={(e) => setTrusted(e.target.checked)} />
        我信任此命令及参数。发现工具和调用时，程序将以本机用户权限运行，可能安装依赖、读写文件或联网。
      </label>
    </div>
  );
}
