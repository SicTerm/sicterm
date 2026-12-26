import type { Terminal } from '@xterm/xterm';

// Chromium leaves keyCode at zero on synthetic events. xterm translates the physical key on keydown.
export function verificationKeyCode(key: string, code?: string): number {
  const physical = code || key;
  if (/^Numpad[0-9]$/.test(physical)) return 96 + Number(physical.slice(-1));
  if (/^Digit[0-9]$|^Key[A-Z]$/.test(physical)) return physical.charCodeAt(physical.length - 1);
  if (/^F([1-9]|1[0-9]|2[0-4])$/.test(physical)) return 111 + Number(physical.slice(1));
  const named: Record<string, number> = {
    Backspace: 8, Tab: 9, Enter: 13, NumpadEnter: 13, Escape: 27, Space: 32, PageUp: 33, PageDown: 34, End: 35, Home: 36,
    ArrowLeft: 37, ArrowUp: 38, ArrowRight: 39, ArrowDown: 40, Insert: 45, Delete: 46, Equal: 187, Minus: 189
  };
  return named[physical] ?? (key.length === 1 ? key.toUpperCase().charCodeAt(0) : 0);
}

// WebView2 can restore DOM focus before the press reaches the page. Only a forwarded key or a press acknowledges
// focus. SicTerm giving the pane the keyboard still leaves its first click for the host to decide.
export function trackPointer(terminal: Terminal, post: (message: unknown) => void) {
  let needsFocus = true;
  let press: { button: number; x: number; y: number; forwarded: boolean } | undefined;
  window.addEventListener('blur', () => { needsFocus = true; press = undefined; });
  // Modifiers and shortcuts such as copying a selection never reach xterm's onKey.
  terminal.onKey(() => { needsFocus = false; });
  window.addEventListener('mousedown', event => {
    if (event.button === 2 || !(event.target instanceof Node) || !terminal.element?.contains(event.target)) return;
    // The host decides whether this gesture only focuses the pane, using the current team control at the press.
    const focusing = needsFocus || !document.hasFocus() || document.activeElement !== terminal.textarea;
    post({ type: 'pointer-down', focusing });
    if (focusing) {
      if (!document.hasFocus()) post({ type: 'focus-input' });
      needsFocus = false;
      terminal.focus();
    }
    press = { button: event.button, x: event.clientX, y: event.clientY, forwarded: false };
  }, true);

  // Send mouse data without delay. Only on release can a click be distinguished from a drag, even
  // when the program requested presses alone. A small hand tremor is still a click.
  const moved = (event: MouseEvent) => press && Math.hypot(event.clientX - press.x, event.clientY - press.y) >= 4;
  window.addEventListener('mousemove', event => {
    if (press && (!event.buttons || moved(event))) press = undefined;
  }, true);
  window.addEventListener('mouseup', event => {
    if (press?.button !== event.button) return;
    if (press.forwarded && !moved(event)) post({ type: 'program-click' });
    press = undefined;
  }, true);
  return {
    forwardedPress() { if (press) press.forwarded = true; }
  };
}

// The host answers what a program asks of the text and background color, as it reads the question (OutputWatch), so xterm's own
// answer is not sent: a page that loads late, or a hidden one whose timers are held back, answers when nobody waits for it any
// more, and the agent takes that for typed text. xterm still keeps the colors a program sets, to paint with them.
const COLOR_ANSWER = /^\x1b\]1[01];rgb:[\da-f]{4}\/[\da-f]{4}\/[\da-f]{4}\x1b\\$/;

/** Says when a program sets a text or background color of its own (OSC 10 and 11), and when it has taken both back (OSC 110 and 111). xterm acts on each as before. */
export function watchOwnColors(terminal: Terminal, changed: (own: boolean) => void): void {
  const own = [false, false];
  const set = (first: number) => (data: string): boolean => {
    // A 10 may go on with the background's part after its own; a question changes nothing.
    data.split(';').slice(0, 2 - first).forEach((part, index) => { if (part !== '?') own[first + index] = true; });
    changed(own.includes(true));
    return false;
  };
  const restore = (color: number) => (): boolean => { own[color] = false; changed(own.includes(true)); return false; };
  terminal.parser.registerOscHandler(10, set(0));
  terminal.parser.registerOscHandler(11, set(1));
  terminal.parser.registerOscHandler(110, restore(0));
  terminal.parser.registerOscHandler(111, restore(1));
}

/**
 * Text for a program's prompt that nobody has sent yet. A program that takes bracketed pastes keeps the line breaks of one, those at its end
 * too; any other would take each for an Enter, and a tab for a completion, so there the text goes in as one line of plain spaces.
 */
export function unsentText(text: string, bracketed: boolean): string {
  return bracketed ? text : text.trimEnd().replace(/\s*[\r\n]\s*/g, ' ').replace(/\t/g, ' ');
}

/** Whether a program's own screen is up that takes pastes whole. That is all it says: the screen may be empty yet, or a sign-in. */
export function hasOwnScreen(terminal: { modes: { bracketedPasteMode: boolean }; buffer: { active: { type: string } } }): boolean {
  return terminal.modes.bracketedPasteMode && terminal.buffer.active.type === 'alternate';
}

// Returns the way every paste and drop goes in, so the host is told that it was one.
export function connectInput(terminal: Terminal, post: (message: unknown) => void, pointer?: ReturnType<typeof trackPointer>): (text: string, dropped?: boolean) => void {
  // xterm 6.0.0 internals fire onUserInput synchronously just before onData for keys, composition, pastes and SGR mouse reports.
  // Its public onData loses that distinction (a modified F3 can look exactly like a cursor position reply).
  type InputSource = { _core: { coreService: { onUserInput(listener: () => void): void } } };
  let sourceKnown = false;
  let fromUser = false;
  let enter = false;
  let source: 'paste' | 'drop' | undefined;
  terminal.onKey(({ key, domEvent: event }) => {
    enter = key === '\r' && event.key === 'Enter' && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey;
  });
  terminal.onData(data => {
    // xterm emits reports synchronously during WebView2's DOM event, including arrows synthesized by a wheel.
    const event = globalThis.window?.event;
    if (event?.type === 'mousedown' && data.startsWith('\x1b[<')) pointer?.forwardedPress();
    // Include Alt+click's cursor keys. A wheel, a hover or a focus report is independent of the button.
    const button = event?.type === 'mousedown' || event?.type === 'mouseup' || (event?.type === 'mousemove' && (event as MouseEvent).buttons !== 0);
    // No key sends a focus report's bytes, so it is never the user's, even when the source hook is missing.
    const focusReport = data === '\x1b[I' || data === '\x1b[O';
    const message = { type: 'input', data, fromUser: !focusReport && (!sourceKnown || fromUser), enter: enter && data === '\r', wheel: event?.type === 'wheel', button, source, key: event?.type === 'keydown' || event?.type === 'keypress' };
    const answer = COLOR_ANSWER.test(data) && !(sourceKnown && fromUser);
    fromUser = enter = false;
    if (!answer) post(message);
  });
  // Legacy binary mouse reports never reach the program, so they cannot complete a forwarded click.
  try {
    (terminal as unknown as InputSource)._core.coreService.onUserInput(() => { fromUser = true; });
    sourceKnown = true;
  } catch {
    post({ type: 'renderer-warning', message: 'SicTerm cannot distinguish terminal replies from user input. All input but focus reports counts as user input.' });
  }
  return (text, dropped = false) => {
    source = dropped ? 'drop' : 'paste';
    // xterm hands the text to onData before this returns.
    try { terminal.paste(text); } finally { source = undefined; }
  };
}
