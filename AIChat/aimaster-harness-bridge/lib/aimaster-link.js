import { createServer } from 'node:http'
import { randomBytes, timingSafeEqual } from 'node:crypto'
import { mkdir, readFile, rename, rm, writeFile } from 'node:fs/promises'
import { dirname, isAbsolute, join } from 'node:path'


const endpoints = new Set([
  'workspace/create', 'session/create', 'session/rename', 'session/projections',
  'session/state', 'session/list', 'session/prompt', 'session/wait', 'session/cancel', 'commands/execute',
  'aimaster/attach', 'aimaster/activity',
])
const maxRequestBytes = 2 * 1024 * 1024

// Return only visible chat text, tool names and lifecycle events. Never forward
// model reasoning, command arguments, tool results or plugin-injected context.
export function activity(events, afterSeq) {
  const items = []
  let cursor = afterSeq
  for (const e of events) {
    if (e.seq <= afterSeq) continue
    const d = e.data
    const row = { seq: e.seq, type: e.type, turn: d?.turn, time: e.time }
    cursor = e.seq
    switch (e.type) {
      case 'turn/start': break
      case 'step/start': row.step = d.step; break
      case 'turn/end': row.reason = d.reason?.kind; break
      case 'tool/call': row.tool = d.name; break
      case 'user/message':
      case 'assistant/message': {
        const message = e.type === 'user/message' ? d : d.message
        if (e.type === 'user/message' && message.source?.kind !== 'user') continue
        row.text = message.content?.filter(c => c.type === 'text').map(c => c.text).join('').trim()
        if (!row.text) continue
        if (e.type === 'user/message') row.requestId = message.source.rpcId
        break
      }
      default: continue
    }
    items.push(row)
  }
  return { cursor, items }
}

async function projectActivity(ctx, request) {
  const { sessionId, afterSeq } = request
  if (!Number.isSafeInteger(afterSeq) || afterSeq < -1) throw new Error('invalid cursor')
  const state = await ctx.sessionController.resolveAgent(sessionId)
  if (!state.agent) throw new Error('session unavailable')
  const session = state.agent.session
  if (afterSeq >= session.seq) throw new Error('stale cursor')
  return activity(session.snapshotEvents(afterSeq + 1), afterSeq)
}

async function attach(ctx, request) {
  const { workspaceId, sessionId } = request
  const workspace = ctx.workspaceRegistry.get(workspaceId)
  if (!workspace || ctx.workspaceRegistry.archivedSessionIds.includes(sessionId))
    throw new Error('invalid workspace or archived session')
  // DSH validates the persisted header against the workspace's physical path.
  if (!workspace.sessionIds.includes(sessionId)) await workspace.attachSession(sessionId)
  return { attached: workspace.sessionIds.includes(sessionId) }
}

function reply(response, status, value) {
  if (response.destroyed) return
  response.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' })
  response.end(JSON.stringify(value))
}

function authenticated(request, token) {
  const header = Buffer.from(request.headers.authorization ?? '')
  return header.length === token.length && timingSafeEqual(header, token)
}

async function decode(request) {
  const chunks = []
  let size = 0
  for await (const chunk of request) {
    size += chunk.length
    if (size > maxRequestBytes) throw new Error('request too large')
    chunks.push(chunk)
  }
  return JSON.parse(Buffer.concat(chunks).toString('utf8'))
}

export function mount(ctx) {
  const descriptor = process.env.AIMASTER_HARNESS_LINK_DESCRIPTOR ??
    (process.env.LOCALAPPDATA && join(process.env.LOCALAPPDATA, 'AIMaster', 'harness-desktop-link.json'))
  if (!descriptor) return
  const peer = ctx.connection.createPeer({ principal: { kind: 'owner' } })
  const secret = randomBytes(32).toString('base64url')
  const bearer = Buffer.from('Bearer ' + secret)
  const writeScopes = new Map()
  function clearScope(sessionId) {
    const scope = writeScopes.get(sessionId)
    if (!scope) return
    writeScopes.delete(sessionId)
    clearTimeout(scope.deadline)
    for (const dispose of scope.disposers) dispose()
  }
  const server = createServer({ requestTimeout: 20_000 }, async (request, response) => {
    const authority = '127.0.0.1:' + server.address().port
    if (request.headers.host !== authority || request.headers.origin ||
        request.method !== 'POST' || !authenticated(request, bearer)) {
      reply(response, 403, { ok: false })
      return
    }
    const endpoint = request.url?.slice('/api/'.length)
    if (!request.url?.startsWith('/api/') || !endpoints.has(endpoint)) {
      reply(response, 404, { ok: false })
      return
    }
    const lifetime = new AbortController()
    response.once('close', () => lifetime.abort())
    let id = 'invalid-request'
    let result
    let grantedSession
    try {
      const frame = await decode(request)
      const args = frame.payload?.args
      if (frame.type !== 'client-request' || frame.method !== endpoint || typeof frame.rpcId !== 'string' ||
          !args || typeof args !== 'object') throw new Error('invalid request')
      id = frame.rpcId
      if (endpoint === 'commands/execute' &&
          (!['/permission read-only', '/permission workspace-write'].includes(args.line) ||
            !Array.isArray(args.submittedAttachments) || args.submittedAttachments.length !== 0))
        throw new Error('invalid permission command')
      const sessionId = args.request?.sessionId
      if (endpoint === 'session/prompt' && frame.payload.additionalWritableRoots !== undefined) {
        const roots = frame.payload.additionalWritableRoots
        if (typeof sessionId !== 'string' || writeScopes.has(sessionId) || !Array.isArray(roots) ||
            roots.length < 1 || roots.length > 64 || roots.some(path => typeof path !== 'string' || !isAbsolute(path)))
          throw new Error('invalid additional project roots')
        const state = await ctx.sessionController.resolveAgent(sessionId)
        if (!state.agent) throw new Error('session has no live agent')
        const scope = { disposers: [], deadline: setTimeout(() => clearScope(sessionId), 360_000) }
        scope.deadline.unref()
        writeScopes.set(sessionId, scope)
        grantedSession = sessionId
        for (const path of roots) scope.disposers.push(ctx.sandboxPolicy.registerWritableRoot(state.agent.session, path))
      }
      const [namespace, method] = endpoint.split('/')
      const value = endpoint === 'aimaster/activity' ? await projectActivity(ctx, args.request)
        : endpoint === 'aimaster/attach' ? await attach(ctx, args.request)
        : await ctx.typertGateway.invoke({ namespace, method, args, peer, signal: lifetime.signal })
      if (endpoint === 'session/cancel' || (endpoint === 'session/wait' && value.reason === 'idle'))
        clearScope(sessionId)
      result = { ok: true, value }
    } catch (error) {
      if (grantedSession) clearScope(grantedSession)
      result = { ok: false, error: { code: typeof error?.code === 'string' ? error.code : 'gateway/bad-request' } }
    }
    reply(response, 200, { type: 'server-response', rpcId: id, result })
  })

  const ready = new Promise((resolve, reject) => {
    server.once('error', reject)
    server.listen(0, '127.0.0.1', resolve)
  }).then(async () => {
    const temporary = descriptor + '.' + process.pid + '.tmp'
    await mkdir(dirname(descriptor), { recursive: true })
    try {
      const entry = JSON.stringify({ version: 1, port: server.address().port, pid: process.pid, token: secret })
      await writeFile(temporary, entry, { mode: 0o600, flag: 'wx' })
      await rename(temporary, descriptor)
    } finally { await rm(temporary, { force: true }) }
  })
  ready.catch(() => ctx.logger.error('AIMaster desktop link could not publish its local endpoint.'))
  ctx.effect(() => async () => {
    await ready.catch(() => {})
    server.close()
    server.closeAllConnections()
    for (const id of writeScopes.keys()) clearScope(id)
    await peer.dispose()
    try {
      if (JSON.parse(await readFile(descriptor, 'utf8')).token === secret) await rm(descriptor)
    } catch { /* This instance no longer owns the descriptor. */ }
  }, 'AIMaster desktop link')
}
