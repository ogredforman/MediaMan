import { useCallback, useEffect, useEffectEvent, useRef, useState } from 'react';
import { formatPosition } from '../../lib/mediaFormat';
import { usePlayerView, type PlayerAction, type PlayerController, type PlayerView } from '../../lib/playerController';
import { clampVolume, iconButtonClass, idleMs, keyNoticeMs, maxSpeed, minSpeed, skipBackSeconds, skipForwardSeconds, speedStep, volumeStep, windowButtonClass } from './controls';
import { NoticeToast } from './NoticeToast';
import { BackIcon, CloseIcon, FullscreenIcon, MaximizeIcon, MinimizeIcon, NextIcon, PauseIcon, PlayIcon, PreviousIcon, SkipIcon } from './playerIcons';
import { SeekBar } from './SeekBar';
import { TrackMenu, type TrackMenuKind } from './TrackMenu';
import { UpNextCard } from './UpNextCard';
import { VolumeControl } from './VolumeControl';

/**
 * The player's on-screen controls (SPEC §11), drawn over the video: a top bar with Back, the title and, when the
 * player covers the window's own controls and isn't fullscreen, minimize, maximize/restore and close; and a bottom
 * panel with the seek bar, transport, time, audio and subtitle menus, volume and fullscreen; the Up next card and
 * notices sit above it and stay up when the controls hide. Controls and the cursor hide after `idleMs` without input
 * while playing and no menu is open. Keys, YouTube's, and the same whatever has focus (a focused button or slider
 * doesn't act on them too; an open track menu keeps its own arrows and Space): Space/K play or pause, ←/→ skip 10 s, J/L
 * back and forward 10 s, ↑/↓ volume, 0–9 seek to 0–90 %, Home/End start and end, M mute, F fullscreen, C subtitles on
 * and off, A and Shift+C the audio and subtitle menus, N/P or Shift+N/Shift+P next and previous episode, Enter Play now
 * (a focused button still takes Enter); Esc closes a menu, then cancels Up next, then leaves fullscreen, then goes Back.
 * Volume, speed and seek-to-percent show a short notice. A double-click toggles fullscreen.
 */
export function PlayerOverlay({ controller }: { controller: PlayerController }) {
  const view = usePlayerView(controller);
  const [idle, setIdle] = useState(false);
  const idleTimer = useRef<number | undefined>(undefined);
  const [menu, setMenu] = useState<TrackMenuKind | null>(null);
  const upNext = useUpNextAnswer(controller, view);
  const [keyNotice, setKeyNotice] = useState<string | undefined>(undefined);
  const keyNoticeTimer = useRef<number | undefined>(undefined);
  const lastSubtitle = useRef<{ title: string; id: number } | undefined>(undefined);
  const showKeyNotice = (text: string) => {
    setKeyNotice(text);
    window.clearTimeout(keyNoticeTimer.current);
    keyNoticeTimer.current = window.setTimeout(() => {
      setKeyNotice(undefined);
    }, keyNoticeMs);
  };
  useEffect(() => () => {
    window.clearTimeout(keyNoticeTimer.current);
  }, []);
  const [dismissedNotice, setDismissedNotice] = useState<string | undefined>(undefined);
  // A notice that goes away and comes back shows again.
  if (view?.notice === undefined && dismissedNotice !== undefined) setDismissedNotice(undefined);
  const notice = view?.notice !== undefined && view.notice !== dismissedNotice ? view.notice : undefined;

  const armIdle = useCallback(() => {
    window.clearTimeout(idleTimer.current);
    idleTimer.current = window.setTimeout(() => {
      setIdle(true);
    }, idleMs);
  }, []);

  // Input anywhere in the window counts, including over the video where there is no control to take it.
  useEffect(() => {
    const wake = () => {
      setIdle(false);
      armIdle();
    };
    const onDoubleClick = (event: MouseEvent) => {
      if (event.target instanceof Element && event.target.closest('button, input, [role="slider"]')) return;
      controller.act({ type: 'toggleFullscreen' });
    };
    armIdle();
    window.addEventListener('mousemove', wake);
    window.addEventListener('mousedown', wake);
    window.addEventListener('dblclick', onDoubleClick);
    return () => {
      window.clearTimeout(idleTimer.current);
      window.removeEventListener('mousemove', wake);
      window.removeEventListener('mousedown', wake);
      window.removeEventListener('dblclick', onDoubleClick);
    };
  }, [controller, armIdle]);

  /** A key for the open menu, the Up next card or the menu shortcuts; false leaves it to `keyAction`. */
  const overlayKey = (event: KeyboardEvent): boolean => {
    if (event.ctrlKey || event.metaKey || event.altKey || event.repeat) return false;
    const target = event.target;
    const toggleMenu = (kind: TrackMenuKind, tracks: number) => {
      if (tracks === 0) return false;
      setMenu(menu === kind ? null : kind);
      return true;
    };
    switch (event.key) {
      case 'Escape':
        if (menu !== null) {
          setMenu(null);
          return true;
        }
        if (upNext.offer !== undefined) {
          upNext.answer('cancel');
          return true;
        }
        return false;
      case 'Enter':
        if (upNext.offer === undefined || target instanceof HTMLButtonElement || target instanceof HTMLInputElement) return false;
        upNext.answer('play');
        return true;
      case 'a':
      case 'A':
        return toggleMenu('audio', view?.audioTracks.length ?? 0);
      case 'c':
      case 'C': {
        if (event.shiftKey) return toggleMenu('subtitle', view?.subtitleTracks.length ?? 0);
        const tracks = controller.getView()?.subtitleTracks ?? [];
        if (tracks.length === 0) return true;
        const on = tracks.find((track) => track.selected);
        if (on) {
          lastSubtitle.current = { title: controller.getView()?.title ?? '', id: on.id };
          controller.act({ type: 'selectSubtitle', trackId: null });
          showKeyNotice('Subtitles off');
        } else {
          const back = tracks.find((track) => lastSubtitle.current?.title === controller.getView()?.title && track.id === lastSubtitle.current.id) ?? tracks.find((track) => !track.forced) ?? tracks[0];
          if (back) controller.act({ type: 'selectSubtitle', trackId: back.id });
          showKeyNotice('Subtitles on');
        }
        return true;
      }
      default:
        return false;
    }
  };

  const onKey = useEffectEvent((event: KeyboardEvent) => {
    setIdle(false);
    armIdle();
    if (overlayKey(event)) {
      event.preventDefault();
      return;
    }
    const key = keyAction(event, controller.getView());
    if (key === undefined) return;
    event.preventDefault();
    controller.act(key.action);
    if (key.notice !== undefined) showKeyNotice(key.notice);
  });
  useEffect(() => {
    const listener = (event: KeyboardEvent) => {
      onKey(event);
    };
    // A focused button clicks on Space's key-up, so that one is ours too.
    const spaceUp = (event: KeyboardEvent) => {
      if (event.key === ' ' && !inMenu(event.target)) event.preventDefault();
    };
    window.addEventListener('keydown', listener);
    window.addEventListener('keyup', spaceUp);
    return () => {
      window.removeEventListener('keydown', listener);
      window.removeEventListener('keyup', spaceUp);
    };
  }, []);

  const act = (action: PlayerAction) => {
    controller.act(action);
  };
  // Paused, or with a menu open, the controls stay up so the viewer sees where they are.
  const hidden = idle && view !== null && !view.paused && menu === null;
  const fade = `transition-opacity duration-(--motion-normal) ${hidden ? 'pointer-events-none opacity-0' : 'opacity-100'}`;

  return (
    <div
      data-controls={hidden ? 'hidden' : 'shown'}
      className={`fixed inset-0 flex flex-col justify-between overflow-hidden text-fg select-none ${hidden ? 'cursor-none' : ''}`}
    >
      <header className={`flex items-center gap-3 bg-linear-to-b from-bg/90 to-bg/0 px-4 pt-4 pb-16 ${fade}`}>
        <button type="button" className={iconButtonClass} aria-label="Back" title="Back (Esc)" onClick={() => { act({ type: 'back' }); }}>
          <BackIcon />
        </button>
        {view && <h1 className="truncate text-lg font-semibold [text-shadow:0_1px_4px_rgb(0_0_0/0.6)]">{view.title}</h1>}
        {view?.maximized !== undefined && !view.fullscreen && <WindowControls maximized={view.maximized} act={act} />}
      </header>

      {(view === null || view.buffering) && (
        <p role="status" className="self-center rounded-card bg-bg/80 px-4 py-2 text-sm shadow-soft">
          {view === null ? 'Starting playback…' : 'Buffering…'}
        </p>
      )}

      {keyNotice !== undefined && (
        <p role="status" className="absolute top-1/4 left-1/2 -translate-x-1/2 rounded-card bg-bg/80 px-4 py-2 text-lg font-semibold tabular-nums shadow-soft">
          {keyNotice}
        </p>
      )}
      {notice !== undefined && <NoticeToast key={notice} text={notice} onDismiss={() => { setDismissedNotice(notice); }} />}
      {view && upNext.offer !== undefined && <UpNextCard offer={upNext.offer} positionSeconds={view.positionSeconds} onAnswer={upNext.answer} />}

      {view && <BottomPanel view={view} act={act} menu={menu} onMenuChange={setMenu} className={fade} />}
    </div>
  );
}

/** Minimize, maximize/restore and close, flush with the window's top right where the OS draws its own. */
function WindowControls({ maximized, act }: { maximized: boolean; act: (action: PlayerAction) => void }) {
  return (
    // In the header's flow, so a long title truncates before them; pulled out of its padding into the corner.
    <div className="-mt-4 -mr-4 ml-auto flex shrink-0 self-start">
      <button type="button" className={windowButtonClass} aria-label="Minimize" title="Minimize" onClick={() => { act({ type: 'minimize' }); }}>
        <MinimizeIcon />
      </button>
      <button type="button" className={windowButtonClass} aria-label={maximized ? 'Restore' : 'Maximize'} title={maximized ? 'Restore' : 'Maximize'} onClick={() => { act({ type: 'toggleMaximize' }); }}>
        <MaximizeIcon restore={maximized} />
      </button>
      <button type="button" className={windowButtonClass} aria-label="Close" title="Close" onClick={() => { act({ type: 'close' }); }}>
        <CloseIcon />
      </button>
    </div>
  );
}

/**
 * The Up next offer still waiting for an answer, and the one way to answer it: the first answer (countdown, button,
 * key or seek) goes to the controller and hides the card until the controller takes the offer away and makes another.
 */
function useUpNextAnswer(controller: PlayerController, view: PlayerView | null) {
  const offered = view?.upNext !== undefined;
  const [answered, setAnswered] = useState(false);
  const [wasOffered, setWasOffered] = useState(offered);
  // The countdown and a click can both answer before the next render; only the first counts.
  const answeredNow = useRef(false);
  if (offered !== wasOffered) {
    setWasOffered(offered);
    if (!offered) setAnswered(false);
  }
  useEffect(() => {
    if (!offered) answeredNow.current = false;
  }, [offered]);
  const answer = useCallback(
    (choice: 'play' | 'cancel') => {
      if (answeredNow.current) return;
      answeredNow.current = true;
      setAnswered(true);
      controller.act({ type: 'upNext', choice });
    },
    [controller],
  );
  return { offer: answered ? undefined : view?.upNext, answer };
}

interface BottomPanelProps {
  view: PlayerView;
  act: (action: PlayerAction) => void;
  menu: TrackMenuKind | null;
  onMenuChange: (menu: TrackMenuKind | null) => void;
  className: string;
}

function BottomPanel({ view, act, menu, onMenuChange, className }: BottomPanelProps) {
  const { previous, next } = view.episodes ?? {};
  const menuOpenChange = (kind: TrackMenuKind) => (open: boolean) => {
    onMenuChange(open ? kind : null);
  };
  return (
    <div className={`bg-linear-to-t from-bg/95 via-bg/70 to-bg/0 px-6 pt-20 pb-4 ${className}`}>
      <SeekBar
        positionSeconds={view.positionSeconds}
        durationSeconds={view.durationSeconds}
        bufferedSeconds={view.bufferedSeconds}
        chapters={view.chapters}
        onSeek={(seconds) => { act({ type: 'seekTo', seconds }); }}
      />
      <div className="mt-2 flex items-center gap-1">
        {previous !== undefined && (
          <button type="button" className={iconButtonClass} aria-label={`Previous episode: ${previous}`} title={`Previous episode (Shift+P): ${previous}`} onClick={() => { act({ type: 'episode', choice: 'previous' }); }}>
            <PreviousIcon />
          </button>
        )}
        <button type="button" className={iconButtonClass} aria-label={`Back ${String(skipBackSeconds)} seconds`} title={`Back ${String(skipBackSeconds)} s (← or J)`} onClick={() => { act({ type: 'seekBy', seconds: -skipBackSeconds }); }}>
          <SkipIcon seconds={skipBackSeconds} back />
        </button>
        <button type="button" className={`${iconButtonClass} h-12 w-12`} aria-label={view.paused ? 'Play' : 'Pause'} title={view.paused ? 'Play (Space or K)' : 'Pause (Space or K)'} onClick={() => { act({ type: 'togglePause' }); }}>
          {view.paused ? <PlayIcon /> : <PauseIcon />}
        </button>
        <button type="button" className={iconButtonClass} aria-label={`Forward ${String(skipForwardSeconds)} seconds`} title={`Forward ${String(skipForwardSeconds)} s (→ or L)`} onClick={() => { act({ type: 'seekBy', seconds: skipForwardSeconds }); }}>
          <SkipIcon seconds={skipForwardSeconds} back={false} />
        </button>
        {next !== undefined && (
          <button type="button" className={iconButtonClass} aria-label={`Next episode: ${next}`} title={`Next episode (Shift+N): ${next}`} onClick={() => { act({ type: 'episode', choice: 'next' }); }}>
            <NextIcon />
          </button>
        )}
        <span className="ml-3 text-sm tabular-nums">
          {formatPosition(view.positionSeconds)}
          {view.durationSeconds > 0 && <span className="text-fg-muted"> / {formatPosition(view.durationSeconds)}</span>}
        </span>
        <div className="ml-auto flex items-center gap-1">
          {view.audioTracks.length > 0 && (
            <TrackMenu
              kind="audio"
              tracks={view.audioTracks}
              open={menu === 'audio'}
              onOpenChange={menuOpenChange('audio')}
              onSelect={(trackId) => { if (trackId !== null) act({ type: 'selectAudio', trackId }); }}
            />
          )}
          {view.subtitleTracks.length > 0 && (
            <TrackMenu
              kind="subtitle"
              tracks={view.subtitleTracks}
              open={menu === 'subtitle'}
              onOpenChange={menuOpenChange('subtitle')}
              onSelect={(trackId) => { act({ type: 'selectSubtitle', trackId }); }}
            />
          )}
          <VolumeControl
            volume={view.volume}
            muted={view.muted}
            onToggleMute={() => { act({ type: 'toggleMute' }); }}
            onSetVolume={(volume) => { act({ type: 'setVolume', volume }); }}
          />
          <button type="button" className={iconButtonClass} aria-label={view.fullscreen ? 'Exit fullscreen' : 'Fullscreen'} title={view.fullscreen ? 'Exit fullscreen (F)' : 'Fullscreen (F)'} onClick={() => { act({ type: 'toggleFullscreen' }); }}>
            <FullscreenIcon exit={view.fullscreen} />
          </button>
        </div>
      </div>
    </div>
  );
}

function inMenu(target: EventTarget | null): boolean {
  return target instanceof Element && target.closest('[role="menu"]') !== null;
}

/**
 * The OSD's keyboard shortcuts, the same whatever has focus (the caller prevents the default, so a focused button or
 * slider doesn't act too); undefined leaves the key alone. Space inside an open track menu picks its item instead.
 */
function keyAction(event: KeyboardEvent, view: PlayerView | null): { action: PlayerAction; notice?: string } | undefined {
  if (event.ctrlKey || event.metaKey || event.altKey) return undefined;
  // Holding a key repeats only seeking and volume, never a toggle.
  const repeatable = ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'j', 'J', 'l', 'L', ',', '.'].includes(event.key);
  if (event.repeat && !repeatable) return undefined;
  switch (event.key) {
    case 'Escape':
      return { action: view?.fullscreen ? { type: 'toggleFullscreen' } : { type: 'back' } };
    case 'f':
    case 'F':
      return { action: { type: 'toggleFullscreen' } };
  }
  if (view === null) return undefined;
  const volume = (to: number) => {
    const next = clampVolume(to);
    return { action: { type: 'setVolume', volume: next } as const, notice: `Volume ${String(next)}%` };
  };
  const speed = (to: number) => {
    const next = Math.min(maxSpeed, Math.max(minSpeed, to));
    return { action: { type: 'setSpeed', speed: next } as const, notice: `Speed ${String(next)}×` };
  };
  switch (event.key) {
    case ',':
      return view.paused ? { action: { type: 'frameStep', direction: 'back' } } : undefined;
    case '.':
      return view.paused ? { action: { type: 'frameStep', direction: 'forward' } } : undefined;
    case '<':
      return speed(view.speed - speedStep);
    case '>':
      return speed(view.speed + speedStep);
    case ' ':
      return inMenu(event.target) ? undefined : { action: { type: 'togglePause' } };
    case 'k':
    case 'K':
      return { action: { type: 'togglePause' } };
    case 'ArrowLeft':
    case 'j':
    case 'J':
      return { action: { type: 'seekBy', seconds: -skipBackSeconds } };
    case 'ArrowRight':
    case 'l':
    case 'L':
      return { action: { type: 'seekBy', seconds: skipForwardSeconds } };
    case 'ArrowUp':
      return volume(view.volume + volumeStep);
    case 'ArrowDown':
      return volume(view.volume - volumeStep);
    case 'Home':
      return view.durationSeconds > 0 ? { action: { type: 'seekTo', seconds: 0 } } : undefined;
    case 'End':
      return view.durationSeconds > 0 ? { action: { type: 'seekTo', seconds: view.durationSeconds } } : undefined;
    case 'm':
    case 'M':
      return { action: { type: 'toggleMute' } };
    case 'n':
    case 'N':
      return view.episodes?.next !== undefined ? { action: { type: 'episode', choice: 'next' } } : undefined;
    case 'p':
    case 'P':
      return view.episodes?.previous !== undefined ? { action: { type: 'episode', choice: 'previous' } } : undefined;
    default:
      if (/^[0-9]$/.test(event.key) && !event.shiftKey && view.durationSeconds > 0) {
        const tenth = Number(event.key);
        return { action: { type: 'seekTo', seconds: (view.durationSeconds * tenth) / 10 }, notice: `${String(tenth * 10)}%` };
      }
      return undefined;
  }
}
