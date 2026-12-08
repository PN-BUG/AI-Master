// AIMaster harness bridge: one installed plugin that provides both halves of
// the AIMaster <-> DeepSeek Harness integration.
//
// - `lib/aimaster-link.js` publishes a loopback endpoint the AIMaster desktop
//   app discovers through its descriptor file, so a chat room can create and
//   drive Harness sessions.
// - `lib/codex-peer.js` registers the `codex_peer_*` tools and reuses (or
//   starts) the local Codex peer daemon on its configured port.
import { mount as mountDesktopLink } from './lib/aimaster-link.js'
import { mount as mountCodexPeer } from './lib/codex-peer.js'

export const name = 'aimaster-harness-bridge'
export const inject = ['tools']

// The desktop link only needs these Host services. Waiting for them in a child
// plugin keeps the Codex tools available in deployments that lack them.
const desktopLinkDependencies = ['connection', 'sandboxPolicy', 'sessionController', 'typertGateway']

function desktopLink(ctx) {
  mountDesktopLink(ctx)
}

export function apply(ctx, config = {}) {
  mountCodexPeer(ctx, config)
  ctx.inject(desktopLinkDependencies, desktopLink)
}
