import type { CreateBusinessPluginRequest } from '@shared/ipc';

type Launch = NonNullable<CreateBusinessPluginRequest['stdio']>;
type Server = { name: string; config: Omit<Launch, 'trusted'> };

function record(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function parseJson(text: string, label: string): unknown {
  if (text.length > 262144) throw new Error('配置过大，请仅导入需要的 MCP 服务。');
  try {
    return JSON.parse(text);
  } catch {
    throw new Error(`${label}不是有效的 JSON，请检查引号和逗号。`);
  }
}

function validate(config: unknown): Server['config'] {
  if (!record(config) || typeof config.command !== 'string' || !config.command.trim() ||
      /[\r\n\0]/.test(config.command) || config.url != null || config.disabled || (config.type != null && config.type !== 'stdio')) {
    throw new Error('请选择含 command 的本机 stdio 服务。');
  }
  const args = config.args ?? [];
  const env = config.env ?? {};
  const cwd = config.cwd ?? config.workingDirectory;
  if (!Array.isArray(args) || !args.every((arg) => typeof arg === 'string')) {
    throw new Error('参数应为 JSON 字符串数组。');
  }
  if (!record(env) || Object.entries(env).some(([k, v]) => !k.trim() || k.includes('=') || typeof v !== 'string')) {
    throw new Error('环境变量应为 JSON 对象，变量名和变量值须为字符串。');
  }
  if (cwd != null && typeof cwd !== 'string') throw new Error('工作目录应为字符串。');
  return { command: config.command.trim(), args, env: env as Record<string, string>, cwd: cwd?.trim() || null };
}

// Only copy launch fields. A config file can never opt itself into local execution.
export function parseStdioServers(text: string): Server[] {
  const root = parseJson(text, 'MCP 配置');
  if (!record(root)) throw new Error('请导入 MCP JSON 对象。');
  const entries = root.mcpServers ?? root.servers;
  if (entries == null) return [{ name: '', config: validate(root) }];
  if (!record(entries)) throw new Error('服务列表应为 JSON 对象。');
  const servers = Object.entries(entries)
    .filter(([, value]) => record(value) && value.command != null && !value.disabled && !value.url &&
      (value.type == null || value.type === 'stdio'))
    .map(([name, value]) => ({ name, config: validate(value) }));
  if (!servers.length) throw new Error('未找到可用的 stdio 服务，请检查 command 和 disabled。');
  return servers;
}

export function readStdioForm(form: HTMLFormElement): Launch {
  const data = new FormData(form);
  if (!data.has('trusted')) throw new Error('请先核对并信任启动配置。');
  return {
    ...validate({
      command: data.get('command'),
      args: parseJson(String(data.get('args') || '[]'), '参数'),
      env: parseJson(String(data.get('env') || '{}'), '环境变量'),
      cwd: data.get('cwd'),
    }),
    trusted: true,
  };
}
