'use strict';
/**
 * Windows-Island Status Bridge Hook (Example)
 * Sends non-intrusive Dynamic Island capsules via local Streamable HTTP MCP (http://127.0.0.1:47825/mcp):
 * - PreToolUse (ask_question): notifies when the AI needs your input
 * - PostToolUse: records substantial coding/command actions for the current turn
 * - Stop: announces task completion (with foreground silence) or error interruption
 */

const fs = require('fs');
const http = require('http');
const os = require('os');
const path = require('path');

const ISLAND_HOST = '127.0.0.1';
const ISLAND_PORT = 47825;
const ISLAND_PATH = '/mcp';

function readIslandToken() {
  try {
    const appData = process.env.APPDATA || '';
    if (!appData) return '';
    const tokenPath = path.join(appData, 'IslandWidget', 'mcp_token');
    if (fs.existsSync(tokenPath)) return fs.readFileSync(tokenPath, 'utf8').trim();
  } catch {}
  return '';
}

const SUBSTANTIAL_TOOLS = new Set([
  'run_command', 'write_file', 'edit_file', 'write_to_file', 'replace_file_content', 'multi_replace_file_content'
]);

function truncate(text, maxLen) {
  const s = String(text || '').replace(/\s+/g, ' ').trim();
  if (!s) return '';
  return s.length <= maxLen ? s : s.slice(0, maxLen - 1) + '…';
}

function getFlagPath(convId) {
  const safe = String(convId || 'default').replace(/[^a-zA-Z0-9_-]/g, '_');
  return path.join(os.tmpdir(), `windows_island_turn_${safe}.json`);
}

function markWork(convId) {
  try {
    const p = getFlagPath(convId);
    let data = { count: 0 };
    if (fs.existsSync(p)) { try { data = JSON.parse(fs.readFileSync(p, 'utf8')); } catch {} }
    data.count = (Number(data.count) || 0) + 1;
    data.ts = Date.now();
    fs.writeFileSync(p, JSON.stringify(data), 'utf8');
  } catch {}
}

function consumeWork(convId) {
  try {
    const p = getFlagPath(convId);
    if (!fs.existsSync(p)) return null;
    const raw = fs.readFileSync(p, 'utf8');
    try { fs.unlinkSync(p); } catch {}
    const data = JSON.parse(raw);
    return Date.now() - (Number(data.ts) || 0) <= 30 * 60 * 1000 ? data : null;
  } catch { return null; }
}

function sendNotify(title, subtitle, accent = 'blue', durationSec = 4.2, extra = {}) {
  return new Promise((resolve) => {
    try {
      const payload = JSON.stringify({
        jsonrpc: '2.0',
        id: Date.now(),
        method: 'tools/call',
        params: {
          name: 'island_notify',
          arguments: {
            title: truncate(title, 26),
            subtitle: truncate(subtitle, 44),
            accent,
            duration_sec: durationSec,
            source_app: 'Antigravity',
            ...extra
          }
        }
      });
      const buf = Buffer.from(payload, 'utf8');
      const token = readIslandToken();
      const headers = { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': buf.length };
      if (token) headers['Authorization'] = `Bearer ${token}`;
      const req = http.request(
        {
          hostname: ISLAND_HOST,
          port: ISLAND_PORT,
          path: ISLAND_PATH,
          method: 'POST',
          timeout: 650,
          headers
        },
        (res) => { res.resume(); res.on('end', resolve); }
      );
      req.on('timeout', () => { req.destroy(); resolve(); });
      req.on('error', () => resolve());
      req.write(buf);
      req.end();
    } catch { resolve(); }
  });
}

async function main() {
  let raw = '';
  try { raw = fs.readFileSync(0, 'utf8'); } catch { process.stdout.write('{}'); return; }

  let input = {};
  try { if (raw && raw.trim()) input = JSON.parse(raw); } catch { process.stdout.write('{}'); return; }

  const event = String(input.hookEventName || '').trim();
  const convId = input.conversationId || 'default';
  const toolName = String(input.toolCall?.name || '').trim();
  const toolArgs = input.toolCall?.args && typeof input.toolCall.args === 'object' ? input.toolCall.args : {};

  if (event === 'PreToolUse') {
    if (SUBSTANTIAL_TOOLS.has(toolName)) markWork(convId);
    if (toolName === 'ask_question') {
      const firstQ = Array.isArray(toolArgs.questions) && toolArgs.questions[0]?.question
        ? toolArgs.questions[0].question
        : '请回到窗口确认选项';
      await sendNotify('AI 等待你选择', firstQ, 'amber', 6.0);
    }
    process.stdout.write(JSON.stringify({ decision: 'allow', reason: '' }));
    return;
  }

  if (event === 'PostToolUse') {
    if (SUBSTANTIAL_TOOLS.has(toolName)) markWork(convId);
  } else if (event === 'Stop') {
    const reason = String(input.terminationReason || '');
    const work = consumeWork(convId);
    if (reason === 'ERROR') {
      await sendNotify('AI 执行中断', input.error || '请回到窗口查看详情', 'red', 6.0);
    } else if (reason !== 'USER_CANCELED' && work && work.count > 0) {
      const summary = input.lastUserInput ? `已完成：${truncate(input.lastUserInput, 30)}` : `本次共完成 ${work.count} 项操作`;
      await sendNotify('AI 任务已完成', summary, 'green', 4.5, { silent_if_foreground: true });
    }
  }

  process.stdout.write('{}');
}

main().catch(() => process.stdout.write('{}'));
