import { useCallback, useEffect, useMemo, useRef, useState, type DragEvent, type KeyboardEvent, type MouseEvent } from 'react';
import { api, getPlatform, onEvent } from './bridge';
import { askConfirm } from './Confirm';
import { ContextMenu, type MenuItem } from './ContextMenu';
import {
  IconArrowLeft, IconArrowRight, IconClose, IconCopy, IconDownload, IconEdit, IconFile, IconFolder, IconPlus, IconRefresh, IconText, IconTrash, IconUpload,
} from './Icons';
import { PasswordPrompt, isAuthError, type Credentials } from './PasswordPrompt';
import { PromptDialog } from './Prompt';
import { RemoteEditor } from './RemoteEditor';
import { OverwriteDialog, PropertiesDialog, type OverwriteChoice } from './SftpDialogs';
import { SftpPane } from './SftpPane';
import { compareEntry, fmtSize, fmtSpeed, joinPath, loadBookmarks, matchesMask, saveBookmarks, type DiffState, type Side } from './sftpUtil';
import type { BrowseResult, FileEntry, Server, SessionStatus } from './types';
import { useSftpPane } from './useSftpPane';

interface Transfer {
  id: string;
  name: string;
  direction: 'up' | 'down';
  move: boolean;
  done: number;
  total: number;
  started: number;
  state: 'running' | 'done' | 'error' | 'cancelled';
  message?: string;
}

type PromptKind = 'mkdir' | 'newfile' | 'rename' | 'mask' | 'unmask';

export function SftpView({
  tabId,
  server,
  active,
  reconnectKey,
  onStatus,
  onReconnect,
  onEdit,
  servers,
}: {
  /** All saved hosts: the left side can show another SSH host instead of this PC. */
  servers: Server[];
  tabId: string;
  server: Server;
  active: boolean;
  reconnectKey: number;
  onStatus: (tabId: string, status: SessionStatus) => void;
  onReconnect: () => void;
  onEdit: () => void;
}) {
  const [status, setStatusState] = useState<SessionStatus>('connecting');
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const credRef = useRef<Credentials | undefined>(undefined);
  const [retry, setRetry] = useState(0);
  const [authPrompt, setAuthPrompt] = useState(false);
  const [editing, setEditing] = useState<{ entry: FileEntry; sessionId: string } | null>(null);
  const [transfers, setTransfers] = useState<Transfer[]>([]);
  const [prompt, setPrompt] = useState<null | { kind: PromptKind; side: Side; entry?: FileEntry }>(null);
  const [dropSide, setDropSide] = useState<Side | null>(null);
  const [focusSide, setFocusSide] = useState<Side>('remote');
  const [compare, setCompare] = useState(false);
  const [ctx, setCtx] = useState<null | { x: number; y: number; side: Side; entry: FileEntry | null }>(null);
  const [props, setProps] = useState<null | { side: Side; entries: FileEntry[] }>(null);
  const [overwrite, setOverwrite] = useState<null | { names: string[]; resolve: (c: OverwriteChoice) => void }>(null);
  const dragFrom = useRef<Side | null>(null);
  const dragItems = useRef<FileEntry[] | null>(null);
  const paneEls = { local: useRef<HTMLElement>(null), remote: useRef<HTMLElement>(null) };
  const noticeTimer = useRef<number | undefined>(undefined);

  // The left side shows this PC, or a second server with its own connection.
  const [leftId, setLeftId] = useState('');
  const leftHost = leftId ? (servers.find((x) => x.id === leftId) ?? null) : null;
  const [leftReady, setLeftReady] = useState(false);
  const [leftRetry, setLeftRetry] = useState(0);
  // Every choice gets its own connection id: a slow, older connection can never end up behind the name of another server.
  const leftSid = `${tabId}:left:${leftId}:${leftRetry}:${reconnectKey}`;
  const [leftAuth, setLeftAuth] = useState(false);
  const leftCred = useRef<Credentials | undefined>(undefined);
  const isPc = (side: Side) => side === 'local' && !leftHost;
  /** What a side behaves like: files of this PC, or files on a server. */
  const kind = (side: Side): Side => (isPc(side) ? 'local' : 'remote');
  const sid = (side: Side) => (side === 'local' ? leftSid : tabId);
  const sideName = (side: Side) => (side === 'remote' ? server.name : (leftHost?.name ?? 'This PC'));

  const loadLocal = useCallback(
    (path: string): Promise<BrowseResult> => (leftId ? api.sftpList(leftSid, path) : path === '' ? api.localRoots() : api.localBrowse(path)),
    [leftId, leftSid],
  );
  const loadRemote = useCallback((path: string): Promise<BrowseResult> => api.sftpList(tabId, path), [tabId]);
  const local = useSftpPane('local', loadLocal);
  const remote = useSftpPane('remote', loadRemote);
  const pane = (side: Side) => (side === 'local' ? local : remote);
  // Where each side was: a reconnect opens the same folders again instead of the home folder
  const lastRemote = useRef('');
  const lastLeft = useRef<{ id: string; path: string }>({ id: '', path: '' });
  if (remote.data?.path) lastRemote.current = remote.data.path;
  if (local.data?.path !== undefined && local.data.path !== '') lastLeft.current = { id: leftId, path: local.data.path };
  // Windows: files of a server can be dragged out of the window (Explorer, desktop)
  const nativeDrag = useRef(false);
  useEffect(() => {
    void getPlatform().then((p) => (nativeDrag.current = p.platform === 'windows'));
  }, []);

  const bmKey = (side: Side) => `msv-sftp-bm-${side === 'remote' ? server.id : leftId || 'local'}`;
  const [bookmarks, setBookmarks] = useState<Record<Side, string[]>>(() => ({ local: loadBookmarks('msv-sftp-bm-local'), remote: loadBookmarks(`msv-sftp-bm-${server.id}`) }));

  const setStatus = useCallback(
    (s: SessionStatus) => {
      setStatusState(s);
      onStatus(tabId, s);
    },
    [onStatus, tabId],
  );

  const flash = useCallback((msg: string) => {
    setNotice(msg);
    window.clearTimeout(noticeTimer.current);
    noticeTimer.current = window.setTimeout(() => setNotice(''), 4000);
  }, []);

  const fail = (e: unknown) => setError((e as Error).message);

  // Connect
  useEffect(() => {
    let cancelled = false;
    setStatus('connecting');
    setError('');
    const cred = credRef.current;
    credRef.current = undefined;
    api
      .sftpOpen(tabId, server.id, cred)
      .then(async ({ home }) => {
        if (cancelled) return;
        setStatus('connected');
        const last = lastRemote.current;
        if (last && last !== home) {
          try {
            await remote.navigate(last);
            return;
          } catch {
            /* the folder is gone (or not allowed any more): start at home */
          }
        }
        await remote.navigate(home);
      })
      .catch((e: Error) => {
        if (cancelled) return;
        setStatus('error');
        setError(e.message);
        if (isAuthError(e.message)) setAuthPrompt(true);
      });
    return () => {
      cancelled = true;
      void api.sftpClose(tabId).catch(() => undefined);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tabId, reconnectKey, retry]);

  // Left pane: this PC (start in the home folder), or the connection to the second server
  useEffect(() => {
    let cancelled = false;
    local.reset();
    setLeftAuth(false);
    setBookmarks((prev) => ({ ...prev, local: loadBookmarks(`msv-sftp-bm-${leftId || 'local'}`) }));
    const before = lastLeft.current.id === leftId ? lastLeft.current.path : '';
    if (!leftId) {
      setLeftReady(true);
      void api
        .localBrowse(before)
        .catch(() => api.localBrowse(''))
        .then((r) => !cancelled && local.show(r))
        .catch(() => undefined);
      return () => {
        cancelled = true;
      };
    }
    setLeftReady(false);
    const cred = leftCred.current;
    leftCred.current = undefined;
    api
      .sftpOpen(leftSid, leftId, cred)
      .then(async ({ home }) => {
        // switched away while it was still connecting: do not keep the connection
        if (cancelled) return void api.sftpClose(leftSid).catch(() => undefined);
        const listing = before ? await api.sftpList(leftSid, before).catch(() => api.sftpList(leftSid, home)) : await api.sftpList(leftSid, home);
        if (cancelled) return;
        local.show(listing);
        setLeftReady(true);
        setError('');
      })
      .catch((e: Error) => {
        if (cancelled) return;
        setError(`${servers.find((x) => x.id === leftId)?.name ?? 'Left side'}: ${e.message}`);
        if (isAuthError(e.message)) setLeftAuth(true);
      });
    return () => {
      cancelled = true;
      void api.sftpClose(leftSid).catch(() => undefined);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [leftId, leftRetry, reconnectKey]);

  // Progress of transfers and saves of files opened with a local program
  useEffect(
    () =>
      onEvent((e) => {
        if (e.event === 'sftp.progress' && e.sessionId === tabId)
          setTransfers((prev) => prev.map((t) => (t.id === e.transferId ? { ...t, done: e.done, total: e.total } : t)));
        if (e.event === 'sftp.externalSaved' && (e.sessionId === tabId || e.sessionId.startsWith(`${tabId}:left`))) {
          if (e.error) setError(`Could not upload "${e.name}": ${e.error}`);
          else flash(`"${e.name}" was saved to the server.`);
        }
      }),
    [tabId, flash],
  );

  const connected = status === 'connected';
  const canTransfer = connected && leftReady;

  // the keyboard works in the pane that had the focus last
  useEffect(() => {
    if (active && connected) paneEls[focusSide].current?.focus();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, connected]);

  const other = (side: Side): Side => (side === 'local' ? 'remote' : 'local');

  // ------------------------------------------------------------------ Navigation and selection
  const go = (side: Side, path: string) => {
    pane(side)
      .navigate(path)
      .then(() => setError(''))
      .catch(fail);
  };

  const reload = async (side: Side) => {
    try {
      await pane(side).reload();
    } catch (e) {
      fail(e);
    }
  };

  const toggleBookmark = (side: Side) => {
    const path = pane(side).data?.path;
    if (!path) return;
    setBookmarks((prev) => {
      const list = prev[side].includes(path) ? prev[side].filter((b) => b !== path) : [...prev[side], path];
      saveBookmarks(bmKey(side), list);
      return { ...prev, [side]: list };
    });
  };

  const activate = (side: Side, entry: FileEntry) => {
    if (entry.isDir) return go(side, entry.path);
    if (isPc(side)) void api.localOpen(entry.path).catch(fail);
    else if (side === 'local' ? leftReady : connected) void api.sftpOpenExternal(sid(side), entry.path).then(() => flash(`Opened "${entry.name}". Saving it in your program uploads it again.`)).catch(fail);
  };

  const selectWhere = (side: Side, test: (e: FileEntry) => boolean, add = false) => {
    const m = pane(side);
    const next = new Set(add ? m.sel : []);
    for (const e of m.view) if (test(e)) next.add(e.path);
    m.setSel(next);
  };

  // ------------------------------------------------------------------ Compare folders
  const diffs = useMemo(() => {
    if (!compare || !local.data || !remote.data) return { local: null, remote: null };
    const build = (mine: FileEntry[], theirs: FileEntry[]) => {
      const map = new Map(theirs.map((e) => [e.name, e]));
      return new Map<string, DiffState>(mine.map((e) => [e.path, compareEntry(e, map)]));
    };
    return { local: build(local.data.entries, remote.data.entries), remote: build(remote.data.entries, local.data.entries) };
  }, [compare, local.data, remote.data]);

  // ------------------------------------------------------------------ Transfers
  const askOverwrite = (names: string[]) => new Promise<OverwriteChoice>((resolve) => setOverwrite({ names, resolve }));

  async function transferEntries(from: Side, entries: FileEntry[], move: boolean) {
    if (entries.length === 0 || !canTransfer) return;
    const to = other(from);
    const target = pane(to).data;
    if (!target || (isPc(to) && target.path === '')) {
      setError('Open a folder on the other side first.');
      return;
    }

    const existing = new Map(target.entries.map((e) => [e.name, e]));
    let list = entries;
    const clash = entries.filter((e) => existing.has(e.name));
    if (clash.length > 0) {
      const choice = await askOverwrite(clash.map((c) => c.name));
      if (choice === 'cancel') return;
      if (choice === 'skip') list = entries.filter((e) => !existing.has(e.name));
      if (choice === 'newer')
        list = entries.filter((e) => {
          const o = existing.get(e.name);
          return !o || e.isDir || new Date(e.modified).getTime() > new Date(o.modified).getTime() + 2000;
        });
    }
    if (list.length === 0) {
      flash('Nothing to transfer.');
      return;
    }

    const id = crypto.randomUUID();
    const label = list.length === 1 ? list[0].name : `${list.length} items`;
    const direction = from === 'local' ? 'up' : 'down'; // towards the right = "up", towards the left = "down"
    setTransfers((prev) => [{ id, name: label, direction: direction as 'up' | 'down', move, done: 0, total: 0, started: Date.now(), state: 'running' as const }, ...prev].slice(0, 8));
    try {
      const paths = list.map((x) => x.path);
      let skipped = 0;
      if (leftHost) skipped = (await api.sftpCopyBetween(tabId, id, sid(from), sid(to), paths, target.path))?.skipped ?? 0;
      else if (direction === 'up') await api.sftpUpload(tabId, id, paths, pane('remote').data?.path ?? '/');
      else skipped = (await api.sftpDownload(tabId, id, paths, pane('local').data?.path ?? ''))?.skipped ?? 0;
      const left = `${skipped} link${skipped === 1 ? ' was' : 's were'} not copied`;
      // A "move" must never delete something that did not arrive.
      if (move && skipped > 0) setError(`Copied, but the original was kept: ${left}.`);
      else if (skipped > 0) flash(`Copied. ${left}.`);
      if (move && skipped === 0) {
        if (isPc(from)) await api.localDelete(paths);
        else for (const it of list) await api.sftpDelete(sid(from), it.path);
      }
      setTransfers((prev) => prev.map((t) => (t.id === id ? { ...t, state: 'done', done: t.total } : t)));
    } catch (e) {
      const msg = (e as Error).message;
      setTransfers((prev) => prev.map((t) => (t.id === id ? { ...t, state: msg === 'Cancelled.' ? 'cancelled' : 'error', message: msg } : t)));
    }
    await Promise.all([reload('remote'), reload('local')]);
  }

  /** Move inside one pane (drag onto a folder). */
  async function moveInto(side: Side, entries: FileEntry[], folder: FileEntry) {
    const moving = entries.filter((e) => e.path !== folder.path);
    if (moving.length === 0) return;
    try {
      const names = new Set((await (isPc(side) ? api.localBrowse(folder.path) : api.sftpList(sid(side), folder.path))).entries.map((e) => e.name));
      const clash = moving.filter((m) => names.has(m.name));
      if (clash.length > 0) {
        setError(`"${clash[0].name}" already exists in "${folder.name}". Nothing was moved.`);
        return;
      }
      for (const e of moving) {
        const to = joinPath(folder.path, e.name, kind(side));
        if (isPc(side)) await api.localRename(e.path, to);
        else await api.sftpRename(sid(side), e.path, to);
      }
      flash(`Moved ${moving.length === 1 ? `"${moving[0].name}"` : `${moving.length} items`} to "${folder.name}".`);
    } catch (e) {
      fail(e);
    }
    await reload(side);
  }

  async function deleteEntries(side: Side, items: FileEntry[]) {
    if (items.length === 0) return;
    const what = items.length === 1 ? `"${items[0].name}"` : `${items.length} items`;
    const hasDir = items.some((i) => i.isDir);
    const ok =
      !isPc(side)
        ? await askConfirm(`Permanently delete ${what} from ${sideName(side)}?${hasDir ? '\nFolders are deleted with their contents.' : ''}`, { title: 'Delete from server', confirmLabel: 'Delete', danger: true })
        : await askConfirm(`Move ${what} to the Recycle Bin?`, { title: 'Delete on this PC', confirmLabel: 'Move to Recycle Bin', danger: true });
    if (!ok) return;
    try {
      if (isPc(side)) await api.localDelete(items.map((i) => i.path));
      else for (const it of items) await api.sftpDelete(sid(side), it.path);
    } catch (e) {
      fail(e);
    }
    await reload(side);
  }

  async function submitPrompt(value: string) {
    const p = prompt;
    setPrompt(null);
    if (!p) return;
    const m = pane(p.side);
    const dir = m.data?.path ?? '';
    try {
      if (p.kind === 'mask' || p.kind === 'unmask') {
        const test = (e: FileEntry) => matchesMask(e.name, value);
        if (p.kind === 'mask') selectWhere(p.side, test, true);
        else {
          const next = new Set(m.sel);
          for (const e of m.view) if (test(e)) next.delete(e.path);
          m.setSel(next);
        }
        return;
      }
      const target = joinPath(dir, value, kind(p.side));
      if (p.kind === 'mkdir') {
        if (isPc(p.side)) await api.localMkdir(target);
        else await api.sftpMkdir(sid(p.side), target);
      } else if (p.kind === 'newfile') {
        if (isPc(p.side)) await api.localCreateFile(target);
        else await api.sftpCreateFile(sid(p.side), target);
      } else if (p.entry) {
        if (isPc(p.side)) await api.localRename(p.entry.path, target);
        else await api.sftpRename(sid(p.side), p.entry.path, target);
      }
      await reload(p.side);
    } catch (e) {
      fail(e);
    }
  }

  const copyPath = (path: string) => void navigator.clipboard.writeText(path).then(() => flash('Path copied.')).catch(() => setError('Copying is not allowed here.'));

  // ------------------------------------------------------------------ Drag & drop
  const onDragStartEntry = (side: Side, entry: FileEntry, e: DragEvent) => {
    const m = pane(side);
    if (!m.sel.has(entry.path)) m.setSel(new Set([entry.path]));
    dragFrom.current = side;
    // what is dragged, fixed now: the selection state of this render is already outdated when the drop comes
    const items = m.sel.has(entry.path) ? m.selected() : [entry];
    dragItems.current = items;
    if (nativeDrag.current && kind(side) === 'remote' && (side === 'local' ? leftReady : connected)) {
      // A drag of Windows itself: it can leave the window. The files are only downloaded when Explorer (or another
      // program) takes them; dropped on the other pane of this window, it is a normal transfer (see onDropOnPane).
      e.preventDefault();
      const paths = items.map((x) => x.path);
      void api
        .sftpDragOut(sid(side), paths)
        .then((r) => {
          if (r.inside) return dropInside.current(r.x, r.y);
          if (r.error) setError(`Could not hand the files over: ${r.error}`);
          else if (r.delivered) flash(paths.length === 1 ? 'Downloaded and handed over.' : `${paths.length} items downloaded and handed over.`);
        })
        .catch(fail)
        .finally(() => {
          if (dragFrom.current === side) dragFrom.current = null;
          if (dragItems.current === items) dragItems.current = null;
        });
      return;
    }
    e.dataTransfer.setData('application/x-msv-side', side);
    e.dataTransfer.effectAllowed = 'copyMove';
  };
  /** A drag of Windows that ended on this window: find the pane (and folder) under the mouse and do what a drop there does. */
  const dropInsideAt = (x: number, y: number) => {
    const el = document.elementFromPoint(x, y);
    if (!el) return;
    const target = (['local', 'remote'] as Side[]).find((s) => paneEls[s].current?.contains(el));
    if (!target) return;
    const row = el.closest<HTMLElement>('[data-path]');
    const folder = row ? pane(target).view.find((en) => en.path === row.dataset.path && en.isDir) : undefined;
    const fake = {} as DragEvent;
    if (folder) onDropOnFolder(target, folder, fake);
    else onDropOnPane(target, fake);
  };
  // the drag ends long after it started: always use the handler of the latest render
  const dropInside = useRef(dropInsideAt);
  dropInside.current = dropInsideAt;
  const draggedEntries = (side: Side) => dragItems.current ?? pane(side).selected();
  const onDropOnPane = (target: Side, _e: DragEvent) => {
    const from = dragFrom.current;
    dragFrom.current = null;
    if (!from || from === target) return;
    void transferEntries(from, draggedEntries(from), false);
  };
  const onDropOnFolder = (target: Side, folder: FileEntry, _e: DragEvent) => {
    const from = dragFrom.current;
    dragFrom.current = null;
    if (!from) return;
    if (from === target) void moveInto(target, draggedEntries(from), folder);
    else void transferEntries(from, draggedEntries(from), false); // dropping on a folder of the other side = copy into the current folder there
  };

  // ------------------------------------------------------------------ Keyboard (like WinSCP)
  const startRename = (side: Side) => {
    const one = pane(side).selected();
    if (one.length === 1) setPrompt({ kind: 'rename', side, entry: one[0] });
  };

  const onPaneKey = (side: Side, e: KeyboardEvent) => {
    const m = pane(side);
    const sel = m.selected();
    const focused = m.view.find((x) => x.path === m.cursor) ?? sel[0];
    const ctrl = e.ctrlKey || e.metaKey;

    if (e.altKey && e.key === 'ArrowLeft') return void m.back().catch(fail);
    if (e.altKey && e.key === 'ArrowRight') return void m.forward().catch(fail);
    if (e.altKey && e.key === 'Enter') {
      if (sel.length > 0) setProps({ side, entries: sel });
      return;
    }
    if (ctrl) {
      if (e.key === 'a' || e.key === 'A') {
        e.preventDefault();
        return selectWhere(side, () => true);
      }
      if (e.key === 'r' || e.key === 'R') {
        e.preventDefault();
        return void reload(side);
      }
      if (e.key === 'h' || e.key === 'H') {
        e.preventDefault();
        return m.setShowHidden(!m.showHidden);
      }
      return;
    }

    switch (e.key) {
      case 'Enter':
        if (focused) activate(side, focused);
        break;
      case 'Backspace':
        if (m.data && m.data.parent !== m.data.path) go(side, m.data.parent);
        break;
      case 'Delete':
      case 'F8':
        e.preventDefault();
        void deleteEntries(side, sel);
        break;
      case 'F2':
        e.preventDefault();
        startRename(side);
        break;
      case 'F4':
        e.preventDefault();
        if (sel.length === 1 && !sel[0].isDir) {
          if (isPc(side)) void api.localOpen(sel[0].path).catch(fail);
          else setEditing({ entry: sel[0], sessionId: sid(side) });
        }
        break;
      case 'F5':
        e.preventDefault();
        void transferEntries(side, sel, false);
        break;
      case 'F6':
        e.preventDefault();
        void transferEntries(side, sel, true);
        break;
      case 'F7':
        e.preventDefault();
        setPrompt({ kind: 'mkdir', side });
        break;
      case 'Tab':
        e.preventDefault();
        paneEls[other(side)].current?.focus();
        break;
      case 'Escape':
        m.setSel(new Set());
        break;
      case '*': {
        const next = new Set(m.view.filter((x) => !m.sel.has(x.path)).map((x) => x.path));
        m.setSel(next);
        break;
      }
      case '+':
        setPrompt({ kind: 'mask', side });
        break;
      case '-':
        setPrompt({ kind: 'unmask', side });
        break;
      default:
    }
  };

  // ------------------------------------------------------------------ Context menu
  const contextItems = (): MenuItem[] => {
    if (!ctx) return [];
    const { side, entry } = ctx;
    const m = pane(side);
    const to = other(side);
    const targets = entry ? (m.sel.has(entry.path) ? m.selected() : [entry]) : [];
    const one = targets.length === 1 ? targets[0] : null;
    const moveWord = leftHost ? `Copy to ${sideName(to)}` : side === 'local' ? 'Upload' : 'Download';
    const moveAway = leftHost ? `Move to ${sideName(to)}` : `${moveWord} and delete here`;
    const items: MenuItem[] = [];

    if (entry) {
      items.push({ label: entry.isDir && one ? 'Open folder' : 'Open', icon: <IconFolder size={14} />, disabled: !one, onClick: () => one && activate(side, one) });
      if (!isPc(side)) items.push({ label: 'Edit (built-in editor)', icon: <IconText size={14} />, disabled: !one || one.isDir, onClick: () => one && setEditing({ entry: one, sessionId: sid(side) }) });
      if (isPc(side)) items.push({ label: 'Show in Explorer', icon: <IconFolder size={14} />, disabled: !one, onClick: () => one && void api.localReveal(one.path).catch(fail) });
      items.push({ label: `${moveWord} (F5)`, icon: side === 'local' ? <IconUpload size={14} /> : <IconDownload size={14} />, separator: true, disabled: !canTransfer, onClick: () => void transferEntries(side, targets, false) });
      items.push({ label: `${moveAway} (F6)`, icon: side === 'local' ? <IconUpload size={14} /> : <IconDownload size={14} />, disabled: !canTransfer, onClick: () => void transferEntries(side, targets, true) });
      items.push({ label: 'Rename (F2)', icon: <IconEdit size={14} />, separator: true, disabled: !one, onClick: () => startRename(side) });
      items.push({ label: isPc(side) ? 'Delete – Recycle Bin (Del)' : 'Delete (Del)', icon: <IconTrash size={14} />, danger: true, onClick: () => void deleteEntries(side, targets) });
      items.push({ label: isPc(side) ? 'Properties (Alt+Enter)' : 'Properties and permissions (Alt+Enter)', icon: <IconFile size={14} />, separator: true, onClick: () => setProps({ side, entries: targets }) });
      items.push({ label: 'Copy path', icon: <IconCopy size={14} />, disabled: !one, onClick: () => one && copyPath(one.path) });
    }
    items.push({ label: 'New file…', icon: <IconFile size={14} />, separator: !!entry, disabled: !m.data || (isPc(side) && m.data.path === ''), onClick: () => setPrompt({ kind: 'newfile', side }) });
    items.push({ label: 'New folder… (F7)', icon: <IconPlus size={14} />, disabled: !m.data || (isPc(side) && m.data.path === ''), onClick: () => setPrompt({ kind: 'mkdir', side }) });
    items.push({ label: 'Select all (Ctrl+A)', separator: true, onClick: () => selectWhere(side, () => true) });
    items.push({ label: 'Select by mask… (+)', onClick: () => setPrompt({ kind: 'mask', side }) });
    items.push({ label: 'Invert selection (*)', onClick: () => m.setSel(new Set(m.view.filter((x) => !m.sel.has(x.path)).map((x) => x.path))) });
    if (compare)
      items.push({
        label: 'Select newer and missing files',
        onClick: () => {
          const d = diffs[side];
          selectWhere(side, (x) => !x.isDir && (d?.get(x.path) === 'only' || d?.get(x.path) === 'newer' || d?.get(x.path) === 'differs'));
        },
      });
    items.push({ label: 'Refresh (Ctrl+R)', icon: <IconRefresh size={14} />, separator: true, onClick: () => void reload(side) });
    return items;
  };

  // ------------------------------------------------------------------ Layout
  const paneProps = (side: Side) => {
    const m = pane(side);
    return {
      model: { ...m, side: kind(side) },
      title: sideName(side),
      paneRef: paneEls[side],
      diff: diffs[side],
      bookmarks: bookmarks[side],
      enabled: side === 'local' ? leftReady : connected,
      dropActive: dropSide === side,
      setDropActive: (on: boolean) => setDropSide(on ? side : null),
      go: (path: string) => go(side, path),
      onToggleBookmark: () => toggleBookmark(side),
      onNewFile: () => setPrompt({ kind: 'newfile', side }),
      onNewFolder: () => setPrompt({ kind: 'mkdir', side }),
      onActivate: (en: FileEntry) => activate(side, en),
      onContext: (ev: MouseEvent, entry: FileEntry | null) => setCtx({ x: ev.clientX, y: ev.clientY, side, entry }),
      onKeyDown: (ev: KeyboardEvent) => onPaneKey(side, ev),
      onDragStartEntry: (en: FileEntry, ev: DragEvent) => onDragStartEntry(side, en, ev),
      onDropOnPane: (ev: DragEvent) => onDropOnPane(side, ev),
      onDropOnFolder: (folder: FileEntry, ev: DragEvent) => onDropOnFolder(side, folder, ev),
      onFocusPane: () => setFocusSide(side),
    };
  };

  const promptTitle: Record<PromptKind, [string, string, string]> = {
    mkdir: ['New folder', 'Folder name', 'Create'],
    newfile: ['New file', 'File name', 'Create'],
    rename: ['Rename', 'New name', 'Rename'],
    mask: ['Select by mask', 'Mask (e.g. *.log;*.txt)', 'Select'],
    unmask: ['Deselect by mask', 'Mask (e.g. *.log;*.txt)', 'Deselect'],
  };

  const running = transfers.filter((t) => t.state === 'running').length;

  return (
    <div className="sftp">
      <div className="sftp-bar">
        <span className="session-title">{server.name}</span>
        <span className="muted">SFTP · {server.username ? `${server.username}@` : ''}{server.host}:{server.port}</span>
        <span className={`pill ${status}`}>
          <span className="dot-sm" />
          {status === 'connected' ? 'Connected' : status === 'connecting' ? 'Connecting…' : 'Error'}
        </span>
        <span className="grow" />
        <label className="sftp-left">
          Left side
          <select value={leftId} onChange={(e) => setLeftId(e.target.value)} disabled={running > 0}>
            <option value="">This PC</option>
            {servers
              .filter((x) => x.protocol === 'ssh')
              .sort((a, b) => a.name.localeCompare(b.name))
              .map((x) => (
                <option key={x.id} value={x.id}>
                  {x.name}
                </option>
              ))}
          </select>
        </label>
        <button className={'ghost' + (compare ? ' on' : '')} title="Mark files that differ between the two folders" onClick={() => setCompare((c) => !c)}>
          Compare folders
        </button>
        <button className="ghost" onClick={onReconnect}>
          <IconRefresh size={15} /> Reconnect
        </button>
        <button className="ghost" onClick={onEdit}>
          <IconEdit size={15} /> Host
        </button>
      </div>

      {status === 'error' && !remote.data ? (
        <div className="sftp-fail">
          <div className="error">{error || 'Connection failed.'}</div>
          <button className="primary" onClick={onReconnect}>
            Reconnect
          </button>
        </div>
      ) : (
        <div className="sftp-main">
          <SftpPane {...paneProps('local')} />
          <div className="sftp-mid">
            <button className="primary icon-only" title={leftHost ? 'Copy to the right (F5)' : 'Upload selection (F5)'} disabled={local.sel.size === 0 || !canTransfer} onClick={() => void transferEntries('local', local.selected(), false)}>
              <IconArrowRight size={17} />
            </button>
            <button className="primary icon-only" title={leftHost ? 'Copy to the left (F5)' : 'Download selection (F5)'} disabled={remote.sel.size === 0 || !canTransfer} onClick={() => void transferEntries('remote', remote.selected(), false)}>
              <IconArrowLeft size={17} />
            </button>
          </div>
          <SftpPane {...paneProps('remote')} />
        </div>
      )}

      <div className="fkeys muted small">
        <span><b>F2</b> Rename</span>
        <span><b>F4</b> Edit</span>
        <span><b>F5</b> Copy</span>
        <span><b>F6</b> Move</span>
        <span><b>F7</b> New folder</span>
        <span><b>Del</b> Delete</span>
        <span><b>Alt+Enter</b> Properties</span>
        <span><b>Tab</b> Other side</span>
        <span className="grow" />
        <span>{sideName(focusSide)} is active</span>
      </div>

      {(error || notice) && (
        <div className={'sftp-error' + (error ? '' : ' ok')}>
          <span className={error ? 'error' : ''}>{error || notice}</span>
          <button className="ghost icon-only" onClick={() => (error ? setError('') : setNotice(''))}>
            <IconClose size={14} />
          </button>
        </div>
      )}

      {transfers.length > 0 && (
        <div className="transfers">
          {transfers.map((t) => {
            const secs = Math.max((Date.now() - t.started) / 1000, 0.5);
            const speed = t.done / secs;
            const eta = speed > 0 && t.total > t.done ? Math.ceil((t.total - t.done) / speed) : 0;
            return (
              <div key={t.id} className={'transfer ' + t.state}>
                <span className="t-dir">{leftId ? (t.direction === 'up' ? '→' : '←') : t.direction === 'up' ? '↑' : '↓'}</span>
                <span className="t-name">
                  {t.name}
                  {t.move && <span className="muted small"> (move)</span>}
                </span>
                <div className="t-bar">
                  <i style={{ width: `${t.total > 0 ? Math.min(100, (t.done / t.total) * 100) : t.state === 'done' ? 100 : 4}%` }} />
                </div>
                <span className="t-info muted small">
                  {t.state === 'running' && (t.total > 0 ? `${fmtSize(t.done)} / ${fmtSize(t.total)} · ${fmtSpeed(speed)}${eta ? ` · ${eta}s left` : ''}` : 'Starting…')}
                  {t.state === 'done' && 'Done'}
                  {t.state === 'cancelled' && 'Cancelled'}
                  {t.state === 'error' && <span className="error">{t.message}</span>}
                </span>
                {t.state === 'running' ? (
                  <button className="ghost icon-only" title="Cancel" onClick={() => void api.sftpCancel(t.id)}>
                    <IconClose size={14} />
                  </button>
                ) : (
                  <button className="ghost icon-only" title="Remove" onClick={() => setTransfers((p) => p.filter((x) => x.id !== t.id))}>
                    <IconClose size={14} />
                  </button>
                )}
              </div>
            );
          })}
          {transfers.length > 1 && running === 0 && (
            <button className="ghost small" onClick={() => setTransfers([])}>
              Clear list
            </button>
          )}
        </div>
      )}

      {ctx && <ContextMenu x={ctx.x} y={ctx.y} items={contextItems()} onClose={() => setCtx(null)} />}
      {prompt && (
        <PromptDialog
          title={promptTitle[prompt.kind][0]}
          label={promptTitle[prompt.kind][1]}
          initial={prompt.kind === 'rename' ? prompt.entry?.name : prompt.kind === 'mask' || prompt.kind === 'unmask' ? '*.*' : ''}
          confirmLabel={promptTitle[prompt.kind][2]}
          onSubmit={(v) => void submitPrompt(v)}
          onClose={() => setPrompt(null)}
        />
      )}
      {overwrite && (
        <OverwriteDialog
          names={overwrite.names}
          onChoice={(c) => {
            overwrite.resolve(c);
            setOverwrite(null);
          }}
        />
      )}
      {props && (
        <PropertiesDialog
          side={kind(props.side)}
          sessionId={sid(props.side)}
          entries={props.entries}
          onClose={() => setProps(null)}
          onChanged={() => void reload(props.side)}
          toast={(m, k) => (k === 'error' ? setError(m) : flash(m))}
        />
      )}
      {editing && <RemoteEditor sessionId={editing.sessionId} file={editing.entry} onClose={() => setEditing(null)} />}
      {leftAuth && leftHost && (
        <PasswordPrompt
          server={leftHost}
          failed
          onCancel={() => setLeftAuth(false)}
          onSubmit={(cred) => {
            leftCred.current = cred;
            setLeftAuth(false);
            setLeftRetry((n) => n + 1);
          }}
        />
      )}
      {authPrompt && (
        <PasswordPrompt
          server={server}
          failed
          onCancel={() => setAuthPrompt(false)}
          onSubmit={(cred) => {
            credRef.current = cred;
            setAuthPrompt(false);
            setRetry((n) => n + 1);
          }}
        />
      )}
    </div>
  );
}

