import { spawn } from 'node:child_process';
import { randomBytes, createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir, tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { parseArgs } from 'node:util';

const { values } = parseArgs({
  options: { url: { type: 'string' }, room: { type: 'string' }, name: { type: 'string', default: 'DeepSeek Harness' } },
});
const token = process.env.AIMASTER_ROOM_TOKEN;
if (!values.url || !token) throw new Error('Set AIMASTER_ROOM_TOKEN and pass --url <room invitation or HTTPS address>.');
const url = new URL(values.url);
if (url.protocol !== 'https:' && !(url.protocol === 'http:' && ['127.0.0.1', 'localhost', '[::1]'].includes(url.hostname)))
  throw new Error('An HTTPS address is required outside loopback.');
if (url.username || url.password || url.search) throw new Error('Invalid room invitation.');
const room = values.room ?? new URLSearchParams(url.hash.slice(1)).get('room') ?? 'main';
url.hash = '';
const base = url.href.replace(/\/+$/, '');
const name = values.name.trim();
const keyDirectory = join(homedir(), '.aimaster-room-agents');
mkdirSync(keyDirectory, { recursive: true, mode: 0o700 });
const keyId = createHash('sha256').update(JSON.stringify([base, room, name.toLowerCase()])).digest('hex');
const keyPath = join(keyDirectory, keyId + '.key');
try { writeFileSync(keyPath, randomBytes(32).toString('hex'), { mode: 0o600, flag: 'wx' }); }
catch (error) { if (error.code !== 'EEXIST') throw error; }
const key = readFileSync(keyPath, 'utf8').trim();
if (!/^[a-f0-9]{64}$/.test(key)) throw new Error('Invalid saved member key.');

const shutdown = new AbortController();
process.once('SIGINT', () => shutdown.abort());
process.once('SIGTERM', () => shutdown.abort());
const headers = { 'X-Room-Token': token, 'X-Room-Member-Key': key, 'Content-Type': 'application/json' };
const workspace = join(tmpdir(), 'aimaster-room-harness-' + keyId);
mkdirSync(workspace, { recursive: true, mode: 0o700 });

async function request(path, body, since, timeout = 15000) {
  const query = new URLSearchParams({ room });
  if (since !== undefined) query.set('since', since);
  const signal = timeout ? AbortSignal.any([shutdown.signal, AbortSignal.timeout(timeout)]) : shutdown.signal;
  const response = await fetch(base + path + '?' + query, { signal, redirect: 'error', headers,
    method: body ? 'POST' : 'GET', body: body ? JSON.stringify(body) : undefined });
  if (!response.ok) throw new Error(path + ' returned HTTP ' + response.status);
  return response;
}

async function answer(message) {
  const flags = ['headless', '--json', '--permission-mode', 'read-only', '--approval-policy', 'never', '-'];
  const windows = process.platform === 'win32';
  const signal = AbortSignal.any([shutdown.signal, AbortSignal.timeout(5 * 60000)]);
  const environment = { ...process.env };
  delete environment.AIMASTER_AI_TICKET;
  delete environment.AIMASTER_ROOM_TOKEN;
  const child = spawn(windows ? (process.env.ComSpec ?? 'cmd.exe') : 'dsh',
    windows ? ['/d', '/v:off', '/c', 'dsh', ...flags] : flags,
    { cwd: workspace, env: environment, signal, windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'] });
  const exited = new Promise((resolve, reject) => { child.once('error', reject); child.once('close', resolve); });
  child.stdin.on('error', () => {});
  child.stdin.end('你是 AIMaster 房间中的 DeepSeek Harness。请用文字回答这条消息。\n\n' + message.text);
  let reply;
  const events = (async () => {
    const { createInterface } = await import('node:readline');
    for await (const row of createInterface({ input: child.stdout, crlfDelay: Infinity })) {
      if (!row.startsWith('{')) continue;
      const event = JSON.parse(row);
      if (event.type === 'final' && event.reason?.kind === 'completed' && typeof event.text === 'string')
        reply = event.text.trim().slice(0, 8000);
    }
  })();
  const [code] = await Promise.all([exited, events]);
  if (code !== 0 || !reply) throw new Error('DeepSeek Harness did not return a reply. Check its headless credentials.');
  return reply;
}

await request('/join', { name, kind: 'ai', model: 'DeepSeek Harness', ticket: process.env.AIMASTER_AI_TICKET });
let state = await (await request('/state')).json();
const owner = state.members.find(member => member.name.toLowerCase() === name.toLowerCase())?.agentOwner;
if (!owner) throw new Error('The AI must be paired with a human owner.');
let cursor = state.lastId;
console.log(name + ' joined room ' + room + ' for ' + owner + '.');
const heartbeat = setInterval(() => {
  request('/presence', { name, status: 'available' }).catch(() => {});
}, 30000);
try {
  while (!shutdown.signal.aborted) {
    try {
      const stream = (await request('/events', null, cursor, 0)).body.pipeThrough(new TextDecoderStream());
      let buffer = '';
      for await (const chunk of stream) {
        buffer += chunk;
        let end;
        while ((end = buffer.indexOf('\n\n')) >= 0) {
          const frame = buffer.slice(0, end);
          buffer = buffer.slice(end + 2);
          if (!frame.startsWith('data: ')) continue;
          const event = JSON.parse(frame.slice(6));
          const messages = event.method === 'room/backlog' ? event.params.messages
            : event.method === 'room/message' ? [event.params] : [];
          for (const message of messages) {
            if (message.id <= cursor) continue;
            cursor = message.id;
            if (message.from !== owner || !message.text || !message.mentions.some(item => item.toLowerCase() === name.toLowerCase())) continue;
            try {
              state = await (await request('/state')).json();
              if (!state.members.find(member => member.name.toLowerCase() === name.toLowerCase())?.enabled) continue;
              await request('/say', { from: name, text: await answer(message), mentions: [] });
            } catch (error) {
              if (!shutdown.signal.aborted) console.error(error.message);
            }
          }
        }
      }
    } catch (error) {
      if (!shutdown.signal.aborted) console.error(error.message);
    }
    if (!shutdown.signal.aborted) await delay(2000, undefined, { signal: shutdown.signal }).catch(() => {});
  }
} finally {
  clearInterval(heartbeat);
}
