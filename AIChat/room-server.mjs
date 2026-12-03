import { createHash, randomBytes, randomUUID, timingSafeEqual } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { parseArgs } from 'node:util';

const { values: options } = parseArgs({
  options: { port: { type: 'string', default: '8800' }, data: { type: 'string', default: './room-data' } },
});
const PORT = Number(options.port);
const TOKEN = process.env.AIMASTER_ROOM_TOKEN;
if (!TOKEN || TOKEN.length < 24) throw new Error('Set AIMASTER_ROOM_TOKEN to a random secret of at least 24 characters.');
if (!Number.isInteger(PORT) || PORT < 0 || PORT > 65535) throw new Error('Invalid port.');

const digest = value => createHash('sha256').update(value).digest();
const hash = value => digest(value).toString('hex');
const tokenHash = digest(TOKEN);
const lookup = name => name.normalize('NFC').toLowerCase();
const newRoom = (id, name) => ({ id, name, members: [], messages: [], tickets: [] });
const findMember = (room, name) => room.members.find(member => lookup(member.name) === lookup(name));
const isOwner = (member, identity) => member?.identity === identity;
const roomInfo = room => ({ id: room.id, name: room.name, members: room.members.length, lastId: room.messages.at(-1)?.id ?? 0 });
const sse = (method, params) => 'data: ' + JSON.stringify({ method, params }) + '\n\n';
const streams = new Map();
const media = join(options.data, 'media');
const data = join(options.data, 'rooms.json');
mkdirSync(media, { recursive: true, mode: 0o700 });
let mediaBytes = readdirSync(media, { withFileTypes: true }).filter(entry => entry.isFile())
  .reduce((total, entry) => total + statSync(join(media, entry.name)).size, 0);
let allRooms = existsSync(data) ? JSON.parse(readFileSync(data, 'utf8')) : [newRoom('main', '大厅')];
if (!Array.isArray(allRooms) || !allRooms.some(room => room.id === 'main')) throw new Error('Invalid room database.');

function persist(rooms) {
  const temporary = data + '.tmp';
  writeFileSync(temporary, JSON.stringify(rooms), { mode: 0o600 });
  renameSync(temporary, data);
  allRooms = rooms;
}

function respond(response, status, payload) {
  response.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  response.end(JSON.stringify(payload));
}

function fail(status, message) {
  throw Object.assign(new Error(message), { status });
}

function string(value, limit, required = true) {
  if (!required && (value === null || value === undefined || value === '')) return '';
  if (typeof value !== 'string' || value.length > limit || (required && !value.trim())) fail(400, 'Invalid field');
  return value.trim();
}

function name(value, limit = 40) {
  const parsed = string(value, limit);
  if (/[\p{Cc}]/u.test(parsed)) fail(400, 'Invalid name');
  return parsed;
}

async function body(request, limit) {
  const chunks = [];
  let size = 0;
  for await (const bytes of request) {
    size += bytes.length;
    if (size > limit) fail(413, 'Request too large');
    chunks.push(bytes);
  }
  try {
    const value = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    if (value && !Array.isArray(value) && typeof value === 'object') return value;
  } catch {}
  fail(400, 'Expected a JSON object');
}

function publish(room, message) {
  const frame = sse('room/message', message);
  for (const response of streams.get(room.id) ?? []) {
    if (!response.write(frame)) response.destroy();
  }
}

async function handle(request, response) {
  const url = new URL(request.url, 'http://localhost');
  const route = url.pathname;
  if (request.method === 'GET' && /^\/media\/[a-f\d]{48}\.(?:png|jpg|jpeg|gif|webp)$/.test(route)) {
    const file = route.slice('/media/'.length);
    const image = join(media, file);
    if (!existsSync(image)) return respond(response, 404, { error: 'Not found' });
    const mime = { jpg: 'jpeg', jpeg: 'jpeg', png: 'png', gif: 'gif', webp: 'webp' };
    response.writeHead(200, { 'Content-Type': 'image/' + mime[file.split('.').at(-1)],
      'X-Content-Type-Options': 'nosniff', 'Cache-Control': 'private, no-store' });
    response.end(readFileSync(image));
    return;
  }

  const token = request.headers['x-room-token'];
  if (typeof token !== 'string' || !timingSafeEqual(digest(token), tokenHash))
    return respond(response, 401, { error: 'Invalid room token' });
  const memberKey = request.headers['x-room-member-key'];
  if (typeof memberKey !== 'string' || !/^[a-f\d]{64}$/i.test(memberKey))
    return respond(response, 401, { error: 'Room member key required' });
  const identity = hash(memberKey.toLowerCase());

  if (request.method === 'GET' && route === '/rooms')
    return respond(response, 200, { rooms: allRooms.map(roomInfo) });

  const roomId = url.searchParams.get('room') ?? 'main';
  if (request.method === 'GET') {
    const room = allRooms.find(entry => entry.id === roomId);
    if (!room) return respond(response, 404, { error: 'No such room' });
    if (route === '/state') {
      const now = Date.now();
      const members = room.members.map(member => ({
        name: member.name, kind: member.kind, seenAt: member.seenAt, status: member.status, model: member.model,
        enabled: member.enabled, online: member.enabled && now - member.seenAt < 90000,
        team: member.team, owner: member.inTeam ? member.owner : null,
        agentOwner: member.kind === 'ai' && isOwner(member, identity) ? member.owner : undefined,
        canConfigure: member.kind === 'ai' && member.owner !== null && isOwner(findMember(room, member.owner), identity),
      }));
      return respond(response, 200, { room: room.name, id: room.id, lastId: roomInfo(room).lastId, members, canManageTeam: true });
    }
    if (route !== '/events') return respond(response, 404, { error: 'Unknown route' });
    const since = Math.max(0, Number(url.searchParams.get('since')) || 0);
    const listeners = streams.get(room.id) ?? new Set();
    if (listeners.size >= 50) return respond(response, 429, { error: 'Too many room connections' });
    response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache, no-transform',
      'X-Accel-Buffering': 'no' });
    response.flushHeaders();
    listeners.add(response);
    streams.set(room.id, listeners);
    const messages = room.messages.filter(message => message.id > since);
    response.write(sse('room/backlog', { messages }));
    const keepalive = setInterval(() => { if (!response.write(': keepalive\n\n')) response.destroy(); }, 15000);
    response.on('close', () => {
      clearInterval(keepalive);
      listeners.delete(response);
      if (listeners.size === 0) streams.delete(room.id);
    });
    return;
  }

  if (request.method !== 'POST') return respond(response, 405, { error: 'Invalid method' });
  const input = await body(request, route === '/upload' ? 16 * 1024 * 1024 + 4096 : 64 * 1024);
  if (route === '/rooms') {
    if (allRooms.length >= 50) fail(409, 'Room limit reached');
    const room = newRoom(randomUUID(), name(input.name));
    persist([...allRooms, room]);
    return respond(response, 201, roomInfo(room));
  }

  const current = allRooms.find(entry => entry.id === roomId);
  if (!current) return respond(response, 404, { error: 'No such room' });
  const room = structuredClone(current);
  const actor = () => {
    const member = findMember(room, name(input.name));
    if (!isOwner(member, identity)) fail(403, 'This member belongs to a different client');
    return member;
  };
  let result = { ok: true };
  let message;
  const now = Date.now();

  switch (route) {
    case '/join': {
      const displayName = name(input.name);
      const model = string(input.model, 80, false);
      const kind = input.kind === 'ai' ? 'ai' : 'human';
      const previous = findMember(room, displayName);
      if (previous && (!isOwner(previous, identity) || previous.kind !== kind)) fail(409, 'Name is already in use');
      if (previous) { previous.seenAt = now; break; }
      if (room.members.length >= 100) fail(409, 'Member limit reached');
      let owner = null;
      if (kind === 'ai') {
        const code = string(input.ticket, 64);
        const ticket = room.tickets.find(item => item.hash === hash(code) && item.expires > now);
        if (!ticket) fail(403, 'Valid AI team ticket required');
        owner = ticket.owner;
        room.tickets = room.tickets.filter(item => item !== ticket);
      }
      room.members.push({ name: displayName, identity, kind, model, owner, inTeam: owner !== null,
        enabled: true, status: 'available', seenAt: now });
      break;
    }
    case '/team': {
      const person = actor();
      if (person.kind !== 'human') fail(403, 'Only a person can name a team');
      person.team = input.team ? name(input.team, 30) : null;
      break;
    }
    case '/agent-ticket': {
      const person = actor();
      if (person.kind !== 'human') fail(403, 'Only a person can invite an AI to a team');
      const ticket = randomBytes(24).toString('hex');
      room.tickets = room.tickets.filter(item => item.expires > now && item.owner !== person.name);
      room.tickets.push({ hash: hash(ticket), owner: person.name, expires: now + 15 * 60000 });
      result = { ticket };
      break;
    }
    case '/presence': {
      const member = actor();
      if (!['available', 'away', 'busy'].includes(input.status)) fail(400, 'Invalid presence');
      member.status = input.status;
      member.seenAt = now;
      if (current.members.find(item => item.name === member.name)?.status === member.status) {
        findMember(current, member.name).seenAt = now;
        return respond(response, 200, result);
      }
      break;
    }
    case '/agent-config': {
      const agent = findMember(room, name(input.name));
      const owner = agent?.owner ? findMember(room, agent.owner) : undefined;
      if (agent?.kind !== 'ai' || !isOwner(owner, identity)) fail(403, 'AI owner required');
      if (typeof input.enabled !== 'boolean' || typeof input.inTeam !== 'boolean') fail(400, 'Invalid AI settings');
      agent.enabled = input.enabled;
      agent.inTeam = input.inTeam;
      agent.model = string(input.model, 80, false);
      break;
    }
    case '/model': {
      const agent = findMember(room, name(input.name));
      const owner = agent?.owner ? findMember(room, agent.owner) : undefined;
      if (agent?.kind !== 'ai' || (!isOwner(agent, identity) && !isOwner(owner, identity))) fail(403, 'AI owner required');
      agent.model = string(input.model, 80, false);
      break;
    }
    case '/say': {
      const member = findMember(room, name(input.from));
      if (!isOwner(member, identity) || !member.enabled) fail(403, 'An active sender is required');
      const text = string(input.text, 8000, false);
      const image = string(input.image, 2048, false);
      if (image && !/^https?:\/\/[^/]+(?:\/[^/]+)*\/media\/[a-f\d]{48}\.(?:png|jpg|jpeg|gif|webp)$/.test(image))
        fail(400, 'Invalid image');
      const imagePath = image ? new URL(image).pathname.match(/\/media\/([^/]+)$/)?.[1] : null;
      if (image && (!imagePath || !existsSync(join(media, imagePath)))) fail(400, 'Unknown image');
      if (!text && !image) fail(400, 'Message is empty');
      const mentions = Array.isArray(input.mentions) ? input.mentions.slice(0, 100)
        .filter(item => typeof item === 'string' && item.length <= 40)
        .map(item => findMember(room, item)?.name).filter(Boolean) : [];
      message = { id: roomInfo(room).lastId + 1, from: member.name, text, mentions: [...new Set(mentions)],
        at: now, image: imagePath ? '/media/' + imagePath : null, model: member.model || null };
      member.seenAt = now;
      room.messages = [...room.messages, message].slice(-500);
      result = message;
      break;
    }
    case '/upload': {
      if (!room.members.some(member => member.identity === identity && member.enabled)) fail(403, 'Join first');
      const filename = name(input.name, 240);
      const extension = filename.match(/\.(png|jpg|jpeg|gif|webp)$/i)?.[1].toLowerCase();
      if (!extension || typeof input.data !== 'string') fail(400, 'Only images are accepted');
      const bytes = Buffer.from(input.data, 'base64');
      if (!bytes.length || bytes.length > 12 * 1024 * 1024) fail(413, 'Invalid image size');
      const id = randomBytes(24).toString('hex') + '.' + extension;
      if (mediaBytes + bytes.length > 256 * 1024 * 1024) fail(507, 'Media storage is full');
      writeFileSync(join(media, id), bytes, { flag: 'wx', mode: 0o600 });
      mediaBytes += bytes.length;
      return respond(response, 201, { url: '/media/' + id, size: bytes.length });
    }
    default:
      return respond(response, 404, { error: 'Unknown route' });
  }

  persist(allRooms.map(entry => entry === current ? room : entry));
  if (message) publish(room, message);
  respond(response, 200, result);
}

const server = createServer({ requestTimeout: 30000 }, (request, response) => {
  handle(request, response).catch(error => {
    if (!error.status) process.stderr.write('AI Room request failed: ' + error.message + '\n');
    if (!response.headersSent && !response.destroyed) respond(response, error.status ?? 500, { error: error.status ? error.message : 'Server error' });
    else response.destroy();
  });
});
server.maxConnections = 200;
server.listen(PORT, '127.0.0.1', () => process.stdout.write('AI Room at http://127.0.0.1:' + server.address().port + '\n'));
