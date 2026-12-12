import { API, PANEL_HEADERS, t, tp, tpv } from '../main.js';
import { W } from '../registry.js';
import { api, en, every, h, haptic, toast } from './helpers.js';

function fmtMem(used, total) {
  if (used == null || total == null || total <= 0) return '';
  const gb = (b) => b >= 1073741824 ? `${(b / 1073741824).toFixed(1)}G` : `${Math.round(b / 1048576)}M`;
  return `${gb(used)}/${gb(total)}`;
}

// Proxmox VE nodes, VMs (QEMU) and containers (LXC). Tap a guest for start / shutdown / reboot (when allowed).
W.proxmox = {
  needs: ['tick'],
  create(box, { o }) {
    const serverFilter = String(o.server || '').toLowerCase();
    const typesFilter = String(o.types || 'all').toLowerCase();
    const filter = String(o.filter || '').toLowerCase();
    let data = null, open = null, busy = null, lastKey = '';

    const head = h('div', 'w-title', o.title || en('Proxmox'), h('span', 'dk-count'));
    const nodeBar = h('div', 'empty', '');
    nodeBar.style.cssText = 'font-size:11px;padding:0 2px 4px;text-align:left;opacity:.85';
    const list = h('div', 'dk-list');
    box.append(head, nodeBar, list);

    const act = async (g, action) => {
      haptic();
      busy = g.id;
      render(true);
      try {
        const r = await fetch(`${API}/proxmox/${encodeURIComponent(g.id)}/${action}`, {
          method: 'POST', cache: 'no-store', headers: PANEL_HEADERS
        });
        const j = await r.json().catch(() => ({}));
        if (!r.ok) toast(j.error || `${g.name}: ${action} failed`, 'err');
        else toast(`${g.name}: ${action}`, 'ok');
      } catch (_) {
        toast(t('panel.pcNoAnswer'), 'err');
      }
      busy = null;
      open = null;
      await load();
      render(true);
    };

    const load = async () => { try { data = await api('/proxmox'); } catch (_) {} };

    const render = (force = false) => {
      const snap = data?.snapshot;
      const nodes = (snap?.nodes || []).filter((n) => !serverFilter || n.server.toLowerCase() === serverFilter);
      const matched = (snap?.guests || []).filter((g) =>
        (!serverFilter || g.server.toLowerCase() === serverFilter)
        && (typesFilter === 'all' || g.type === typesFilter)
        && (!filter || g.name.toLowerCase().includes(filter) || String(g.vmid).includes(filter) || g.node.toLowerCase().includes(filter)));
      const items = o.stopped === false ? matched.filter((g) => g.status === 'running') : matched;

      const key = JSON.stringify([!!data, snap?.available, snap?.error, snap?.updated === 0, nodes, items, data?.control, open, busy, box.clientHeight]);
      if (!force && key === lastKey) return;
      lastKey = key;

      const running = items.filter((g) => g.status === 'running').length;
      head.querySelector('.dk-count').textContent = snap?.available && (!snap.error || items.length) ? ` ${running}/${matched.length}` : '';

      if (o.showNode !== false && nodes.length) {
        nodeBar.hidden = false;
        nodeBar.textContent = nodes.map((n) => {
          const cpu = n.cpuPct != null ? `${n.cpuPct.toFixed(0)}%` : '-';
          const mem = fmtMem(n.memUsed, n.memTotal);
          return `${n.node}: CPU ${cpu}${mem ? ' · ' + mem : ''}`;
        }).join(' | ');
      } else {
        nodeBar.hidden = true;
      }

      if (!data || (!snap?.updated && !snap?.error)) { list.replaceChildren(h('div', 'empty', t('w.loading'))); return; }
      if (!snap.available || (snap.error && !items.length && !nodes.length)) {
        list.replaceChildren(h('div', 'empty', snap.error || 'Proxmox is not configured'));
        return;
      }
      if (!items.length) {
        const msg = matched.length
          ? tpv('No running containers ({n} stopped)', { n: matched.length })
          : filter ? tpv('No containers match "{filter}"', { filter: o.filter }) : 'No VMs or LXC';
        list.replaceChildren(h('div', 'empty', msg));
        return;
      }

      list.replaceChildren(...items.map((g) => {
        const st = g.status === 'running' ? 'ok' : g.status === 'paused' ? 'warn' : 'off';
        const kindLabel = g.type === 'lxc' ? 'CT' : 'VM';
        const sub = `${kindLabel} ${g.vmid} · ${g.node}${g.server ? ' (' + g.server + ')' : ''}`;
        const stat = busy === g.id
          ? '…'
          : g.status === 'running'
            ? `${g.cpuPct != null ? g.cpuPct.toFixed(1) + '%' : 'up'}${g.memUsed != null ? ' · ' + fmtMem(g.memUsed, g.memTotal) : ''}`
            : g.status;

        const row = h('div', 'dk-row ' + st + (open === g.id ? ' open' : ''),
          h('span', 'dk-dot'),
          h('span', 'dk-name', g.name, h('small', null, ' ' + sub)),
          h('span', 'dk-stat', stat));

        row.addEventListener('click', () => {
          if (!data.control) { toast(tp('Turn on "Allow start / stop" in the widget settings on the PC')); return; }
          haptic();
          open = open === g.id ? null : g.id;
          render(true);
        });

        if (open !== g.id) return row;
        const btn = (label, action, cls = '') => {
          const b = h('button', 'dk-btn ' + cls, label);
          b.addEventListener('click', (e) => { e.stopPropagation(); act(g, action); });
          return b;
        };
        const acts = g.status === 'running'
          ? [btn('↻ Reboot', 'reboot'), btn('⏻ Shutdown', 'shutdown', 'danger'), btn('■ Stop', 'stop', 'danger')]
          : [btn('▶ Start', 'start', 'go')];
        return h('div', 'dk-wrap', row, h('div', 'dk-acts', ...acts));
      }));
    };

    const tick = every(5000, async () => { await load(); render(); });
    return { update: () => { tick(); render(); } };
  },
};
