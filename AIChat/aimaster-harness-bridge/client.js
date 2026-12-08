window.__ModuleLoader__.load({
  id: 'aimaster-harness-bridge',
  factory(require) {
    const React = require('react');
    const h = React.createElement;

    const DAEMON = 'http://127.0.0.1:8790';

    const T = {
      title: 'Codex 对端',
      offline: '未启动。发一次任务，或在 DSH 里问 Codex 一句，它会自动启动。',
      online: '已连接',
      autoApprove: '自动批准',
      autoApproveDesc: '关闭后，Codex 每次想跑命令或改文件都会在这里问你。',
      fullAccess: '允许改文件和跑命令',
      fullAccessDesc: '关闭后 Codex 只能读，不能改任何内容。改动对下一个线程生效。',
      autoWait: '派活后等它做完',
      autoWaitDesc: '关闭后立刻返回，你可以先去干别的。',
      workdir: '工作目录',
      asks: 'Codex 想运行',
      asksFile: 'Codex 想改文件',
      allow: '允许',
      deny: '拒绝',
      empty: '',
    };

    const S = {
      page: { display: 'flex', flexDirection: 'column', gap: 18, padding: '4px 2px', fontSize: 13,
        color: 'var(--dsw-alias-text-primary, #222)' },
      status: { display: 'flex', alignItems: 'center', gap: 8, fontSize: 12.5,
        color: 'var(--dsw-alias-text-secondary, #666)' },
      dot: (on) => ({ width: 8, height: 8, borderRadius: '50%', background: on ? '#22a06b' : '#b6bbc4' }),
      group: { display: 'flex', flexDirection: 'column', gap: 12 },
      row: { display: 'flex', alignItems: 'flex-start', gap: 12 },
      text: { display: 'flex', flexDirection: 'column', gap: 2, minWidth: 0 },
      label: { fontWeight: 550 },
      desc: { fontSize: 12, color: 'var(--dsw-alias-text-secondary, #666)', lineHeight: 1.45 },
      track: (on, disabled) => ({
        width: 34, height: 19, borderRadius: 10, position: 'relative', flex: '0 0 auto', marginTop: 1,
        background: on ? 'var(--dsw-alias-accent, #3b6ef5)' : 'var(--dsw-alias-border-strong, #c9ced6)',
        opacity: disabled ? 0.5 : 1, transition: 'background .15s',
      }),
      knob: (on) => ({ position: 'absolute', top: 2, left: on ? 17 : 2, width: 15, height: 15,
        borderRadius: '50%', background: '#fff', transition: 'left .15s' }),
      ask: { display: 'flex', alignItems: 'center', gap: 10, padding: '8px 12px', borderRadius: 8, fontSize: 12.5,
        background: 'var(--dsw-alias-fill-strong, #fff7e6)',
        border: '1px solid var(--dsw-alias-border-strong, #f0c36d)' },
      cmd: { fontFamily: 'var(--dsw-alias-font-mono, ui-monospace, monospace)', fontSize: 11.5, flex: 1,
        minWidth: 0, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap', opacity: 0.85 },
      btn: (primary) => ({ flex: '0 0 auto', padding: '3px 10px', fontSize: 12, lineHeight: '18px', borderRadius: 6,
        cursor: 'pointer',
        border: '1px solid ' + (primary ? 'var(--dsw-alias-accent, #3b6ef5)' : 'var(--dsw-alias-border-strong, #c9ced6)'),
        background: primary ? 'var(--dsw-alias-accent, #3b6ef5)' : 'transparent',
        color: primary ? '#fff' : 'var(--dsw-alias-text-primary, #222)' }),
      mono: { fontFamily: 'var(--dsw-alias-font-mono, ui-monospace, monospace)', fontSize: 12,
        color: 'var(--dsw-alias-text-secondary, #666)' },
    };

    function Toggle({ label, desc, checked, disabled, onChange }) {
      return h('div', { style: S.row },
        h('label', { style: { display: 'inline-flex', cursor: disabled ? 'default' : 'pointer' } },
          h('input', {
            type: 'checkbox', role: 'switch', checked: !!checked, disabled,
            'aria-checked': !!checked, 'aria-label': label,
            style: { position: 'absolute', opacity: 0, width: 0, height: 0 },
            onChange: (e) => onChange(e.target.checked),
          }),
          h('span', { style: S.track(!!checked, disabled) }, h('span', { style: S.knob(!!checked) }))),
        h('div', { style: S.text },
          h('span', { style: S.label }, label),
          desc ? h('span', { style: S.desc }, desc) : null));
    }

    function Page() {
      const [state, setState] = React.useState(null);
      const [pending, setPending] = React.useState([]);

      const load = React.useCallback(async () => {
        try {
          const [s, a] = await Promise.all([
            fetch(`${DAEMON}/settings`, { signal: AbortSignal.timeout(1500) }),
            fetch(`${DAEMON}/approvals`, { signal: AbortSignal.timeout(1500) }),
          ]);
          if (!s.ok || !a.ok) throw new Error('offline');
          setState(await s.json());
          setPending((await a.json()).pending || []);
        } catch {
          setState(null);
          setPending([]);
        }
      }, []);

      React.useEffect(() => {
        load();
        const timer = setInterval(load, pending.length ? 1500 : 5000);
        return () => clearInterval(timer);
      }, [load, pending.length]);

      const update = async (patch) => {
        setState((prev) => (prev ? { ...prev, ...patch } : prev));
        try {
          const res = await fetch(`${DAEMON}/settings`, {
            method: 'POST', headers: { 'content-type': 'application/json' },
            body: JSON.stringify(patch),
          });
          if (res.ok) setState(await res.json());
        } catch {
          load();
        }
      };

      const decide = async (id, allow) => {
        setPending((list) => list.filter((r) => r.id !== id));
        try {
          await fetch(`${DAEMON}/approval`, {
            method: 'POST', headers: { 'content-type': 'application/json' },
            body: JSON.stringify({ id, allow }),
          });
        } catch {
          /* the request falls back to deny when it times out */
        }
        load();
      };

      const offline = !state;
      return h('div', { style: S.page },
        h('div', { style: { fontWeight: 600, fontSize: 13.5 } }, T.title),
        h('div', { style: S.status },
          h('span', { style: S.dot(!offline) }),
          h('span', null, offline ? T.offline : T.online),
          !offline && state.workdir ? h('span', { style: S.mono }, `· ${state.workdir}`) : null),

        h('div', { style: S.group },
          h(Toggle, { label: T.autoApprove, desc: T.autoApproveDesc, checked: !offline && state.autoApprove,
            disabled: offline, onChange: (v) => update({ autoApprove: v }) }),
          h(Toggle, { label: T.fullAccess, desc: T.fullAccessDesc, checked: !offline && state.fullAccess,
            disabled: offline, onChange: (v) => update({ fullAccess: v }) }),
          h(Toggle, { label: T.autoWait, desc: T.autoWaitDesc, checked: offline ? true : state.autoWait,
            disabled: offline, onChange: (v) => update({ autoWait: v }) })),

        pending.length > 0
          ? h('div', { style: { display: 'flex', flexDirection: 'column', gap: 8 } },
            pending.map((req) => h('div', { key: req.id, style: S.ask, role: 'alert' },
              h('span', null, req.kind === 'files' ? T.asksFile : T.asks),
              h('code', { style: S.cmd, title: req.command || req.method }, req.command || req.method),
              h('button', { style: S.btn(true), onClick: () => decide(req.id, true) }, T.allow),
              h('button', { style: S.btn(false), onClick: () => decide(req.id, false) }, T.deny))))
          : null);
    }

    return {
      inject: ['slots'],
      apply(ctx) {
        ctx.slots.inject('plugins.bundle.config', () => ctx.slots.register({
          name: 'plugins.bundle.config', key: 'aimaster-harness-bridge', order: 20,
        }, (props = {}) => (props.view === 'summary' ? null : h(Page))));
      },
    };
  },
});
