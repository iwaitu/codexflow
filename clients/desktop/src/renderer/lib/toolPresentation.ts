import {
  Bot, CalendarClock, Camera, ClipboardList, CodeXml, Download, FilePenLine,
  FileText, FlaskConical, FolderOpen, GitBranch, Globe, Hand, Layers,
  Monitor, MousePointer2, Package, Plug, ScanSearch, Search, Terminal,
  Wrench, type LucideIcon,
} from 'lucide-react';

type ToolPresentation = readonly [icon: LucideIcon, zh: string, en: string];

const shell: ToolPresentation = [Terminal, '运行命令', 'Run command'];
const readFile: ToolPresentation = [FileText, '读取文件', 'Read file'];
const listFiles: ToolPresentation = [FolderOpen, '查看目录', 'Browse folder'];
const searchFiles: ToolPresentation = [Search, '搜索文件', 'Search files'];
const editFile: ToolPresentation = [FilePenLine, '编辑文件', 'Edit file'];
const handoff: ToolPresentation = [Hand, '请求人工接管', 'Request takeover'];

const presentations = new Map<string, ToolPresentation>([
  ['run_shell', shell],
  ['exec_cmd', shell],
  ['run_command', shell],
  ['exec_code', [CodeXml, '执行代码', 'Run code']],
  ['execute_code_task', [CodeXml, '执行代码任务', 'Run code task']],
  ['run_tests', [FlaskConical, '运行测试', 'Run tests']],
  ['browser_navigate', [Globe, '打开网页', 'Open web page']],
  ['browser_snapshot', [ScanSearch, '检查网页', 'Inspect web page']],
  ['browser_screenshot', [Camera, '网页截图', 'Capture web page']],
  ['browser_act', [MousePointer2, '操作网页', 'Interact with web page']],
  ['browser_tabs', [Layers, '管理浏览器标签', 'Manage browser tabs']],
  ['browser_evaluate', [CodeXml, '执行网页脚本', 'Run browser script']],
  ['browser_request_takeover', handoff],
  ['computer_request_takeover', handoff],
  ['computer_screen_info', [Monitor, '查看屏幕', 'Inspect screen']],
  ['computer_screenshot', [Camera, '屏幕截图', 'Capture screenshot']],
  ['computer_act', [MousePointer2, '操作桌面', 'Interact with desktop']],
  ['web_search', [Search, '搜索网页', 'Search the web']],
  ['fetch_webpage', [Globe, '读取网页', 'Read web page']],
  ['ivilson_ls', listFiles],
  ['list_authorized_directory', listFiles],
  ['list_workspace', [FolderOpen, '查看工作区', 'Browse workspace']],
  ['ivilson_read', readFile],
  ['read_file', readFile],
  ['hs_read', readFile],
  ['glob', searchFiles],
  ['search_file_index', searchFiles],
  ['search_in_files', [Search, '搜索文件内容', 'Search file contents']],
  ['edit_file', editFile],
  ['ivilson_smart_patch', editFile],
  ['apply_patch', [FilePenLine, '应用补丁', 'Apply patch']],
  ['write_file', [FilePenLine, '写入文件', 'Write file']],
  ['create_directory', [FolderOpen, '创建目录', 'Create folder']],
  ['download_artifact', [Download, '下载产物', 'Download artifact']],
  ['git_clone', [GitBranch, '克隆仓库', 'Clone repository']],
  ['spawn_worker', [Bot, '启动子代理', 'Start subagent']],
  ['swarm_delegate', [Bot, '委派子任务', 'Delegate subtasks']],
  ['start_next_task', [ClipboardList, '执行下一项任务', 'Start next task']],
  ['create_session_plan', [ClipboardList, '制定计划', 'Create plan']],
  ['cron_create', [CalendarClock, '创建定时任务', 'Schedule task']],
  ['tool_search', [Search, '查找工具', 'Find tools']],
  ['read_builtin_skill', [Package, '读取 Skill', 'Read skill']],
  ['run_business_skill', [Package, '运行业务 Skill', 'Run business skill']],
  ['list_mcp_resources', [Plug, '查看 MCP 资源', 'Browse MCP resources']],
  ['read_mcp_resource', [Plug, '读取 MCP 资源', 'Read MCP resource']],
]);

export function presentTool(name: string, language: 'zh-CN' | 'en-US') {
  const known = presentations.get(name);
  if (known) {
    const [icon, zh, en] = known;
    return { icon, label: language === 'en-US' ? en : zh };
  }

  const icon = name.startsWith('mcp__') ? Plug
    : name.startsWith('browser_') ? Globe
    : name.startsWith('computer_') ? Monitor
    : name.startsWith('git_') ? GitBranch
    : Wrench;
  return { icon, label: name };
}
