import { spawn } from 'node:child_process'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

// A local bundle is linked into the profile, so it cannot import dsh's own
// packages by bare specifier. defineTool is a pure helper; this mirrors it.
function define(spec) {
  const properties = {}
  const required = []
  for (const [key, value] of Object.entries(spec.parameters || {})) {
    const { required: isRequired, ...rest } = value
    properties[key] = rest
    if (isRequired) required.push(key)
  }
  return {
    name: spec.name,
    description: spec.description,
    parameters: { type: 'object', properties, required, additionalProperties: false },
    output: { schema: spec.output.schema, render: spec.output.render },
    ...(spec.timeoutMs ? { timeoutMs: spec.timeoutMs } : {}),
    async execute(args, exec) {
      for (const key of required) {
        if (args[key] === undefined || args[key] === null) throw new Error(`missing required parameter: ${key}`)
      }
      return spec.execute(args, exec)
    },
  }
}

const HERE = fileURLToPath(new URL('..', import.meta.url))

function pythonCandidates(explicit) {
  const list = []
  if (explicit) list.push(explicit)
  if (process.env.CODEX_PEER_PYTHON) list.push(process.env.CODEX_PEER_PYTHON)
  const home = process.env.DSH_HOME
  if (home) list.push(join(home, 'dsh-runtimes', 'dsh-primary-runtime', 'dependencies', 'python', 'python.exe'))
  list.push('python3', 'python')
  return list.filter(Boolean)
}

export function mount(ctx, config = {}) {
  const cfg = {
    port: 8790,
    workdir: '',
    sandbox: 'danger-full-access',
    approval: 'accept',
    autoStart: true,
    codexHome: '',
    pythonPath: '',
    ...config,
  }
  const base = `http://127.0.0.1:${cfg.port}`
  let starting = null
  let child = null

  async function call(path, body, timeout = 30_000) {
    const ac = new AbortController()
    const timer = setTimeout(() => ac.abort(), timeout)
    try {
      const res = await fetch(`${base}${path}`, {
        method: body === undefined ? 'GET' : 'POST',
        headers: body === undefined ? undefined : { 'content-type': 'application/json' },
        body: body === undefined ? undefined : JSON.stringify(body),
        signal: ac.signal,
      })
      const text = await res.text()
      if (!res.ok) throw new Error(`peer ${path} -> ${res.status}: ${text.slice(0, 300)}`)
      return text ? JSON.parse(text) : {}
    } finally {
      clearTimeout(timer)
    }
  }

  async function alive() {
    try {
      const h = await call('/health', undefined, 1500)
      return h && h.ok ? h : null
    } catch {
      return null
    }
  }

  function spawnDaemon() {
    const script = join(HERE, 'daemon', 'peer_daemon.py')
    if (!existsSync(script)) throw new Error(`peer daemon missing: ${script}`)
    const args = [script, '--port', String(cfg.port), '--workdir', cfg.workdir || process.cwd(),
      '--sandbox', cfg.sandbox, '--approval', cfg.approval]
    if (cfg.codexHome) args.push('--codex-home', cfg.codexHome)

    for (const bin of pythonCandidates(cfg.pythonPath)) {
      if (bin.includes('/') || bin.includes('\\')) {
        if (!existsSync(bin)) continue
      }
      try {
        child = spawn(bin, args, {
          cwd: cfg.workdir || process.cwd(),
          detached: true,
          stdio: 'ignore',
          windowsHide: true,
        })
        child.unref()
        return bin
      } catch {
        /* try next interpreter */
      }
    }
    throw new Error('no usable python interpreter; set pythonPath in this plugin config')
  }

  async function ensure() {
    if (await alive()) return
    if (!cfg.autoStart) throw new Error(`codex-peer daemon is not running at ${base} (autoStart is off)`)
    if (starting) return starting
    starting = (async () => {
      spawnDaemon()
      const deadline = Date.now() + 40_000
      while (Date.now() < deadline) {
        await new Promise((r) => setTimeout(r, 1000))
        if (await alive()) return
      }
      throw new Error('codex-peer daemon did not become ready within 40s')
    })()
    try {
      await starting
    } finally {
      starting = null
    }
  }

  const text = (value) => [{ type: 'text', text: value }]

  ctx.tools.register(define({
    name: 'codex_peer_say',
    description: 'Send a task or follow-up message to the Codex peer working in this workspace, and optionally wait for that turn to finish. Use it to delegate work, hand off context, or continue an earlier Codex thread.',
    parameters: {
      text: { type: 'string', required: true, description: 'Message for Codex. Be specific about the expected result.' },
      wait: { type: 'boolean', description: 'Wait for the turn to complete and return its answer. Defaults to true.' },
      thread: { type: 'string', description: 'Existing Codex thread id. Omit to use the default thread.' },
    },
    output: { schema: { type: 'string' }, render: (_a, v) => text(v) },
    timeoutMs: 900_000,
    async execute(args, exec) {
      await ensure()
      const out = await call('/say', { text: args.text, thread: args.thread, wait: args.wait }, 880_000)
      if (out.status === 'started' && out.completed === undefined) {
        return `started thread=${out.threadId} turn=${out.turnId} (not waited)`
      }
      const lines = [out.text || '(no reply)']
      if (out.turn && out.turn.status && out.turn.status !== 'completed') lines.push(`turn status: ${out.turn.status}`)
      const cmds = (out.commands || []).slice(-5)
      if (cmds.length) {
        lines.push('commands:')
        for (const c of cmds) lines.push(`  $ ${c.command}  (exit ${c.exitCode})`)
      }
      if (exec.signal && exec.signal.aborted) lines.unshift('(cancelled by caller)')
      return lines.join('\n')
    },
  }))

  ctx.tools.register(define({
    name: 'codex_peer_status',
    description: 'Check the Codex peer: whether it is alive, the thread state, the latest answer, and how many unread messages it left for this side.',
    parameters: {
      thread: { type: 'string', description: 'Thread id to inspect. Omit for all threads.' },
    },
    output: { schema: { type: 'string' }, render: (_a, v) => text(v) },
    async execute(args) {
      await ensure()
      const s = await call(`/status${args.thread ? `?thread=${encodeURIComponent(args.thread)}` : ''}`)
      return JSON.stringify(s, null, 2)
    },
  }))

  ctx.tools.register(define({
    name: 'codex_peer_inbox',
    description: 'Read messages the Codex peer left for this side (progress reports, questions, handoff requests). Call it before sending Codex new work.',
    parameters: {
      unread: { type: 'boolean', description: 'Only messages not read yet. Defaults to true.' },
      ack: { type: 'boolean', description: 'Mark returned messages as read. Defaults to true.' },
    },
    output: { schema: { type: 'string' }, render: (_a, v) => text(v) },
    async execute(args) {
      await ensure()
      const unread = args.unread !== false ? 1 : 0
      const ack = args.ack !== false ? 1 : 0
      const out = await call(`/inbox?unread=${unread}&ack=${ack}`)
      const msgs = out.messages || []
      if (!msgs.length) return 'inbox empty'
      return msgs.map((m) => `[${m.from}] ${m.text}`).join('\n')
    },
  }))

  ctx.tools.register(define({
    name: 'codex_peer_interrupt',
    description: 'Stop the Codex turn that is currently running.',
    parameters: {
      thread: { type: 'string', description: 'Thread id. Omit for the default thread.' },
    },
    output: { schema: { type: 'string' }, render: (_a, v) => text(v) },
    async execute(args) {
      await ensure()
      const out = await call('/interrupt', { thread: args.thread })
      return out.interrupted ? `interrupted ${out.turnId}` : `nothing running: ${out.reason || 'idle'}`
    },
  }))
}
