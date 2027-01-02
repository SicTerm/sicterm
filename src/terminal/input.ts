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

/**
 * What came of text to be put in a prompt as it is: handed to the program's input, or not, with the program showing no screen of its own or
 * taking no bracketed pastes. 'ready' is the answer to a probe: the text would go in.
 */
export type ExactInsert = 'inserted' | 'ready' | 'no-screen' | 'no-paste';
/** Text the host wants in the prompt as it is; as a probe it is only judged. */
export type InsertRequest = { text: string; onOwnScreen: boolean; onlyPaste: boolean; probe: boolean };

/**
 * Puts text in a program's prompt as it is, or not at all: where unsentText would make one line of it, this refuses. Without bracketed
 * pastes a line break is an Enter, and a tab a key of the program's own, so only text with neither goes in there. Never presses Enter.
 * With onOwnScreen the program must show its own screen, and with onlyPaste take bracketed pastes whatever the text.
 *
 * Judged only once xterm has parsed all it was given before: a write is only queued, so the modes read at once are those of before it, and
 * a terminal that has just been given all the output kept for it would be judged by none of it. The text goes in in the same step.
 */
export function insertWhenParsed(terminal: Pick<Terminal, 'write' | 'modes' | 'buffer'>, paste: (text: string) => void, { text, onOwnScreen, onlyPaste, probe }: InsertRequest, done: (outcome: ExactInsert) => void): void {
  terminal.write('', () => {
    if (onOwnScreen && !hasOwnScreen(terminal)) { done('no-screen'); return; }
    if (!terminal.modes.bracketedPasteMode && (onlyPaste || /[\t\r\n]/.test(text))) { done('no-paste'); return; }
    if (!probe) paste(text);
    done(probe ? 'ready' : 'inserted');
  });
}

/**
 * Whose selection the terminal shows: find's, on its match, or the user's. Told by who made it and not by where it is, since xterm moves a
 * selection with its text as old lines leave a full scrollback, and says nothing of it.
 */
export function trackFindSelection(terminal: Pick<Terminal, 'onSelectionChange' | 'hasSelection' | 'getSelection' | 'clearSelection'>) {
  let finds = false;
  terminal.onSelectionChange(() => { finds = false; });
  const holds = () => finds && terminal.hasSelection();
  /** The user's own selection; empty while find holds one on its match. */
  const picked = () => holds() ? '' : terminal.getSelection();
  return {
    holds,
    picked,
    /** What a copy key takes: the user's selection, which goes with it unless it is too large to be copied. Find's match is not copied, and stays. */
    copy(): string {
      const text = picked();
      if (text !== '' && copyFits(text)) terminal.clearSelection();
      return text;
    },
    /** A search has just run: what is selected now is its match. */
    found() { finds = terminal.hasSelection(); },
    /** Find lets go: its match is selected no more, and a selection of the user's stays. */
    release() { if (holds()) terminal.clearSelection(); finds = false; }
  };
}

/**
 * The selection as a right-click finds it, for the host: with the request, or, when it is longer than limit, kept here under a number
 * until the host has fetched it or the next right-click comes. The host never reads the selection of a later moment in its place.
 */
export function keepSnapshots(limit: number) {
  let number = 0;
  let kept: string | undefined;
  return {
    of(selection: string): { hasSelection: boolean; selection?: string; snapshot?: number } {
      number++;
      kept = undefined;
      if (selection === '') return { hasSelection: false };
      if (selection.length <= limit) return { hasSelection: true, selection };
      kept = selection;
      return { hasSelection: true, snapshot: number };
    },
    /** The one kept under this number, which is then let go; null when it has been, or a later right-click took its place. */
    take(snapshot: number): string | null {
      const text = snapshot === number ? kept : undefined;
      if (text !== undefined) kept = undefined;
      return text ?? null;
    }
  };
}

/** The most the host takes in one message, in characters of its JSON (ClipboardText.MessageLimit). WebView2 hands a message over as JSON.stringify writes it. */
export const MESSAGE_LIMIT = 1_048_576;

/** Whether the host takes the message this text goes in. JSON writes a character as six at most, so a short text need not be written out to be measured. */
const fits = (message: unknown, text: string): boolean =>
  text.length * 6 + 1024 <= MESSAGE_LIMIT || text.length <= MESSAGE_LIMIT && JSON.stringify(message).length <= MESSAGE_LIMIT;

/** Whether the host takes this text as a copy key's. */
export const copyFits = (text: string): boolean => fits({ type: 'shortcut', name: 'copy', text }, text);

/**
 * What the host is sent for a message: the message, or, when it is text the user pastes, drops or copies and the host would not take it, word of that
 * without the text. An insert's own answer (insert-result) tells of an insert.
 */
export function withinLimit(message: unknown): unknown {
  const { type, name, text, data, source, insert } = message as { type?: string; name?: string; text?: string; data?: string; source?: string; insert?: string };
  const copy = type === 'shortcut' && name === 'copy';
  const carried = copy || type === 'drop' ? text : type === 'input' && source !== undefined && insert === undefined ? data : undefined;
  return carried === undefined || fits(message, carried) ? message : { type: 'too-large', copy };
}

// Returns the way every paste and drop goes in, so the host is told that it was one.
export function connectInput(terminal: Terminal, post: (message: unknown) => void, pointer?: ReturnType<typeof trackPointer>): (text: string, dropped?: boolean, insert?: string) => void {
  // xterm 6.0.0 internals fire onUserInput synchronously just before onData for keys, composition, pastes and SGR mouse reports.
  // Its public onData loses that distinction (a modified F3 can look exactly like a cursor position reply).
  type InputSource = { _core: { coreService: { onUserInput(listener: () => void): void } } };
  let sourceKnown = false;
  let fromUser = false;
  let enter = false;
  let source: 'paste' | 'drop' | undefined;
  // The host's own insert (InsertExactAsync) goes by the id it gave, so what comes of its write is told of that insert.
  let insertId: string | undefined;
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
    const message = { type: 'input', data, fromUser: !focusReport && (!sourceKnown || fromUser), enter: enter && data === '\r', wheel: event?.type === 'wheel', button, source, key: event?.type === 'keydown' || event?.type === 'keypress', ...(insertId === undefined ? {} : { insert: insertId }) };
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
  return (text, dropped = false, insert) => {
    source = dropped ? 'drop' : 'paste';
    insertId = insert;
    // xterm hands the text to onData before this returns.
    try { terminal.paste(text); } finally { source = insertId = undefined; }
  };
}
