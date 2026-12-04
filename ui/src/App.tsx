import { ContextMenu, type MenuItem } from './ContextMenu';
import { allScreens, getScreen, sleep, type ScreenHandle } from './mcpScreens';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { api, getPlatform, isNative, onEvent, type VmAction, type VmState, type BulkLogin } from './bridge';
import { emptyServer, isTerminalProtocol, type Identity, type KeyInfo, type Server, type SessionStatus, type SourceInfo, type SourceStatus } from './types';
import { Unlock } from './Unlock';
import { CommandPalette, type PaletteAction } from './CommandPalette';
import { HostPanel } from './HostPanel';
import { PromptDialog } from './Prompt';
import { clearLastValues } from './snippetVars';
import { offerUpdate } from './updates';
import { SessionCloseContext } from './SessionFrame';
import { Keychain } from './Keychain';
import { SourcePage } from './SourcePage';
import { SourceConflictDialog } from './SourceConflictDialog';
import { McpPage } from './McpPage';
import { ImportPage, type ImportKind } from './ImportPage';
import { VmwareImportDialog } from './VmwareImport';
import { TerminalView } from './TerminalView';
import { VncView } from './VncView';
import { WebView } from './WebView';
import { RdpView } from './RdpView';
import { SftpView } from './SftpView';
import { SnippetsPage } from './SnippetsPage';
import { ForwardsPage } from './ForwardsPage';
import { KnownHostsPage } from './KnownHostsPage';
import { LogsPage } from './LogsPage';
import { HostTile } from './HostTile';
import { SettingsPage } from './SettingsPage';
import { WindowControls } from './WindowControls';
import { SplitView, type SplitPane } from './SplitView';
import { TerminalPool, TerminalSlot } from './TerminalPool';
import { pointerDrag, useFlip } from './dragArrange';
import { HostsPage, sectionKey } from './HostsPage';
import { effectiveTheme, getUiSettings, onTheme, setUiSettings } from './uiSettings';
import { readTextAuto } from './files';
import { IconClock, IconClose, IconCloud, IconCode, IconDuplicate, IconFolder, IconForward, IconGrid, IconKey, IconLock, IconMoon, IconPlus, IconRefresh, IconServer, IconSettings, IconShield, IconSparkle, IconSun, IconUpload } from './Icons';
import { askConfirm, ConfirmHost } from './Confirm';

const readLocal = (key: string, fallback: string) => {
  try {
    return localStorage.getItem(key) ?? fallback;
  } catch {
    return fallback;
  }
};
const writeLocal = (key: string, value: string) => {
  try {
    localStorage.setItem(key, value);
  } catch {
    /* storage not available - the app then simply does not remember it */
  }
};

type Phase = 'loading' | 'locked' | 'ready';
type Section = 'hosts' | 'keys' | 'snippets' | 'forwards' | 'knownhosts' | 'logs' | 'cloud' | 'import' | 'mcp' | 'settings';
type Theme = 'light' | 'dark';
interface Tab {
  id: string;
  serverId: string;
  kind: 'session' | 'sftp' | 'split';
  panes?: SplitPane[];
  /** Split view: typing goes to all panes. */
  broadcast?: boolean;
  reconnectKey: number;
}
interface Toast {
  id: number;
  msg: string;
  kind: 'ok' | 'error';
}
interface PanelState {
  server: Server;
  key: number;
}
const HOME = 'home';

export function App() {
  const [phase, setPhase] = useState<Phase>('loading');
  const [vaultExists, setVaultExists] = useState(true);
  const [servers, setServers] = useState<Server[]>([]);
  const [keys, setKeys] = useState<KeyInfo[]>([]);
  const [identities, setIdentities] = useState<Identity[]>([]);
  const [groupOrder, setGroupOrder] = useState<string[]>([]);
  const [sourceInfo, setSourceInfo] = useState<SourceInfo | null>(null);
  const [sourceStatus, setSourceStatus] = useState<SourceStatus>({ kind: 'local', state: 'local', message: '' });
  const [conflictHidden, setConflictHidden] = useState(false);
  const [tabs, setTabs] = useState<Tab[]>([]);
  const [statuses, setStatuses] = useState<Record<string, SessionStatus>>({});
  const [active, setActive] = useState<string>(HOME);
  const [section, setSection] = useState<Section>('hosts');
  const [query, setQuery] = useState('');
  const [paletteOpen, setPaletteOpen] = useState(false);
  const [panel, setPanel] = useState<PanelState | null>(null);
  const [toasts, setToasts] = useState<Toast[]>([]);
  const [theme, setThemeState] = useState<Theme>(effectiveTheme);
  const [mcpRunning, setMcpRunning] = useState(false);

  // Workspaces: top level of the host list (e.g. a teacher). Which one is open and empty, newly created
  // workspaces are remembered by this device only; which host belongs where is stored in the vault and synced.
  const [workspace, setWorkspaceRaw] = useState(() => readLocal('msv-workspace', ''));
  const [localWorkspaces, setLocalWorkspaces] = useState<string[]>(() => {
    try {
      return JSON.parse(readLocal('msv-workspaces', '[]')) as string[];
    } catch {
      return [];
    }
  });

  // Shells of this PC can be opened like hosts, but they are not saved anywhere.
  const [shells, setShells] = useState<{ id: string; name: string }[]>([]);
  const shellHosts = useMemo<Server[]>(
    () => shells.map((sh) => ({ ...emptyServer(), id: `local:${sh.id}`, name: sh.name, host: sh.id, port: 0, protocol: 'local' })),
    [shells],
  );
  const byId = useMemo(() => new Map([...servers, ...shellHosts].map((s) => [s.id, s])), [servers, shellHosts]);
  useEffect(() => {
    void api.shellList().then(setShells).catch(() => undefined);
  }, []);
  const workspaces = useMemo(
    () => [...new Set([...servers.map((s) => s.workspace).filter(Boolean), ...localWorkspaces])].sort((a, b) => a.localeCompare(b)),
    [servers, localWorkspaces],
  );
  const activeWorkspace = workspaces.includes(workspace) ? workspace : '';
  const groups = useMemo(() => [...new Set(servers.map((s) => s.group).filter(Boolean))].sort(), [servers]);
  const openServerIds = useMemo(() => new Set(tabs.map((t) => t.serverId)), [tabs]);
  const themeClass = theme === 'light' ? 'theme-light' : 'theme-dark';

  const toggleTheme = () => setUiSettings({ themeMode: theme === 'light' ? 'dark' : 'light' });
  useEffect(() => onTheme(setThemeState), []);

  // Never let dropping a local file or link navigate the app window away from the trusted UI.
  useEffect(() => {
    const prevent = (e: DragEvent) => e.preventDefault();
    window.addEventListener('dragover', prevent);
    window.addEventListener('drop', prevent);
    return () => {
      window.removeEventListener('dragover', prevent);
      window.removeEventListener('drop', prevent);
    };
  }, []);

  // ---------------------------------------------------------------- Toasts
  const toast = useCallback((msg: string, kind: 'ok' | 'error' = 'ok') => {
    const id = Date.now() + Math.random();
    setToasts((prev) => [...prev, { id, msg, kind }]);
    setTimeout(() => setToasts((prev) => prev.filter((t) => t.id !== id)), kind === 'error' ? 7000 : 3200);
  }, []);

  // ---------------------------------------------------------------- Loading
  const refresh = useCallback(async () => {
    const [s, k, ids, src, order] = await Promise.all([api.serversList(), api.keysList(), api.identitiesList(), api.sourceGet(), api.groupsList()]);
    setGroupOrder(order);
    setServers(s);
    setKeys(k);
    setIdentities(ids);
    setSourceInfo(src.info);
    setSourceStatus(src.status);
  }, []);

  useEffect(() => {
    api.vaultStatus().then(async (st) => {
      setVaultExists(st.exists);
      if (st.unlocked) {
        await refresh();
        setPhase('ready');
      } else setPhase('locked');
    });
  }, [refresh]);

  useEffect(() => {
    void api.mcpStatus().then((m) => setMcpRunning(m.running)).catch(() => undefined);
  }, []);

  useEffect(
    () =>
      onEvent((e) => {
        if (e.event === 'source.status') {
          setSourceStatus({ kind: e.kind, state: e.state, message: e.message, lastSaved: e.lastSaved });
          if (e.state !== 'conflict') setConflictHidden(false);
        } else if (e.event === 'mcp.status') setMcpRunning(e.running);
        else if (e.event === 'vault.changed') void refresh();
        else if (e.event === 'vault.replaced') void lockAfterReplace();
      }),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [refresh],
  );

  async function onUnlocked() {
    await refresh();
    setPhase('ready');
  }

  async function lockAfterReplace() {
    setServers([]);
    setKeys([]);
    setIdentities([]);
    setTabs([]);
    setStatuses({});
    setPanel(null);
    setActive(HOME);
    setVaultExists(true);
    setPhase('locked');
    toast('The vault was changed on another device (new master password). Unlock with the new password.');
  }

  async function lock() {
    await api.vaultLock();
    setServers([]);
    setKeys([]);
    setIdentities([]);
    setTabs([]);
    setStatuses({});
    setPanel(null);
    setActive(HOME);
    setVaultExists(true);
    setPhase('locked');
  }

  // ---------------------------------------------------------------- Tabs
  const goTo = useCallback((s: Section) => {
    setSection(s);
    setActive(HOME);
    setPanel(null);
  }, []);

  const open = useCallback(
    async (s: Server, forceNew = false, kind: 'session' | 'sftp' = 'session') => {
      setPaletteOpen(false);
      setPanel(null);
      setQuery('');
      if (s.protocol === 'teamviewer') {
        try {
          await api.teamviewerOpen(s.id);
          toast(`Opening TeamViewer for ${s.name}…`);
          const updated = await api.serversTouch(s.id);
          setServers((prev) => prev.map((x) => (x.id === updated.id ? updated : x)));
        } catch (e) {
          toast((e as Error).message, 'error');
        }
        return;
      }
      const existing = forceNew ? undefined : tabs.find((t) => t.serverId === s.id && t.kind === kind);
      if (existing) setActive(existing.id);
      else {
        const t: Tab = { id: crypto.randomUUID(), serverId: s.id, kind, reconnectKey: 0 };
        setTabs((prev) => [...prev, t]);
        setActive(t.id);
      }
      if (s.protocol === 'local') return;
      try {
        const updated = await api.serversTouch(s.id);
        setServers((prev) => prev.map((x) => (x.id === updated.id ? updated : x)));
      } catch {
        /* "last used" is not critical */
      }
    },
    [tabs, toast],
  );

  const closeTab = useCallback(
    (id: string) => {
      const i = tabs.findIndex((t) => t.id === id);
      const next = tabs.filter((t) => t.id !== id);
      setTabs(next);
      setStatuses((prev) => {
        const { [id]: _gone, ...rest } = prev;
        return rest;
      });
      if (active === id) setActive(next[Math.min(i, next.length - 1)]?.id ?? HOME);
    },
    [tabs, active],
  );

  // ---------------------------------------------------------------- AI tools (MCP) operating remote screens
  const mcpDeps = useRef({ open, serversById: byId, setActive, closeTab, active, tabs });
  mcpDeps.current = { open, serversById: byId, setActive, closeTab, active, tabs };
  useEffect(() => {
    const describe = (h: ScreenHandle) => ({ screen: h.id, host: h.name, kind: h.kind, state: h.state(), ...(h.size() ?? {}) });
    const run = async (op: string, args: Record<string, unknown>): Promise<unknown> => {
      const d = mcpDeps.current;
      const num = (k: string) => Number(args[k] ?? 0);
      if (op === 'list') return allScreens().map(describe);
      if (op === 'open') {
        // a host that was just added by an AI tool may not be in the list yet
        let server = d.serversById.get(String(args.serverId));
        for (let i = 0; !server && i < 20; i++) {
          await sleep(150);
          server = mcpDeps.current.serversById.get(String(args.serverId));
        }
        if (!server) throw new Error('Host not found.');
        if (server.protocol === 'rdp' && (await getPlatform()).platform !== 'linux')
          throw new Error('RDP screens can only be operated by AI tools in the Linux app for now (Windows uses the native RDP control). VNC hosts work on both systems; for RDP use terminals or files on the server instead.');
        const found = () => allScreens().find((h) => h.serverId === server.id && h.state() === 'connected');
        if (!found()) {
          await d.open(server, false, 'session');
          const deadline = Date.now() + 55000;
          while (!found() && Date.now() < deadline) {
            const failed = allScreens().find((h) => h.serverId === server.id && h.state() === 'error');
            if (failed) throw new Error('The connection to ' + server.name + ' failed. Look at the tab in the window for the reason.');
            await sleep(300);
          }
        }
        const h = found();
        if (!h) throw new Error('Timed out while connecting to ' + server.name + '.');
        d.setActive(h.id);
        await sleep(400);
        return describe(h);
      }
      const h = getScreen(String(args.screen));
      if (!h) throw new Error('No such screen. Use screen_list or screen_open.');
      if (op === 'close') {
        d.closeTab(h.id);
        return 'Closed.';
      }
      if (h.state() !== 'connected') throw new Error('The screen is not connected (state: ' + h.state() + ').');
      if (d.active !== h.id) {
        d.setActive(h.id); // a hidden tab has no size on the page
        await sleep(350);
      }
      switch (op) {
        case 'screenshot': {
          const png = await h.screenshot();
          const size = h.size();
          return { png, width: size?.width ?? 0, height: size?.height ?? 0 };
        }
        case 'move':
          return h.move(num('x'), num('y'));
        case 'click':
          return h.click(num('x'), num('y'), (args.button as 'left' | 'right' | 'middle') ?? 'left', Boolean(args.double));
        case 'drag':
          return h.drag(num('fromX'), num('fromY'), num('toX'), num('toY'));
        case 'scroll':
          return h.scroll(num('x'), num('y'), num('amount'));
        case 'type':
          return h.type(String(args.text ?? ''), args.method === 'keys' ? 'keys' : 'unicode');
        case 'key':
          return h.key(String(args.keys ?? ''));
        default:
          throw new Error('Unknown screen action: ' + op);
      }
    };
    return onEvent((e) => {
      if (e.event !== 'mcp.screen') return;
      run(e.op, e.args)
        .then((result) => api.mcpScreenReply(e.requestId, true, result ?? null))
        .catch((err: Error) => api.mcpScreenReply(e.requestId, false, undefined, err.message));
    });
  }, []);

  const reconnect = useCallback(
    (id: string) => setTabs((prev) => prev.map((t) => (t.id === id ? { ...t, reconnectKey: t.reconnectKey + 1 } : t))),
    [],
  );

  const duplicate = useCallback(
    (id: string) => {
      const t = tabs.find((x) => x.id === id);
      if (!t) return;
      if (t.kind === 'split') {
        // clone the whole split view: same hosts, new sessions
        const panes: SplitPane[] = (t.panes ?? []).map((p) => ({ id: crypto.randomUUID(), serverId: p.serverId, reconnectKey: 0 }));
        const copy: Tab = { id: crypto.randomUUID(), serverId: t.serverId, kind: 'split', panes, reconnectKey: 0 };
        setTabs((prev) => {
          const i = prev.findIndex((x) => x.id === id);
          return [...prev.slice(0, i + 1), copy, ...prev.slice(i + 1)];
        });
        setActive(copy.id);
        return;
      }
      const s = byId.get(t.serverId);
      if (s) void open(s, true, t.kind);
    },
    [tabs, byId, open],
  );

  // Power state of imported VMs (Proxmox, VMware): looked at while the host list is visible
  const [vmStates, setVmStates] = useState<Record<string, VmState>>({});
  const hasVms = useMemo(() => servers.some((s) => s.proxmoxRef || s.vmwareRef), [servers]);
  const loadVmStates = useCallback(() => {
    if (!isNative) return Promise.resolve();
    return api.vmsStatus().then(setVmStates).catch(() => undefined);
  }, []);
  useEffect(() => {
    if (!hasVms || active !== HOME || section !== 'hosts') return;
    void loadVmStates();
    const id = window.setInterval(() => void loadVmStates(), 15000);
    return () => window.clearInterval(id);
  }, [hasVms, active, section, loadVmStates]);
  const vmPower = useCallback(
    async (s: Server, action: VmAction) => {
      const labels: Record<VmAction, string> = { start: 'Starting', shutdown: 'Shutting down', reboot: 'Restarting', suspend: 'Suspending', stop: 'Stopping' };
      try {
        await api.vmsPower(s.id, action);
        toast(`${labels[action]} ${s.name}…`);
        // look again a few times: the state changes a moment later
        for (const wait of [1500, 3000, 5000, 8000]) {
          await new Promise((r) => setTimeout(r, wait));
          await loadVmStates();
        }
      } catch (e) {
        toast((e as Error).message, 'error');
      }
    },
    [toast, loadVmStates],
  );

  // Right-click menu of a tab
  const [tabMenu, setTabMenu] = useState<{ x: number; y: number; id: string } | null>(null);
  const closeTabs = useCallback(
    (keep: (t: Tab, index: number) => boolean, from: string) => {
      const next = tabs.filter(keep);
      setTabs(next);
      setStatuses((prev) => Object.fromEntries(Object.entries(prev).filter(([k]) => next.some((t) => t.id === k))));
      if (!next.some((t) => t.id === active)) setActive(next.some((t) => t.id === from) ? from : (next[next.length - 1]?.id ?? HOME));
    },
    [tabs, active],
  );
  const tabMenuItems = (id: string): MenuItem[] => {
    const i = tabs.findIndex((t) => t.id === id);
    return [
      { label: 'Duplicate tab', icon: <IconDuplicate size={14} />, onClick: () => duplicate(id) },
      { label: 'Reconnect', icon: <IconRefresh size={14} />, onClick: () => reconnect(id) },
      { label: 'Close', icon: <IconClose size={14} />, onClick: () => closeTab(id), separator: true },
      { label: 'Close other tabs', onClick: () => closeTabs((t) => t.id === id, id), disabled: tabs.length < 2 },
      { label: 'Close tabs to the right', onClick: () => closeTabs((_t, idx) => idx <= i, id), disabled: i < 0 || i >= tabs.length - 1 },
    ];
  };

  const cycle = useCallback(
    (dir: 1 | -1) => {
      const order = [HOME, ...tabs.map((t) => t.id)];
      const i = order.indexOf(active);
      setActive(order[(i + dir + order.length) % order.length]);
    },
    [tabs, active],
  );

  // ---------------------------------------------------------------- Rearranging tabs (drag them, or Ctrl+Shift+PageUp/PageDown)
  const [dragTab, setDragTab] = useState<string | null>(null);
  /** What a release over the window would do right now. */
  const [splitDrop, setSplitDrop] = useState<{ side: 'left' | 'right'; partner: string } | { problem: string } | null>(null);
  const tabbarRef = useRef<HTMLDivElement>(null);
  const bodyRef = useRef<HTMLDivElement>(null);
  useFlip(tabbarRef);
  const terminals = useRef(new Map<string, HTMLDivElement>());
  const senders = useRef(new Map<string, (text: string) => void>());
  /** Tabs in the order they were looked at, the latest last. */
  const recent = useRef<string[]>([]);
  useEffect(() => {
    if (active !== HOME) recent.current = [...recent.current.filter((id) => id !== active), active];
  }, [active]);

  const moveTab = useCallback((id: string, targetId: string, after: boolean) => {
    setTabs((prev) => {
      const item = prev.find((t) => t.id === id);
      if (!item || id === targetId) return prev;
      const rest = prev.filter((t) => t.id !== id);
      const to = rest.findIndex((t) => t.id === targetId);
      if (to < 0) return prev;
      rest.splice(after ? to + 1 : to, 0, item);
      return rest.every((t, i) => t === prev[i]) ? prev : rest;
    });
  }, []);

  /** Only terminals can stand side by side. */
  const isTerminalTab = (t: Tab) => t.kind === 'split' || (t.kind === 'session' && isTerminalProtocol(byId.get(t.serverId)?.protocol ?? 'ssh'));
  const panesOf = (t: Tab): SplitPane[] => (t.kind === 'split' ? (t.panes ?? []) : [{ id: t.id, serverId: t.serverId, reconnectKey: t.reconnectKey }]);

  /** What the dragged tab would share the window with: the one on screen, or else the terminal looked at last. */
  function splitPartner(dragged: Tab): Tab | undefined {
    const candidates = tabs.filter((t) => t.id !== dragged.id && isTerminalTab(t));
    const shown = candidates.find((t) => t.id === active);
    if (shown || (active !== dragged.id && active !== HOME)) return shown;
    const seen = [...recent.current].reverse();
    for (const id of seen) {
      const t = candidates.find((c) => c.id === id);
      if (t) return t;
    }
    return candidates[candidates.length - 1];
  }

  /** Puts two tabs into one split view. The sessions keep running: their terminals only get new places. */
  function mergeIntoSplit(draggedId: string, partnerId: string, side: 'left' | 'right') {
    const dragged = tabs.find((t) => t.id === draggedId);
    const partner = tabs.find((t) => t.id === partnerId);
    if (!dragged || !partner) return;
    const panes = side === 'left' ? [...panesOf(dragged), ...panesOf(partner)] : [...panesOf(partner), ...panesOf(dragged)];
    const split: Tab = { id: partner.kind === 'split' ? partner.id : crypto.randomUUID(), serverId: panes[0].serverId, kind: 'split', panes, reconnectKey: 0, broadcast: false };
    setTabs((prev) => prev.flatMap((t) => (t.id === partnerId ? [split] : t.id === draggedId ? [] : [t])));
    setPanel(null);
    setActive(split.id);
  }

  /** A pane gets its own tab again, right after the split view. */
  function popOut(splitId: string, paneId: string) {
    const pane = tabs.find((t) => t.id === splitId)?.panes?.find((p) => p.id === paneId);
    if (!pane) return;
    setTabs((prev) =>
      prev.flatMap((t) =>
        t.id === splitId
          ? [{ ...t, panes: t.panes!.filter((p) => p.id !== paneId) }, { id: pane.id, serverId: pane.serverId, kind: 'session' as const, reconnectKey: pane.reconnectKey }]
          : [t],
      ),
    );
    setActive(pane.id);
  }

  // A split view with only one terminal left is an ordinary tab again (same terminal, same session).
  useEffect(() => {
    if (!tabs.some((t) => t.kind === 'split' && (t.panes?.length ?? 0) < 2)) return;
    const gone = tabs.find((t) => t.id === active && t.kind === 'split' && (t.panes?.length ?? 0) < 2);
    if (gone) setActive(gone.panes?.[0]?.id ?? HOME);
    setTabs((prev) =>
      prev.flatMap((t) => {
        if (t.kind !== 'split' || (t.panes?.length ?? 0) >= 2) return [t];
        const [last] = t.panes ?? [];
        return last ? [{ id: last.id, serverId: last.serverId, kind: 'session' as const, reconnectKey: last.reconnectKey }] : [];
      }),
    );
  }, [tabs, active]);

  function startTabDrag(down: React.PointerEvent<HTMLElement>, tab: Tab) {
    let drop: { side: 'left' | 'right'; partner: string } | null = null;
    const finish = () => {
      setDragTab(null);
      setSplitDrop(null);
    };
    pointerDrag(down, down.currentTarget, {
      onStart: () => setDragTab(tab.id),
      onOver: (hit, x, y) => {
        const bar = tabbarRef.current!.getBoundingClientRect();
        const body = bodyRef.current!.getBoundingClientRect();
        drop = null;
        if (y <= bar.bottom + 6) {
          // in the tab bar: change the order
          setSplitDrop(null);
          const over = hit?.closest<HTMLElement>('[data-tab]');
          if (over && over.dataset.tab !== tab.id) {
            const r = over.getBoundingClientRect();
            moveTab(tab.id, over.dataset.tab!, x > r.left + r.width / 2);
          } else if (hit?.closest('.tab-add')) {
            const last = [...tabbarRef.current!.querySelectorAll<HTMLElement>('[data-tab]')].pop()?.dataset.tab;
            if (last && last !== tab.id) moveTab(tab.id, last, true);
          }
          return;
        }
        // pulled into the window: the right or left half makes a split view
        if (!isTerminalTab(tab)) return setSplitDrop({ problem: 'Only terminals can be put side by side' });
        const partner = splitPartner(tab);
        if (!partner) return setSplitDrop({ problem: tabs.some((t) => t.id !== tab.id && isTerminalTab(t)) ? 'Open the terminal you want beside it first' : 'Open a second terminal for a split view' });
        const side = x > body.left + body.width / 2 ? 'right' : 'left';
        drop = { side, partner: partner.id };
        // show what the tab will stand beside
        if (active !== partner.id) setActive(partner.id);
        setSplitDrop(drop);
      },
      onDrop: () => {
        if (drop) mergeIntoSplit(tab.id, drop.partner, drop.side);
        finish();
      },
      onCancel: finish,
      landing: () => (drop ? null : (tabbarRef.current?.querySelector(`[data-tab="${tab.id}"]`) ?? null)),
    });
  }

  const tabName = (id: string) => {
    const t = tabs.find((x) => x.id === id);
    return !t ? '' : t.kind === 'split' ? 'the split view' : (byId.get(t.serverId)?.name ?? '');
  };

  /** The state of a split view: the worst of its terminals. */
  const splitStatus = (t: Tab): SessionStatus => {
    const all = (t.panes ?? []).map((p) => statuses[p.id] ?? 'connecting');
    return all.includes('error') ? 'error' : all.includes('connecting') ? 'connecting' : all.length > 0 && all.every((s) => s === 'closed') ? 'closed' : 'connected';
  };

  const shiftTab = useCallback((id: string, dir: -1 | 1) => {
    setTabs((prev) => {
      const i = prev.findIndex((t) => t.id === id);
      const j = i + dir;
      if (i < 0 || j < 0 || j >= prev.length) return prev;
      const next = [...prev];
      [next[i], next[j]] = [next[j], next[i]];
      return next;
    });
  }, []);

  const setStatus = useCallback((id: string, s: SessionStatus) => setStatuses((prev) => (prev[id] === s ? prev : { ...prev, [id]: s })), []);

  // ---------------------------------------------------------------- Panel
  const openPanel = useCallback((server: Server) => {
    if (server.protocol !== 'local') setPanel((p) => ({ server, key: (p?.key ?? 0) + 1 }));
  }, []);
  const newHost = useCallback(() => {
    setSection('hosts');
    setActive(HOME);
    openPanel({ ...emptyServer(), workspace: activeWorkspace });
  }, [openPanel, activeWorkspace]);

  // ---------------------------------------------------------------- Keyboard shortcuts
  // Inside a terminal, plain Ctrl combinations belong to the shell (Ctrl+K, Ctrl+W, ...). Therefore:
  //   Ctrl+K  (not in a terminal)  /  Ctrl+Shift+K (everywhere)  -> quick connect
  //   Ctrl+Tab, Ctrl+Shift+Tab  -> switch tab          Ctrl+1…9 -> tab directly
  //   Ctrl+Shift+W / N / D      -> close tab / new host / duplicate session
  useEffect(() => {
    if (phase !== 'ready') return;
    function onKey(e: KeyboardEvent) {
      if (!e.ctrlKey && !e.metaKey) return;
      const key = e.key.toLowerCase();
      const inTerminal = !!(document.activeElement as HTMLElement | null)?.closest('.xterm');
      let handled = true;

      if (key === 'k' && (e.shiftKey || !inTerminal)) setPaletteOpen((o) => !o);
      else if (e.key === 'Tab') cycle(e.shiftKey ? -1 : 1);
      else if (/^[1-9]$/.test(e.key) && !e.shiftKey) {
        const n = Number(e.key);
        setActive(n === 1 ? HOME : (tabs[n - 2]?.id ?? active));
      } else if (e.shiftKey && (e.key === 'PageUp' || e.key === 'PageDown')) {
        if (active !== HOME) shiftTab(active, e.key === 'PageUp' ? -1 : 1);
      } else if (key === 'w' && e.shiftKey) {
        if (active !== HOME) closeTab(active);
      } else if (key === 'n' && e.shiftKey) newHost();
      else if (key === 'd' && e.shiftKey) {
        if (active !== HOME) duplicate(active);
      } else handled = false;

      if (handled) {
        e.preventDefault();
        e.stopPropagation();
      }
    }
    window.addEventListener('keydown', onKey, true); // capture: before xterm
    return () => window.removeEventListener('keydown', onKey, true);
  }, [phase, tabs, active, cycle, closeTab, duplicate, newHost, shiftTab]);

  // Auto-lock after inactivity (setting "Security")
  const lastActivity = useRef(Date.now());
  useEffect(() => {
    if (phase !== 'ready') return;
    lastActivity.current = Date.now();
    const touch = () => (lastActivity.current = Date.now());
    const events = ['mousemove', 'mousedown', 'keydown', 'wheel', 'touchstart'] as const;
    events.forEach((e) => window.addEventListener(e, touch, true));
    const offMcp = onEvent((e) => {
      if (e.event === 'mcp.activity' && getUiSettings().mcpKeepUnlocked) lastActivity.current = Date.now();
    });
    const timer = window.setInterval(() => {
      const minutes = getUiSettings().autoLockMinutes;
      if (minutes > 0 && Date.now() - lastActivity.current > minutes * 60_000) void lock();
    }, 15_000);
    return () => {
      events.forEach((e) => window.removeEventListener(e, touch, true));
      offMcp();
      window.clearInterval(timer);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [phase]);

  // An open edit drawer follows the tab: switching to another host tab shows that host's edit panel
  // (a split tab or an unsaved new host keeps / closes it as before).
  useEffect(() => {
    if (active === HOME) return;
    const tab = tabs.find((t) => t.id === active);
    setPanel((p) => {
      if (!p || !p.server.id) return p;
      if (!tab || tab.kind === 'split') return null;
      const s = byId.get(tab.serverId);
      if (!s || s.id === p.server.id) return p;
      if (s.protocol === 'local') return null;
      return { server: s, key: p.key + 1 };
    });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active]);

  // Once per start: look for a newer version (can be switched off in Settings).
  const updateAsked = useRef(false);
  useEffect(() => {
    if (!isNative || phase !== 'ready' || updateAsked.current || !getUiSettings().checkUpdates) return;
    updateAsked.current = true;
    void api
      .updateCheck()
      .then((u) => (u.available ? offerUpdate(u, toast) : undefined))
      .catch(() => undefined);
  }, [phase, toast]);

  // RDP is a native window above the UI -> hide it briefly while overlays are open
  const drawerOpen = panel !== null && active !== HOME;
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [vmwareOpen, setVmwareOpen] = useState(false);
  const overlayOpen = paletteOpen || drawerOpen || confirmOpen || vmwareOpen || tabMenu !== null || splitDrop !== null; // the tab menu hangs over the RDP area too
  useEffect(() => {
    if (isNative && phase === 'ready') void api.rdpSuspend(overlayOpen).catch(() => undefined);
  }, [overlayOpen, phase]);

  // ---------------------------------------------------------------- Save / delete / import
  const save = useCallback(async (s: Server): Promise<Server> => {
    const saved = await api.serversSave(s);
    setServers((prev) => (prev.some((x) => x.id === saved.id) ? prev.map((x) => (x.id === saved.id ? saved : x)) : [...prev, saved]));
    setPanel((p) => (p ? { ...p, server: saved } : p));
    return saved;
  }, []);

  async function connectFromPanel(draft: Server) {
    const saved = await save(draft);
    await open(saved);
  }

  async function sftpFromPanel(draft: Server) {
    const saved = await save(draft);
    await open(saved, false, 'sftp');
  }

  /** Removes the hosts from the list and closes their tabs (also single panes of the split view). */
  function dropHosts(ids: Set<string>) {
    setServers((prev) => prev.filter((x) => !ids.has(x.id)));
    setTabs((prev) =>
      prev.flatMap((t) => {
        if (t.kind !== 'split') return ids.has(t.serverId) ? [] : [t];
        const panes = (t.panes ?? []).filter((p) => !ids.has(p.serverId));
        return panes.length === 0 ? [] : [{ ...t, panes, serverId: panes[0].serverId }];
      }),
    );
    setActive(HOME);
    setPanel(null);
  }

  async function remove(s: Server) {
    await api.serversDelete(s.id);
    dropHosts(new Set([s.id]));
  }

  async function removeImported(connectionId: string): Promise<number> {
    const ids = new Set(servers.filter((s) => s.proxmoxRef.startsWith(connectionId + ':')).map((s) => s.id));
    const r = await api.proxmoxRemoveImported(connectionId);
    dropHosts(ids);
    return r.removed;
  }

  async function removeImportedVmware(): Promise<number> {
    const ids = new Set(servers.filter((s) => s.vmwareRef).map((s) => s.id));
    const r = await api.vmwareRemoveImported();
    dropHosts(ids);
    return r.removed;
  }

  /** After "Clear vault": close everything that is open and reload. */
  async function afterVaultCleared() {
    setTabs([]);
    setStatuses({});
    setPanel(null);
    setActive(HOME);
    setWorkspace('');
    rememberWorkspaces([]);
    clearLastValues();
    await refresh();
  }

  // ---------------------------------------------------------------- Workspaces
  const setWorkspace = (w: string) => {
    setWorkspaceRaw(w);
    writeLocal('msv-workspace', w);
  };
  const rememberWorkspaces = (list: string[]) => {
    setLocalWorkspaces(list);
    writeLocal('msv-workspaces', JSON.stringify(list));
  };

  function createWorkspace(name: string) {
    const n = name.trim();
    if (!n) return;
    if (!workspaces.includes(n)) rememberWorkspaces([...localWorkspaces, n]);
    setWorkspace(n);
  }

  async function moveToWorkspace(list: Server[], target: string) {
    try {
      const t = target.trim();
      await Promise.all(list.filter((s) => s.workspace !== t).map((s) => save({ ...s, workspace: t })));
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  async function placeHosts(list: Server[], workspace: string | undefined, group: string, order: string[]) {
    try {
      await api.serversPlace(
        list.map((s) => s.id),
        workspace,
        group,
        order,
      );
      await refresh();
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  async function saveGroupOrder(keys: string[]) {
    setGroupOrder(keys); // shown right away
    try {
      await api.groupsReorder(keys);
    } catch (e) {
      toast((e as Error).message, 'error');
      setGroupOrder(await api.groupsList());
    }
  }

  async function reorderHosts(ids: string[], reset = false) {
    try {
      await api.serversReorder(ids, reset);
      await refresh();
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  async function bulkLogin(list: Server[], login: BulkLogin) {
    try {
      const r = await api.serversBulkLogin(
        list.map((s) => s.id),
        login,
      );
      await refresh();
      toast(`Login set for ${r.changed} host${r.changed === 1 ? '' : 's'}${r.skipped ? `, ${r.skipped} skipped` : ''}`);
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  async function deleteHosts(list: Server[]): Promise<boolean> {
    const names = list.slice(0, 8).map((s) => s.name).join(', ') + (list.length > 8 ? ', …' : '');
    if (!(await askConfirm(`Really delete ${list.length} host${list.length === 1 ? '' : 's'}?\n${names}`, { title: 'Delete hosts', confirmLabel: 'Delete', danger: true }))) return false;
    try {
      await api.serversDeleteMany(list.map((s) => s.id));
      dropHosts(new Set(list.map((s) => s.id)));
      return true;
    } catch (e) {
      toast((e as Error).message, 'error');
      return false;
    }
  }

  async function renameWorkspace(from: string, to: string) {
    const n = to.trim();
    if (!n || n === from) return;
    await moveToWorkspace(servers.filter((s) => s.workspace === from), n);
    // the places of its groups go with the new name
    if (groupOrder.some((k) => k.startsWith(sectionKey(from, ''))))
      await saveGroupOrder(groupOrder.map((k) => (k.startsWith(sectionKey(from, '')) ? sectionKey(n, k.slice(from.length + 1)) : k)));
    rememberWorkspaces(localWorkspaces.filter((w) => w !== from && w !== n).concat(n));
    if (activeWorkspace === from) setWorkspace(n);
    toast(`Workspace "${from}" is now called "${n}"`);
  }

  async function dissolveWorkspace(name: string) {
    const list = servers.filter((s) => s.workspace === name);
    if (!(await askConfirm(`Dissolve the workspace "${name}"?\n${list.length} host${list.length === 1 ? '' : 's'} will be kept and end up in no workspace.`, { title: 'Dissolve workspace', confirmLabel: 'Dissolve', danger: true }))) return;
    await moveToWorkspace(list, '');
    rememberWorkspaces(localWorkspaces.filter((w) => w !== name));
    if (activeWorkspace === name) setWorkspace('');
  }

  async function toggleFav(s: Server) {
    try {
      await save({ ...s, favorite: !s.favorite });
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  async function duplicateHost(s: Server) {
    try {
      await save({ ...s, id: '', name: `${s.name} (copy)`, lastUsed: null, favorite: false });
      toast('Host duplicated');
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  async function deleteHost(s: Server) {
    if (!(await askConfirm(`Really delete "${s.name}"?`, { title: 'Delete host', confirmLabel: 'Delete', danger: true }))) return;
    try {
      await remove(s);
    } catch (e) {
      toast((e as Error).message, 'error');
    }
  }

  const [mpwPrompt, setMpwPrompt] = useState<string | null>(null);

  async function importFile(kind: ImportKind, file?: File, textOverride?: string, masterPassword?: string) {
    try {
      const text = textOverride ?? (file ? await readTextAuto(file) : '');
      const r =
        kind === 'mremoteng' ? await api.importMremoteng(text, activeWorkspace, masterPassword)
        : kind === 'sshconfig' ? await api.importSshConfig(text, activeWorkspace)
        : kind === 'csv' ? await api.importCsv(text, activeWorkspace)
        : await api.importPutty(kind === 'putty-reg' ? text : undefined, activeWorkspace);
      await refresh();
      const parts = [`${r.imported} host${r.imported === 1 ? '' : 's'} imported`];
      if (r.duplicates) parts.push(`${r.duplicates} already present`);
      if (r.skipped) parts.push(`${r.skipped} skipped (not supported)`);
      if (r.keysImported) parts.push(`${r.keysImported} key${r.keysImported === 1 ? '' : 's'} imported`);
      if (r.keysSkipped) parts.push(`${r.keysSkipped} key file${r.keysSkipped === 1 ? '' : 's'} not usable (missing or protected by a passphrase)`);
      if (r.passwordsFailed) parts.push(`${r.passwordsFailed} password${r.passwordsFailed === 1 ? '' : 's'} could not be decrypted`);
      toast(parts.join(', ') + '.');
    } catch (e) {
      const msg = (e as Error).message;
      if (kind === 'mremoteng' && msg.includes('MREMOTENG_PASSWORD')) {
        setMpwPrompt(textOverride ?? (file ? await readTextAuto(file) : ''));
        return;
      }
      toast(msg, 'error');
    }
  }

  function onPaletteAction(a: PaletteAction) {
    setPaletteOpen(false);
    if (a === 'new') newHost();
    else if (a === 'settings') goTo('settings');
    else if (a === 'keys') goTo('keys');
    else if (a === 'cloud') goTo('cloud');
    else void lock();
  }

  // ---------------------------------------------------------------- Render
  if (phase === 'loading') return <div className={`fill center muted ${themeClass}`}>Loading…</div>;
  if (phase === 'locked')
    return (
      <div className={`fill ${themeClass}`}>
        <Unlock exists={vaultExists} onDone={onUnlocked} onVaultInstalled={() => setVaultExists(true)} />
      </div>
    );

  const panelEl = panel && (
    <HostPanel
      key={panel.key}
      initial={panel.server}
      drawer={active !== HOME}
      groups={groups}
      workspaces={workspaces}
      keys={keys}
      identities={identities}
      jumpCandidates={servers}
      onSave={save}
      onConnect={connectFromPanel}
      onSftp={sftpFromPanel}
      onDelete={remove}
      onClose={() => setPanel(null)}
      onGoToKeys={() => goTo('keys')}
      toast={toast}
    />
  );

  return (
    <div className={`app ${themeClass}`}>
      {vmwareOpen && (
        <VmwareImportDialog
          servers={servers}
          identities={identities}
          workspaces={workspaces}
          activeWorkspace={activeWorkspace}
          onClose={() => setVmwareOpen(false)}
          onRemoveImported={removeImportedVmware}
          onDone={async (text) => {
            setVmwareOpen(false);
            await refresh();
            setWorkspace(''); // "All" shows everything new right away, even if it ended up in another workspace
            toast(text);
          }}
        />
      )}
      <ConfirmHost onOpenChange={setConfirmOpen} />
      <div className="tabbar chrome" ref={tabbarRef}>
        <button className={'tab home' + (active === HOME ? ' on' : '')} onClick={() => setActive(HOME)}>
          <IconServer size={16} /> Hosts
        </button>
        {tabs.map((t) => {
          const st = t.kind === 'split' ? splitStatus(t) : (statuses[t.id] ?? 'connecting');
          if (t.kind === 'split') {
            return (
              <button
                key={t.id}
                className={'tab' + (active === t.id ? ' on' : '') + (dragTab === t.id ? ' dragging' : '')}
                data-tab={t.id}
                data-flip={'t:' + t.id}
                onPointerDown={(e) => startTabDrag(e, t)}
                title="Split view"
                onClick={() => setActive(t.id)}
                onAuxClick={(e) => e.button === 1 && closeTab(t.id)}
                onContextMenu={(e) => {
                  e.preventDefault();
                  setTabMenu({ x: e.clientX, y: e.clientY, id: t.id });
                }}
              >
                <span className="tile sm neutral">
                  <IconGrid size={13} />
                </span>
                <span className="tab-name">Split · {t.panes?.length ?? 0} Hosts</span>
                <span className={`status-dot ${st}`} />
                <span
                  className="x"
                  role="button"
                  aria-label="Close tab"
                  onClick={(e) => {
                    e.stopPropagation();
                    closeTab(t.id);
                  }}
                >
                  <IconClose size={13} />
                </span>
              </button>
            );
          }
          const s = byId.get(t.serverId);
          if (!s) return null;
          return (
            <button
              key={t.id}
              className={'tab' + (active === t.id ? ' on' : '') + (dragTab === t.id ? ' dragging' : '')}
              data-tab={t.id}
              data-flip={'t:' + t.id}
              onPointerDown={(e) => startTabDrag(e, t)}
              title={`${s.name} – ${s.host}`}
              onClick={() => setActive(t.id)}
              onAuxClick={(e) => e.button === 1 && closeTab(t.id)}
              onContextMenu={(e) => {
                e.preventDefault();
                setTabMenu({ x: e.clientX, y: e.clientY, id: t.id });
              }}
            >
              <HostTile server={s} size="sm" />
              <span className="tab-name">{s.name}</span>
              {t.kind === 'sftp' && (
                <span className="tab-kind">
                  <IconFolder size={11} /> SFTP
                </span>
              )}
              <span className={`status-dot ${st}`} />
              <span
                className="x"
                role="button"
                aria-label="Close tab"
                onClick={(e) => {
                  e.stopPropagation();
                  closeTab(t.id);
                }}
              >
                <IconClose size={13} />
              </span>
            </button>
          );
        })}
        {tabMenu && <ContextMenu x={tabMenu.x} y={tabMenu.y} items={tabMenuItems(tabMenu.id)} onClose={() => setTabMenu(null)} />}
        <button
          className="tab-add"
          title="New connection (Ctrl+K)"
          onClick={() => setPaletteOpen(true)}
        >
          <IconPlus size={17} />
        </button>
        <span className="grow" />
        <button
          className="bar-btn"
          title={sourceInfo?.configured ? sourceStatus.message || 'Saved' : 'Your vault is stored on this PC only (click to choose where)'}
          onClick={() => goTo('cloud')}
        >
          <IconCloud size={17} />
          <span className={`badge ${!sourceInfo?.configured ? 'off' : sourceStatus.state === 'ready' ? 'ok' : sourceStatus.state === 'pending' ? 'syncing' : 'error'}`} />
        </button>
        <button className="bar-btn" title="Lock vault" onClick={lock}>
          <IconLock size={17} />
        </button>
        <WindowControls />
      </div>

      <div className="body" ref={bodyRef}>
        {splitDrop && (
          <div className="split-drop">
            {'problem' in splitDrop ? (
              <div className="split-drop-note">{splitDrop.problem}</div>
            ) : (
              <div className={'split-drop-half ' + splitDrop.side}>
                <span>
                  Beside {tabName(splitDrop.partner)}
                </span>
              </div>
            )}
          </div>
        )}
        <div className={'view' + (active === HOME ? ' on' : '')}>
          <div className="home-shell">
            <nav className="nav">
              <button className={'nav-item' + (section === 'hosts' ? ' on' : '')} onClick={() => goTo('hosts')}>
                <IconServer size={17} /> Hosts
              </button>
              <button className={'nav-item' + (section === 'keys' ? ' on' : '')} onClick={() => goTo('keys')}>
                <IconKey size={17} /> Keys
              </button>
              <button className={'nav-item' + (section === 'snippets' ? ' on' : '')} onClick={() => goTo('snippets')}>
                <IconCode size={17} /> Snippets
              </button>
              <button className={'nav-item' + (section === 'forwards' ? ' on' : '')} onClick={() => goTo('forwards')}>
                <IconForward size={17} /> Port Forwarding
              </button>
              <button className={'nav-item' + (section === 'knownhosts' ? ' on' : '')} onClick={() => goTo('knownhosts')}>
                <IconShield size={17} /> Known Hosts
              </button>
              <button className={'nav-item' + (section === 'logs' ? ' on' : '')} onClick={() => goTo('logs')}>
                <IconClock size={17} /> Logs
              </button>
              <button className={'nav-item' + (section === 'import' ? ' on' : '')} onClick={() => goTo('import')}>
                <IconUpload size={17} /> Import
              </button>
              <button className={'nav-item' + (section === 'cloud' ? ' on' : '')} onClick={() => goTo('cloud')}>
                <IconCloud size={17} /> Vault source
              </button>
              <button className={'nav-item' + (section === 'mcp' ? ' on' : '')} onClick={() => goTo('mcp')}>
                <IconSparkle size={17} /> AI tools
                {mcpRunning && (
                  <span
                    title="MCP server running"
                    style={{ width: 7, height: 7, borderRadius: '50%', background: 'var(--ok)', marginLeft: 'auto', flexShrink: 0 }}
                  />
                )}
              </button>
              <div className="nav-foot">
                <button className={'nav-item grow' + (section === 'settings' ? ' on' : '')} onClick={() => goTo('settings')}>
                  <IconSettings size={17} /> Settings
                </button>
                <button className="ghost" title={theme === 'light' ? 'Dark theme' : 'Light theme'} onClick={toggleTheme}>
                  {theme === 'light' ? <IconMoon size={16} /> : <IconSun size={16} />}
                </button>
              </div>
            </nav>

            <div className="home-main">
              {section === 'hosts' && (
                <HostsPage
                  visible={active === HOME}
                  onWake={(s) =>
                    void api
                      .hostsWake(s.id)
                      .then(() => toast(`Wake-up packet sent to ${s.name}. It takes a moment until the machine answers.`))
                      .catch((e: Error) => toast(e.message, 'error'))
                  }
                  servers={servers}
                  vmStates={vmStates}
                  onVmPower={(s, action) => void vmPower(s, action)}
                  query={query}
                  setQuery={setQuery}
                  selectedId={panel?.server.id || undefined}
                  openServerIds={openServerIds}
                  onSelect={openPanel}
                  onConnect={(s, forceNew) => void open(s, forceNew)}
                  onSftp={(s) => void open(s, false, 'sftp')}
                  onFav={(s) => void toggleFav(s)}
                  onDuplicateHost={(s) => void duplicateHost(s)}
                  onDelete={(s) => void deleteHost(s)}
                  shells={shellHosts}
                  onShell={(sh) => void open(sh, true)}
                  onNew={newHost}
                  onQuick={(draft) => openPanel({ ...emptyServer(), workspace: activeWorkspace, ...draft })}
                  workspace={activeWorkspace}
                  workspaces={workspaces}
                  onWorkspace={setWorkspace}
                  onCreateWorkspace={createWorkspace}
                  onRenameWorkspace={(from, to) => void renameWorkspace(from, to)}
                  onDissolveWorkspace={(name) => void dissolveWorkspace(name)}
                  onMove={(list, target) => moveToWorkspace(list, target)}
                  keys={keys}
                  identities={identities}
                  onReorder={(ids, reset) => reorderHosts(ids, reset)}
                  groupOrder={groupOrder}
                  onGroupOrder={(keys) => void saveGroupOrder(keys)}
                  onPlace={(list, ws, group, order) => placeHosts(list, ws, group, order)}
                  onBulkLogin={(list, login) => void bulkLogin(list, login)}
                  onDeleteMany={deleteHosts}
                />
              )}
              {section === 'keys' && <Keychain keys={keys} identities={identities} servers={servers} onChanged={refresh} toast={toast} />}
              {section === 'snippets' && <SnippetsPage toast={toast} />}
              {section === 'forwards' && <ForwardsPage servers={servers} toast={toast} />}
              {section === 'knownhosts' && <KnownHostsPage toast={toast} />}
              {section === 'logs' && <LogsPage toast={toast} />}
              {section === 'import' && (
                <ImportPage
                  servers={servers}
                  onRemoveProxmoxImported={removeImported}
                  onVmware={() => setVmwareOpen(true)}
                  onImport={importFile}
                  identities={identities}
                  keys={keys}
                  workspaces={workspaces}
                  activeWorkspace={activeWorkspace}
                  onProxmoxImported={async () => {
                    await refresh();
                    setWorkspace(''); // "All" shows everything new right away, even if it ended up in other workspaces
                    goTo('hosts');
                  }}
                  toast={toast}
                />
              )}
              {section === 'mcp' && <McpPage toast={toast} workspaces={workspaces} />}
              {section === 'cloud' && <SourcePage info={sourceInfo} status={sourceStatus} onChanged={refresh} onReplaced={() => void lock()} toast={toast} />}
              {section === 'settings' && <SettingsPage onLock={() => void lock()} onCleared={afterVaultCleared} toast={toast} />}
            </div>

            {active === HOME && section === 'hosts' && panelEl}
          </div>
        </div>

        {[...tabs].sort((a, b) => a.id.localeCompare(b.id)).map((t) => {
          if (t.kind === 'split') {
            return (
              <div key={t.id} className={'view' + (active === t.id ? ' on' : '')}>
                <SplitView
                  panes={t.panes ?? []}
                  byId={byId}
                  statuses={statuses}
                  nodes={terminals.current}
                  broadcast={!!t.broadcast}
                  onBroadcast={(on) => setTabs((prev) => prev.map((x) => (x.id === t.id ? { ...x, broadcast: on } : x)))}
                  onReconnect={(pane) => setTabs((prev) => prev.map((x) => (x.id === t.id ? { ...x, panes: x.panes!.map((p) => (p.id === pane ? { ...p, reconnectKey: p.reconnectKey + 1 } : p)) } : x)))}
                  onClosePane={(pane) => setTabs((prev) => prev.map((x) => (x.id === t.id ? { ...x, panes: x.panes!.filter((p) => p.id !== pane) } : x)))}
                  onPopOut={(pane) => popOut(t.id, pane)}
                  onEdit={openPanel}
                />
              </div>
            );
          }
          const s = byId.get(t.serverId);
          if (!s) return null;
          const common = {
            tabId: t.id,
            server: s,
            active: active === t.id,
            reconnectKey: t.reconnectKey,
            onStatus: setStatus,
            onReconnect: () => reconnect(t.id),
            onDuplicate: () => duplicate(t.id),
            onEdit: () => openPanel(s),
          };
          return (
            <div key={t.id} className={'view' + (active === t.id ? ' on' : '')}>
              <SessionCloseContext.Provider value={() => closeTab(t.id)}>
              {t.kind === 'sftp' && <SftpView {...common} servers={servers} />}
              {t.kind === 'session' && isTerminalProtocol(s.protocol) && <TerminalSlot nodes={terminals.current} id={t.id} />}
              {t.kind === 'session' && s.protocol === 'vnc' && <VncView {...common} />}
              {t.kind === 'session' && s.protocol === 'rdp' && <RdpView {...common} />}
              {t.kind === 'session' && s.protocol === 'web' && (
                <WebView
                  {...common}
                  onCorrected={(host, address) =>
                    toast(
                      `${host.name}: address corrected to ${address}` +
                        (address.startsWith('http://') ? ' (not encrypted: the password travels in clear text)' : ''),
                      address.startsWith('http://') ? 'error' : 'ok',
                    )
                  }
                />
              )}
              </SessionCloseContext.Provider>
            </div>
          );
        })}
        <TerminalPool
          nodes={terminals.current}
          items={tabs.flatMap((t) => {
            if (t.kind === 'sftp') return [];
            return panesOf(t).flatMap((pane) => {
              const s = byId.get(pane.serverId);
              if (!s || !isTerminalProtocol(s.protocol)) return [];
              const inSplit = t.kind === 'split';
              return [
                {
                  id: pane.id,
                  content: (
                    <SessionCloseContext.Provider value={() => closeTab(t.id)}>
                      <TerminalView
                        tabId={pane.id}
                        server={s}
                        active={active === t.id}
                        reconnectKey={pane.reconnectKey}
                        onStatus={setStatus}
                        onReconnect={() =>
                          inSplit
                            ? setTabs((prev) => prev.map((x) => (x.id === t.id ? { ...x, panes: x.panes!.map((p) => (p.id === pane.id ? { ...p, reconnectKey: p.reconnectKey + 1 } : p)) } : x)))
                            : reconnect(t.id)
                        }
                        onDuplicate={() => duplicate(t.id)}
                        onEdit={() => openPanel(s)}
                        onOpenSftp={() => void open(s, false, 'sftp')}
                        onManageSnippets={() => goTo('snippets')}
                        bare={inSplit}
                        place={t.id}
                        registerSender={(fn) => (fn ? senders.current.set(pane.id, fn) : senders.current.delete(pane.id))}
                        onUserInput={(data) => {
                          if (!inSplit || !t.broadcast) return;
                          for (const other of t.panes ?? []) if (other.id !== pane.id) senders.current.get(other.id)?.(data);
                        }}
                      />
                    </SessionCloseContext.Provider>
                  ),
                },
              ];
            });
          })}
        />
      </div>

      {drawerOpen && panelEl}

      {mpwPrompt !== null && (
        <PromptDialog
          title="mRemoteNG master password"
          label="This file uses a custom master password. Enter it to import the saved passwords."
          confirmLabel="Import"
          secret
          onClose={() => setMpwPrompt(null)}
          onSubmit={(pw) => {
            const text = mpwPrompt;
            setMpwPrompt(null);
            void importFile('mremoteng', undefined, text, pw);
          }}
        />
      )}

      {sourceStatus.state === 'conflict' && !conflictHidden && sourceInfo?.configured && (
        <SourceConflictDialog
          mode={sourceInfo.mode}
          message={sourceStatus.message}
          onLater={() => setConflictHidden(true)}
          onDone={refresh}
          onReplaced={() => void lock()}
        />
      )}

      {paletteOpen && (
        <CommandPalette
          servers={[...servers, ...shellHosts]}
          openServerIds={openServerIds}
          onOpen={(s, forceNew) => void open(s, forceNew)}
          onAction={onPaletteAction}
          onClose={() => setPaletteOpen(false)}
        />
      )}

      <div className="toasts">
        {toasts.map((t) => (
          <div key={t.id} className={'toast ' + t.kind}>
            {t.msg}
          </div>
        ))}
      </div>
      {!isNative && <div className="devbadge">Browser mock (unencrypted)</div>}
    </div>
  );
}
