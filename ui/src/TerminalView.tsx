import { useEffect, useRef, useState } from 'react';
import { Terminal } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import { WebLinksAddon } from '@xterm/addon-web-links';
import '@xterm/xterm/css/xterm.css';
import { api, binaryToB64, fromB64, onEvent, toB64 } from './bridge';
import { SessionFrame } from './SessionFrame';
import { AppearanceMenu, SftpButton, SnippetMenu } from './TerminalTools';
import { findFont, findTheme, getTermSettings, onTermSettings, toXtermTheme } from './terminalThemes';
import { PasswordPrompt, isAuthError, type Credentials } from './PasswordPrompt';
import type { Server, SessionStatus } from './types';


/**
 * Turns off every input mode a remote program may have left on (mouse tracking of tmux/htop/Claude Code, ...), so the
 * next session does not get "35;171;12M" for every mouse move. Leaves the screen content and the cursor where they are.
 */
function resetModes(term: Terminal) {
  const fullScreen = term.buffer.active.type === 'alternate';
  term.write(
    '\x1b[?9l\x1b[?1000l\x1b[?1001l\x1b[?1002l\x1b[?1003l\x1b[?1004l\x1b[?1005l\x1b[?1006l\x1b[?1015l\x1b[?1016l' + // mouse + focus reports
      '\x1b[?2004l\x1b[?1l\x1b>' + // bracketed paste, cursor keys, keypad
      (fullScreen ? '\x1b[?1049l' : '') + // back from the full-screen buffer (only then: it also restores the cursor)
      '\x1b7\x1b[r\x1b8' + // whole screen scrolls again (resetting the region moves the cursor home: save/restore it)
      '\x1b[?25h\x1b[0m', // cursor visible, normal colours
  );
}

/**
 * An SSH terminal (xterm.js). Stays mounted as long as the tab is open - even when you switch to
 * another tab (it is only hidden then). That way scrollback and connection are not lost.
 */
export function TerminalView({
  tabId,
  server,
  active,
  reconnectKey,
  onStatus,
  onReconnect,
  onDuplicate,
  onEdit,
  onOpenSftp,
  onManageSnippets,
  bare,
  place,
  registerSender,
  onUserInput,
}: {
  /** Where the terminal is shown (a tab or a split view); changes when it is moved. */
  place?: string;
  tabId: string;
  server: Server;
  active: boolean;
  reconnectKey: number;
  onStatus: (tabId: string, status: SessionStatus) => void;
  onReconnect: () => void;
  onDuplicate: () => void;
  onEdit: () => void;
  onOpenSftp: () => void;
  onManageSnippets: () => void;
  /** Only the terminal, without toolbar (for the split view). */
  bare?: boolean;
  /** Registers a function that sends text into this terminal as if typed. */
  registerSender?: (send: ((text: string) => void) | null) => void;
  /** Called on every user input (for broadcast). */
  onUserInput?: (data: string) => void;
}) {
  const hostRef = useRef<HTMLDivElement>(null);
  const termRef = useRef<Terminal | null>(null);
  const fitRef = useRef<FitAddon | null>(null);
  const statusRef = useRef<SessionStatus>('connecting');
  const activeRef = useRef(active);
  const credRef = useRef<Credentials | undefined>(undefined);
  const [retry, setRetry] = useState(0);
  const [prompt, setPrompt] = useState<'none' | 'missing' | 'failed'>('none');
  const reconnectRef = useRef(onReconnect);
  const [status, setStatusState] = useState<SessionStatus>('connecting');
  // "The terminal does not react": typed keys, but nothing comes back (dead key stuck, focus lost, connection gone)
  const [stuck, setStuck] = useState(false);
  /** Path of the file this terminal is written into, or null. */
  const [recording, setRecording] = useState<string | null>(null);
  const recordingRef = useRef<string | null>(null);
  recordingRef.current = recording;
  const lastDataRef = useRef(Date.now());
  const keysSinceDataRef = useRef(0);
  const stuckTimerRef = useRef(0);
  const tailRef = useRef('');
  const [bg, setBg] = useState(() => findTheme(getTermSettings().theme).bg);
  activeRef.current = active;
  reconnectRef.current = onReconnect;
  const inputRef = useRef(onUserInput);
  inputRef.current = onUserInput;

  const setStatus = (s: SessionStatus) => {
    statusRef.current = s;
    setStatusState(s);
    onStatus(tabId, s);
  };

  // ---------------------------------------------------------------- Build the terminal once
  useEffect(() => {
    const st = getTermSettings();
    const term = new Terminal({
      fontFamily: findFont(st.font).css,
      fontSize: st.fontSize,
      lineHeight: 1.18,
      cursorBlink: st.cursorBlink,
      cursorStyle: st.cursorStyle,
      scrollback: st.scrollback,
      allowProposedApi: true,
      theme: toXtermTheme(findTheme(st.theme)),
    });
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.loadAddon(
      new WebLinksAddon((event, uri) => {
        if (!event.ctrlKey && !event.metaKey) return;
        try {
          const parsed = new URL(uri);
          if (parsed.protocol === 'https:' || parsed.protocol === 'http:') window.open(parsed.toString(), '_blank', 'noopener,noreferrer');
        } catch {
          /* ignore invalid link */
        }
      }),
    );
    const hostEl = hostRef.current!;
    term.open(hostEl);
    termRef.current = term;
    fitRef.current = fit;

    const copySelection = () => {
      const text = term.getSelection();
      if (text) navigator.clipboard?.writeText(text).catch(() => undefined);
      return text.length > 0;
    };
    const paste = () => navigator.clipboard?.readText().then((t) => t && term.paste(t)).catch(() => undefined);

    // Copy/paste like in Windows Terminal.
    term.attachCustomKeyEventHandler((ev) => {
      if (ev.type !== 'keydown') return true;
      const k = ev.key.toLowerCase();
      // preventDefault: otherwise the browser also runs its own copy/paste and the text arrives twice (Linux)
      if (ev.ctrlKey && ev.shiftKey && k === 'c') {
        ev.preventDefault();
        copySelection();
        return false;
      }
      if (ev.ctrlKey && ev.shiftKey && k === 'v') {
        ev.preventDefault();
        void paste();
        return false;
      }
      if (ev.ctrlKey && !ev.shiftKey && !ev.altKey && k === 'c' && term.hasSelection()) {
        copySelection();
        term.clearSelection();
        return false;
      }
      return true;
    });
    const onContext = (e: MouseEvent) => {
      e.preventDefault();
      if (term.hasSelection()) {
        copySelection();
        term.clearSelection();
      } else void paste();
    };
    hostEl.addEventListener('contextmenu', onContext);

    // Dead keys (^, ´, `) or an input method can leave the hidden input field in a half finished state, then no key
    // arrives any more. If no key follows a dead key for a moment, the input field is reset.
    let deadTimer: number | undefined;
    const resetInput = () => {
      const ta = term.textarea;
      if (ta) {
        ta.blur();
        ta.value = '';
      }
      term.focus();
    };
    const onKeyCapture = (ev: KeyboardEvent) => {
      window.clearTimeout(deadTimer);
      if (ev.key === 'Dead') deadTimer = window.setTimeout(resetInput, 2500);
    };
    const onCompositionEnd = () => window.clearTimeout(deadTimer);
    hostEl.addEventListener('keydown', onKeyCapture, true);
    hostEl.addEventListener('compositionend', onCompositionEnd, true);
    // a click anywhere in the terminal area (also the padding) and coming back to the window give the keyboard back to the terminal
    const wrap = hostEl.parentElement;
    const refocus = () => {
      if (activeRef.current) term.focus();
    };
    wrap?.addEventListener('mousedown', refocus);
    window.addEventListener('focus', refocus);

    term.onData((d) => {
      if (statusRef.current === 'connected') {
        void api.sshInput(tabId, toB64(d)).catch(() => undefined);
        inputRef.current?.(d);
        keysSinceDataRef.current++;
        // Judge only after the first unanswered key had a fair chance: wait 6 s from that key, and flag only if still nothing came back
        if (keysSinceDataRef.current === 1) {
          window.clearTimeout(stuckTimerRef.current);
          stuckTimerRef.current = window.setTimeout(() => {
            if (
              keysSinceDataRef.current >= 4 &&
              statusRef.current === 'connected' &&
              term.buffer.active.type !== 'alternate' &&
              !/pass(word|phrase|wort)|\bpin\b|\[sudo\]/i.test(tailRef.current)
            )
              setStuck(true);
          }, 6000);
        }
      }
      else if (d === '\r' && (statusRef.current === 'closed' || statusRef.current === 'error')) reconnectRef.current();
    });
    term.onBinary((d) => {
      if (statusRef.current === 'connected') void api.sshInput(tabId, binaryToB64(d)).catch(() => undefined);
    });
    term.onResize(({ cols, rows }) => {
      if (statusRef.current === 'connected') void api.sshResize(tabId, cols, rows).catch(() => undefined);
    });

    // Follow the size when the container changes (only when visible).
    let raf = 0;
    const ro = new ResizeObserver(() => {
      cancelAnimationFrame(raf);
      raf = requestAnimationFrame(() => {
        if (hostRef.current && hostRef.current.clientWidth > 0 && hostRef.current.clientHeight > 0) fit.fit();
      });
    });
    ro.observe(hostRef.current!);

    // Events from the host for this session
    const off = onEvent((e) => {
      if (!('sessionId' in e) || e.sessionId !== tabId) return;
      if (e.event === 'ssh.data') {
        lastDataRef.current = Date.now();
        keysSinceDataRef.current = 0;
        window.clearTimeout(stuckTimerRef.current);
        tailRef.current = (tailRef.current + atob(e.data)).slice(-80);
        setStuck((v) => (v ? false : v));
        term.write(fromB64(e.data));
      }
      else if (e.event === 'ssh.info') term.writeln(`\x1b[2m${e.message}\x1b[0m`);
      else if (e.event === 'ssh.closed') {
        setStatus('closed');
        resetModes(term);
        term.writeln(`\r\n\x1b[33m● Disconnected${e.reason ? ` (${e.reason})` : ''}. Press Enter to reconnect.\x1b[0m`);
        if (recordingRef.current) {
          term.writeln(`\x1b[2m● Recording saved: ${recordingRef.current}\x1b[0m`);
          setRecording(null);
        }
      }
      else if (e.event === 'ssh.recording') {
        setRecording(e.path);
        if (e.path) term.writeln(`\r\n\x1b[2m● Recording to ${e.path}\x1b[0m`);
        else if (e.saved) term.writeln(`\r\n\x1b[2m● Recording saved: ${e.saved}\x1b[0m`);
      }
    });

    // Copy selected text automatically (if enabled in the settings)
    term.onSelectionChange(() => {
      if (getTermSettings().copyOnSelect && term.hasSelection()) navigator.clipboard?.writeText(term.getSelection()).catch(() => undefined);
    });

    // Change appearance live (theme, font, size)
    const offSettings = onTermSettings((n) => {
      term.options.theme = toXtermTheme(findTheme(n.theme));
      term.options.fontFamily = findFont(n.font).css;
      term.options.fontSize = n.fontSize;
      term.options.cursorStyle = n.cursorStyle;
      term.options.cursorBlink = n.cursorBlink;
      term.options.scrollback = n.scrollback;
      setBg(findTheme(n.theme).bg);
      requestAnimationFrame(() => {
        try {
          if (hostRef.current && hostRef.current.clientWidth > 0) fit.fit();
        } catch {
          /* ignore */
        }
      });
    });

    return () => {
      off();
      offSettings();
      ro.disconnect();
      cancelAnimationFrame(raf);
      hostEl.removeEventListener('contextmenu', onContext);
      hostEl.removeEventListener('keydown', onKeyCapture, true);
      hostEl.removeEventListener('compositionend', onCompositionEnd, true);
      wrap?.removeEventListener('mousedown', refocus);
      window.removeEventListener('focus', refocus);
      window.clearTimeout(deadTimer);
      term.dispose();
      termRef.current = null;
      fitRef.current = null;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tabId]);

  // ---------------------------------------------------------------- (Re)connect
  useEffect(() => {
    const term = termRef.current;
    const fit = fitRef.current;
    if (!term || !fit) return;
    let cancelled = false;

    // Modes the previous program switched on (mouse tracking of tmux/htop, ...) must not survive into the new session:
    // otherwise every mouse move is typed into the new shell as "35;171;12M"
    resetModes(term);
    if (reconnectKey > 0) term.writeln('\x1b[2m────────── new connection ──────────\x1b[0m');
    term.writeln(
      server.protocol === 'local'
        ? `\x1b[2mStarting ${server.name} …\x1b[0m`
        : server.protocol === 'serial'
        ? `\x1b[2mOpening ${server.host} at ${server.port} baud …\x1b[0m`
        : `\x1b[2m${server.protocol === 'telnet' ? 'Telnet: connecting to ' : 'Connecting to '}${server.username && server.protocol === 'ssh' ? server.username + '@' : ''}${server.host}:${server.port} …\x1b[0m`,
    );
    const cred = credRef.current;
    credRef.current = undefined;

    // Password host without a saved password: ask right away, like PuTTY.
    if (!cred && server.protocol === 'ssh' && server.auth === 'password' && !server.password && !server.identityId) {
      term.writeln('\x1b[2mNo password saved – please enter it.\x1b[0m');
      setStatus('error');
      setPrompt('missing');
      return;
    }
    setStatus('connecting');

    try {
      if (hostRef.current && hostRef.current.clientWidth > 0) fit.fit();
    } catch {
      /* container has no size yet */
    }

    const cols = term.cols || 120;
    const rows = term.rows || 30;
    // A shell of this PC is not a saved host: it is named by its id (the host field).
    (server.protocol === 'local' ? api.shellOpen(tabId, server.host, cols, rows) : api.sshOpen(tabId, server.id, cols, rows, cred))
      .then(() => {
        if (cancelled) return;
        setStatus('connected');
        // a fresh, empty input field: WebKit (Linux) sometimes keeps the old one in a state where no key arrives
        if (activeRef.current) {
          term.textarea?.blur();
          if (term.textarea) term.textarea.value = '';
          term.focus();
        }
        // Report the size once more to be safe (the layout may have changed while connecting)
        void api.sshResize(tabId, term.cols, term.rows).catch(() => undefined);
      })
      .catch((err: Error) => {
        if (cancelled) return;
        setStatus('error');
        term.writeln(`\r\n\x1b[31m✖ ${err.message}\x1b[0m`);
        term.writeln('\x1b[2mPress Enter to try again.\x1b[0m');
        if (isAuthError(err.message)) setPrompt('failed');
      });

    return () => {
      cancelled = true;
      void api.sshClose(tabId).catch(() => undefined);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tabId, reconnectKey, retry]);

  // ---------------------------------------------------------------- Sender for broadcast
  useEffect(() => {
    registerSender?.((text) => {
      if (statusRef.current === 'connected') void api.sshInput(tabId, toB64(text)).catch(() => undefined);
    });
    return () => registerSender?.(null);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [tabId]);

  // ---------------------------------------------------------------- Moved between a tab and a split view
  const placeRef = useRef(place);
  useEffect(() => {
    if (placeRef.current === place) return;
    placeRef.current = place;
    const id = requestAnimationFrame(() => {
      const term = termRef.current;
      if (!term) return;
      try {
        fitRef.current?.fit();
      } catch {
        /* no size yet */
      }
      term.scrollToBottom(); // moving the element resets its scroll position
      term.refresh(0, term.rows - 1);
      if (activeRef.current) term.focus();
    });
    return () => cancelAnimationFrame(id);
  }, [place]);

  // ---------------------------------------------------------------- Focus when switching
  useEffect(() => {
    if (!active) return;
    const id = requestAnimationFrame(() => {
      try {
        fitRef.current?.fit();
      } catch {
        /* ignore */
      }
      termRef.current?.focus();
    });
    return () => cancelAnimationFrame(id);
  }, [active]);

  /** Resets the keyboard input of the terminal and checks that the connection still answers. */
  const fixInput = async () => {
    const term = termRef.current;
    if (!term) return;
    const ta = term.textarea;
    if (ta) {
      ta.blur();
      ta.value = '';
    }
    term.focus();
    if (statusRef.current !== 'connected') return;
    const alive = await api.sshPing(tabId).catch(() => false);
    if (alive) {
      setStuck(false);
      keysSinceDataRef.current = 0;
      term.writeln('\r\n\x1b[2m● Connection is alive, input was reset.\x1b[0m');
    } else {
      setStuck(false);
      setStatus('error');
      term.writeln('\r\n\x1b[31m✖ The connection does not answer any more. Press Enter to reconnect.\x1b[0m');
    }
  };

  const stuckBanner = stuck && status === 'connected' && (
    <div className="term-stuck" role="alert">
      <span>The terminal does not react.</span>
      <button className="primary" onClick={() => void fixInput()}>
        Check and fix
      </button>
      <button onClick={onReconnect}>Reconnect</button>
      <button className="ghost" onClick={() => setStuck(false)} aria-label="Hide">
        ×
      </button>
    </div>
  );

  const passwordModal = prompt !== 'none' && (
    <PasswordPrompt
      server={server}
      failed={prompt === 'failed'}
      onCancel={() => setPrompt('none')}
      onSubmit={(cred) => {
        credRef.current = cred;
        setPrompt('none');
        setRetry((n) => n + 1);
      }}
    />
  );

  return (
    <SessionFrame
      bare={bare}
      server={server}
      status={status}
      onReconnect={onReconnect}
      onDuplicate={onDuplicate}
      onEdit={onEdit}
      extraActions={
        <>
          <SnippetMenu
            server={server}
            onSend={(text) => {
              if (statusRef.current === 'connected') void api.sshInput(tabId, toB64(text)).catch(() => undefined);
              termRef.current?.focus();
            }}
            onManage={onManageSnippets}
          />
          <AppearanceMenu />
          <button
            className={'ghost rec-button' + (recording ? ' on' : '')}
            title={recording ? `Recording to ${recording} - click to stop` : 'Record this session into a text file'}
            onClick={() => void api.sshRecord(tabId, !recording).catch((err: Error) => termRef.current?.writeln(`\r\n\x1b[31m✖ ${err.message}\x1b[0m`))}
            disabled={status !== 'connected'}
          >
            <i className="rec-dot" />
            {recording ? 'Stop' : 'Rec'}
          </button>
          <button className="ghost" title="Terminal does not react? Resets the keyboard input and checks the connection" onClick={() => void fixInput()} disabled={status !== 'connected'}>
            Fix input
          </button>
          {server.protocol === 'ssh' && <SftpButton onClick={onOpenSftp} />}
        </>
      }
    >
      <div className="term-wrap" style={{ background: bg }}>
        <div className="term-host" ref={hostRef} />
        {stuckBanner}
      </div>
      {passwordModal}
    </SessionFrame>
  );
}
