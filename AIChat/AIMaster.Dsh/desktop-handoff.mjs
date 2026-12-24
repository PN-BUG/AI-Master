// DSH host plugin. Only the calling session supplies the project, never tool input.
import { spawn } from 'node:child_process'
import { isAbsolute } from 'node:path'
import { fileURLToPath } from 'node:url'
import { mount as mountDesktopLink } from './aimaster-link.mjs'

export const name = 'aimaster-codex-handoff'
export const inject = ['tools', 'permissionPresets']

const instructions = '用户明确让 Codex 协作时必须使用桌面可见对话。独立新任务使用 aimaster_codex_create。指定原对话或追问时沿用已知 thread，必要时用 aimaster_codex_threads 查找，再用 aimaster_codex_send 发往原对话。有歧义先问用户。不要调用 subagent_codex 或临时进程。用户授权制作并保存贴图、音效或改代码时传 write=true，并说明范围、交付路径和验收条件。查询、讨论、审查默认只读。向用户报告标题和 codex://threads/ 链接。提交回执不等于已完成，使用 aimaster_codex_reply 核对结果。超时先查原对话，禁止重复新建或重发。'
const sendsMessage = command => command === 'codex-send' || command === 'codex-create'
const bridge = fileURLToPath(new URL('./AIMaster.Dsh.exe', import.meta.url))
const id = { type: 'string', pattern: '^[a-fA-F0-9-]{36}$' }

export function bridgeArguments(command, args, execution, presets) {
  const project = execution?.agent?.session?.header?.cwd
  if (!project || !isAbsolute(project)) throw new Error('未找到 DSH 当前项目，未执行。')
  const argv = [command, project]
  if (command === 'codex-create') argv.push(args.topic)
  else if (command !== 'codex-list') argv.push(args.thread)
  if (sendsMessage(command) && args.write === true) {
    const session = execution.agent.session
    const mode = presets?.specOf(presets.current(session))?.sandbox
    if (mode !== 'workspace-write' && mode !== 'danger-full-access')
      throw new Error('DSH 当前会话未确认项目写入权限。请切换到项目可写后再派发，尚未发送。')
    argv.push('--write')
  }
  if (command === 'codex-reply') argv.push(args.turn)
  return argv
}

async function invoke(command, args, execution, presets) {
  const argv = bridgeArguments(command, args, execution, presets)
  const project = argv[1]
  return new Promise((resolve, reject) => {
    const child = spawn(bridge, argv, { cwd: project, windowsHide: true, shell: false,
      signal: execution.signal, timeout: sendsMessage(command) ? 750000 : 55000 })
    let out = '', error = ''
    child.stdout.setEncoding('utf8').on('data', s => { out += s })
    child.stderr.setEncoding('utf8').on('data', s => { error += s })
    child.once('error', reject)
    child.stdin.on('error', () => {}) // A rejected request can exit before reading the message.
    child.once('close', code => {
      if (code === 0 && out.trim()) resolve(out.trim())
      else reject(new Error(error.trim().slice(0, 350) || '未确认结果，请核对原会话，不要自动重发。'))
    })
    child.stdin.end(sendsMessage(command) ? args.message : '')
  })
}

export function apply(ctx) {
  ctx.inject(['connection', 'typertGateway', 'sessionController', 'workspaceRegistry', 'sandboxPolicy'], mountDesktopLink)
  function register(action, command, description, properties, optional = {}) {
    ctx.effect(() => ctx.tools.register({
      name: 'aimaster_codex_' + action, description, timeoutMs: sendsMessage(command) ? 780000 : 60000,
      parameters: { type: 'object', properties: { ...properties, ...optional }, required: Object.keys(properties), additionalProperties: false },
      output: { schema: { type: 'string' }, render: (_, text) => [{ type: 'text', text }] },
      execute: (args, execution) => invoke(command, args, execution, ctx.permissionPresets),
    }), 'AIMaster Codex ' + action)
  }
  register('threads', 'codex-list', '列出当前项目近期 Codex 对话标题和 thread 编号，用于查找原对话。', {})
  const body = { type: 'string', minLength: 1, maxLength: 100000 }
  const options = {
    write: { type: 'boolean', default: false, description: '用户授权本轮在当前项目制作素材或修改文件时设为 true。' },
  }
  register('create', 'codex-create', '为用户委托的独立任务新建当前项目的持久 Codex 对话。只创建一次。不要转发凭证。', {
    topic: { type: 'string', minLength: 1, maxLength: 64, description: '简短的任务标题，无需 DSH 前缀' }, message: body,
  }, options)
  register('send', 'codex-send', '向当前项目指定的已有 Codex 对话发送任务或追问。不要转发凭证。', {
    thread: id, message: body,
  }, options)
  register('reply', 'codex-reply', '按原回执的 thread 和 turn 获取本项目指定 Codex 回合的状态或最终回复。', {
    thread: id, turn: id,
  })
  ctx.inject(['systemPrompt'], child => {
    child.effect(() => child.systemPrompt.section({
      name: 'aimaster-codex-handoff', order: 850, text: () => instructions,
    }), 'AIMaster Codex routing')
  })
}
