'use strict';
/**
 * Windows-Island Interactive Approval PreToolUse Hook (Example)
 * Bridges Antigravity PreToolUse confirmation events to Windows-Island (http://127.0.0.1:47825/api/approval).
 * - High-risk operations prompt the user directly inside the Dynamic Island ("允许 / 拒绝").
 * - Hard-denied catastrophic commands are always blocked and never sent for approval.
 * - If Windows-Island is closed or unreachable, fails safe to "force_ask" so the host app prompts normally.
 */

const fs = require('fs');
const http = require('http');
const path = require('path');

const ISLAND_HOST = '127.0.0.1';
const ISLAND_PORT = 47825;

function readIslandToken() {
  try {
    const appData = process.env.APPDATA || '';
    if (!appData) return '';
    const tokenPath = path.join(appData, 'IslandWidget', 'mcp_token');
    if (fs.existsSync(tokenPath)) return fs.readFileSync(tokenPath, 'utf8').trim();
  } catch {}
  return '';
}

const DENY_RULES = [
  {
    id: 'deny-disk-wipe',
    label: '磁盘格式化 / 分区破坏',
    pattern: /(^|[\s;|&])(format\s+[a-z]:|diskpart|cipher\s+\/w|dd\s+if=|mkfs\b)/i
  },
  {
    id: 'deny-root-wipe',
    label: '根目录递归删除',
    pattern: /(rm\s+-[a-z]*r[a-z]*f[a-z]*\s+(\/|[a-z]:\\?\s*$)|rd\s+\/s\s+\/q\s+[a-z]:\\\s*$)/i
  }
];

const ASK_RULES = [
  {
    id: 'ask-recursive-delete',
    label: '递归或强制删除文件/目录',
    pattern: /(\brm\s+-[a-z]*[rf]|\bRemove-Item\b.*-(Recurse|Force)|\brd\s+\/s|\brmdir\s+\/s|\bdel\s+\/[sfq])/i
  },
  {
    id: 'ask-git-destructive',
    label: '高危 Git 操作 (push --force / reset --hard)',
    pattern: /\bgit\s+(push\s+.*(--force|-f\b|--force-with-lease)|reset\s+--hard|clean\s+-[a-z]*f|branch\s+-D)/i
  },
  {
    id: 'ask-remote-pipe-exec',
    label: '远程脚本下载并直接执行',
    pattern: /(irm|Invoke-RestMethod|Invoke-WebRequest|curl|wget)\b.*\|\s*(iex|Invoke-Expression|bash|sh|pwsh|powershell)/i
  },
  {
    id: 'ask-system-reg-proc',
    label: '注册表 / 系统服务 / 强制结束进程',
    pattern: /(\breg\s+(add|delete|import)|\btaskkill\s+\/f|\bsc(\.exe)?\s+(delete|stop|config)|\bshutdown\b|\bnetsh\b)/i
  }
];

function extractTarget(toolCall) {
  const name = String(toolCall?.name || '').trim();
  const args = toolCall?.args && typeof toolCall.args === 'object' ? toolCall.args : {};
  if (name === 'run_command') {
    return { toolName: name, target: String(args.CommandLine ?? args.command ?? args.cmd ?? '').trim() };
  }
  const filePath = String(args.Path ?? args.TargetFile ?? args.AbsolutePath ?? args.path ?? '').trim();
  return { toolName: name, target: filePath || JSON.stringify(args).slice(0, 220) };
}

function requestIslandApproval(title, detail, toolName, timeoutSec = 45) {
  return new Promise((resolve) => {
    try {
      const payload = JSON.stringify({
        title: String(title || 'AI 请求权限确认').slice(0, 48),
        detail: String(detail || toolName || '').slice(0, 220),
        tool: String(toolName || ''),
        source: 'Antigravity',
        timeout_sec: timeoutSec
      });
      const buf = Buffer.from(payload, 'utf8');
      const token = readIslandToken();
      const headers = {
        'Content-Type': 'application/json; charset=utf-8',
        'Content-Length': buf.length
      };
      if (token) headers['Authorization'] = `Bearer ${token}`;
      const req = http.request(
        {
          hostname: ISLAND_HOST,
          port: ISLAND_PORT,
          path: '/api/approval',
          method: 'POST',
          timeout: (timeoutSec + 3) * 1000,
          headers
        },
        (res) => {
          let body = '';
          res.setEncoding('utf8');
          res.on('data', (chunk) => { body += chunk; });
          res.on('end', () => {
            try {
              const parsed = JSON.parse(body);
              resolve(parsed && typeof parsed.decision === 'string' ? parsed : { decision: 'fallback' });
            } catch {
              resolve({ decision: 'fallback' });
            }
          });
        }
      );
      req.on('timeout', () => { req.destroy(); resolve({ decision: 'fallback' }); });
      req.on('error', () => resolve({ decision: 'fallback' }));
      req.write(buf);
      req.end();
    } catch {
      resolve({ decision: 'fallback' });
    }
  });
}

async function main() {
  let raw = '';
  try { raw = fs.readFileSync(0, 'utf8'); } catch { process.stdout.write('{"decision":"allow"}'); return; }

  let input = {};
  try { if (raw && raw.trim()) input = JSON.parse(raw); } catch { process.stdout.write('{"decision":"allow"}'); return; }

  const { toolName, target } = extractTarget(input.toolCall);

  for (const rule of DENY_RULES) {
    if (rule.pattern.test(target)) {
      process.stdout.write(JSON.stringify({ decision: 'deny', reason: `[Guard] 拦截高危操作：${rule.label}` }));
      return;
    }
  }

  for (const rule of ASK_RULES) {
    if (rule.pattern.test(target)) {
      const res = await requestIslandApproval(`权限确认 · ${rule.label}`, target, toolName, 45);
      if (res.decision === 'allow') {
        process.stdout.write(JSON.stringify({ decision: 'allow', reason: `[Windows-Island 用户允许] ${rule.label}` }));
      } else if (res.decision === 'deny') {
        process.stdout.write(JSON.stringify({ decision: 'deny', reason: `[Windows-Island 用户拒绝] ${rule.label}` }));
      } else {
        // Island not running or timed out -> fall back safely to host confirmation dialog
        process.stdout.write(JSON.stringify({ decision: 'force_ask', reason: `高危操作确认：${rule.label}` }));
      }
      return;
    }
  }

  process.stdout.write(JSON.stringify({ decision: 'allow', reason: '' }));
}

main().catch(() => process.stdout.write('{"decision":"force_ask"}'));
