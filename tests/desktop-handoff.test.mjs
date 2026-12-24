// Build the Release bridge first so the import uses the same module pair installed in DSH.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { apply, bridgeArguments } from '../AIChat/AIMaster.Dsh/bin/Release/net8.0-windows10.0.17763.0/desktop-handoff.mjs'

const thread = '11111111-2222-3333-4444-555555555555'
const session = { header: { cwd: process.cwd() } }
const execution = { agent: { session } }
const send = (write, sandbox) => bridgeArguments('codex-send',
  { thread, write, project: 'C:/other' }, execution, {
    current(actual) { assert.equal(actual, session); return 'test' },
    specOf() { return { sandbox } },
  })

test('DSH keeps legacy sends read-only and requires no new arguments', () => {
  const tools = {}
  apply({ inject() {}, effect(cb) { cb() }, tools: { register(tool) { tools[tool.name] = tool } } })
  const params = tools.aimaster_codex_send.parameters
  assert.deepEqual(params.required, ['thread', 'message'])
  assert.equal(params.properties.write.default, false)
  assert.equal(params.additionalProperties, false)
  assert.deepEqual(tools.aimaster_codex_create.parameters.required, ['topic', 'message'])
  for (const write of [undefined, false, 'true'])
    assert.deepEqual(send(write, 'workspace-write'), ['codex-send', process.cwd(), thread])
})

test('independent work gets a title instead of an unrelated thread ID', () => {
  const args = { topic: '独立任务', message: '检查', write: false }
  assert.deepEqual(bridgeArguments('codex-create', args, execution),
    ['codex-create', process.cwd(), '独立任务'])
  args.write = true
  assert.throws(() => bridgeArguments('codex-create', args, execution), /尚未发送/)
  assert.deepEqual(bridgeArguments('codex-create', args, execution, {
    current() { return 'project' }, specOf() { return { sandbox: 'workspace-write' } },
  }), ['codex-create', process.cwd(), '独立任务', '--write'])
})

test('DSH write mode is limited to the originating project', () => {
  for (const mode of ['workspace-write', 'danger-full-access'])
    assert.deepEqual(send(true, mode), ['codex-send', process.cwd(), thread, '--write'])
  assert.deepEqual(bridgeArguments('codex-list', { write: true }, execution), ['codex-list', process.cwd()])
})

test('a read-only or unknown DSH session cannot delegate a write', () => {
  for (const mode of ['read-only', undefined]) assert.throws(() => send(true, mode), /尚未发送/)
  assert.throws(() => bridgeArguments('codex-send', { thread, write: true }, execution), /尚未发送/)
})
