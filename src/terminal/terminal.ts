import { Terminal, type ITheme } from '@xterm/xterm';
import { FitAddon } from '@xterm/addon-fit';
import { SearchAddon, type ISearchOptions } from '@xterm/addon-search';
import { UnicodeGraphemesAddon } from '@xterm/addon-unicode-graphemes';
import { WebLinksAddon } from '@xterm/addon-web-links';
import { connectInput, hasOwnScreen, insertWhenParsed, type InsertRequest, keepSnapshots, trackFindSelection, trackPointer, unsentText, verificationKeyCode, watchOwnColors } from './input';
import { decodeBase64 } from './base64';
import { followOutput } from './follow';

type Bridge = {
  postMessage(message: unknown): void;
  postMessageWithAdditionalObjects(message: unknown, additionalObjects: ArrayLike<unknown>): void;
  addEventListener(type: 'message', listener: (event: MessageEvent) => void): void;
};
type Appearance = {
  theme?: Record<string, unknown>;
  fontFamily?: string;
  fontSize?: number;
  searchMatch?: string;
  minimumContrast?: number;
  searchActive?: string;
  accent?: string;
  cursorStyle?: string;
  cursorBlink?: boolean;
  scrollback?: number;
  copyOnSelect?: boolean;
  programOpensLinks?: boolean;
  backgroundOpacity?: number;
};
type Options = { cursorStyle: string; cursorInactiveStyle: string; cursorBlink: boolean; scrollback: number; copyOnSelect: boolean };
type CursorStyle = 'bar' | 'block' | 'underline';
type CursorCheck = { focused: boolean; classes: string; animation: string; reducedMotion: boolean };
type DropCheck = { accepted: boolean; outlined: boolean; outline: string; cleared: boolean };
type FindOptions = { backward?: boolean; incremental?: boolean };
type KeyModifiers = { ctrlKey?: boolean; shiftKey?: boolean; altKey?: boolean; code?: string };
type Neighbors = { left: boolean; right: boolean; up: boolean; down: boolean };
declare global {
  interface Window {
    chrome?: { webview?: Bridge };
    sic: {
      input(data: string): void;
      paste(text: string, dropped?: boolean): void;
      insert(text: string, onOwnScreen?: boolean): boolean;
      selection(): string;
      picked(): { selection: string; programCopied: boolean };
      menuSelection(snapshot: number): string | null;
      columnOf(text: string): number;
      rowOf(text: string): number;
      windowsPty(): { backend?: string; buildNumber?: number };
      clearSelection(): void;
      clear(): void;
      screenText(): string;
      dimensions(): { columns: number; rows: number };
      viewport(): { top: number; base: number; rows: number; selectionRow: number; following: boolean; scrollbarSynced: boolean };
      viewportReachable(): boolean;
      focus(): void;
      find(query: string, options?: FindOptions): boolean;
      clearFind(): void;
      alternateScreen(): boolean;
      lineCacheReachable(): boolean;
      setAppearance(settings: Appearance): void;
      appearance(): { background: string; foreground: string };
      backgroundAlphas(): { wanted: number; page: number; pageColor: string; layers: number };
      lineHeight(): number;
      font(): { family: string; loaded: boolean; cellWidth: number };
      pointer(action: 'click' | 'drag' | 'wheel'): void;
      key(name: string, modifiers?: KeyModifiers): boolean;
      neighbors(): Neighbors;
      drop(text: string): DropCheck;
      outlineDrop(on: boolean): void;
      options(): Options;
      cursor(): CursorCheck;
      render(data: string): void;
      selectAndRelease(text: string, keep?: boolean): string;
      programCopied(): boolean;
      forgetGesture(): void;
      pasteEvent(text: string): boolean;
    };
  }
}

const bridge = window.chrome?.webview;
const post = (message: unknown): void => { bridge?.postMessage(message); };
window.addEventListener('error', event => post({ type: 'renderer-error', message: event.message }));
window.addEventListener('unhandledrejection', event => post({ type: 'renderer-error', message: String(event.reason) }));

const HEX = /^#[0-9a-f]{6}([0-9a-f]{2})?$/i;
const query = new URLSearchParams(location.search);
const initialBackground = HEX.test('#' + (query.get('bg') ?? '')) ? '#' + query.get('bg') : '#141414';
const initialForeground = HEX.test('#' + (query.get('fg') ?? '')) ? '#' + query.get('fg') : '#cccccc';
// The font and size from Settings, in the address, so the terminal is built in them and the grid it reports ready with is the
// pane's own; sent only afterwards, as they used to be, a font other than the page's made every start resize the pseudoconsole.
const requestedFont = query.get('font') ?? '';
const initialFontFamily = requestedFont.length > 0 && requestedFont.length <= 128 ? requestedFont : '"Cascadia Mono", "Cascadia Code", Consolas, monospace';
const requestedSize = Number(query.get('size'));
const initialFontSize = Number.isInteger(requestedSize) && requestedSize >= 8 && requestedSize <= 48 ? requestedSize : 14;
// A light terminal's address names the contrast its text is brought to (TerminalView.Contrast); a dark one's does not, and its
// colors are drawn as they come. The body's class is for what terminal.css has to put right in xterm's contrast.
const contrastOf = (value: unknown): number | null => typeof value === 'number' && value > 1 && value <= 21 ? value : null;
const initialContrast = contrastOf(Number(query.get('contrast')));
const setContrast = (contrast: number): void => {
  document.body.classList.add('light');
  document.body.classList.toggle('high-contrast', contrast >= 7);
};
if (initialContrast) setContrast(initialContrast);
// xterm rules off the strip beside its scrollbar (the overview ruler, where find marks its matches) with a line in the
// foreground color at full strength, the brightest line in the pane and brighter still over a see-through background.
// It is drawn faint instead, as the window's own hairlines are.
const ruled = (colors: ITheme): ITheme =>
  typeof colors.foreground === 'string' && HEX.test(colors.foreground) ? { ...colors, overviewRulerBorder: colors.foreground.slice(0, 7) + '24' } : colors;
let theme: ITheme = ruled({ background: initialBackground, foreground: initialForeground, cursor: initialForeground });
let themeSent = '';
let searchMatch = '#264f78';
let copyOnSelect = false;
let searchActive = '#4cc2ff';
const firstFamily = (family: string): string => '"' + (family.split(',')[0] ?? '').trim().replace(/["']/g, '') + '"';

// Settings → Terminal opacity (docs/decisions/window-transparency.md): the background's alpha, 0.2 to 1, from the address
// for the first paint and with every appearance after. Only the background takes it; the text, the cursor, the selection and
// cells a program colors stay solid. The host leaves the browser's own backing clear while it is below 1 (TerminalView).
const MIN_ALPHA = 0.2;
const requestedAlpha = Number(query.get('opacity'));
let backgroundAlpha = requestedAlpha >= MIN_ALPHA && requestedAlpha <= 1 ? requestedAlpha : 1;
let backgroundColor = initialBackground;

/** A CSS color's red, green, blue and alpha, from #rrggbb, rgb() or rgba() as the browser writes them; null for anything else. */
const channels = (color: string): [number, number, number, number] | null => {
  const hex = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(color);
  if (hex) return [parseInt(hex[1]!, 16), parseInt(hex[2]!, 16), parseInt(hex[3]!, 16), 1];
  const rgb = /^rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:\s*[,/]\s*([\d.]+))?\s*\)$/i.exec(color);
  return rgb ? [Number(rgb[1]), Number(rgb[2]), Number(rgb[3]), rgb[4] === undefined ? 1 : Number(rgb[4])] : null;
};

/** The color at the background's alpha. At 1 a hex comes back as it was, so a solid terminal paints exactly as it always has. */
const atBackgroundAlpha = (color: string): string => {
  if (backgroundAlpha >= 1 && HEX.test(color) && color.length === 7) return color;
  const parts = channels(color);
  if (!parts) return color;
  const [red, green, blue] = parts;
  return backgroundAlpha >= 1 ? `rgb(${red}, ${green}, ${blue})` : `rgba(${red}, ${green}, ${blue}, ${backgroundAlpha})`;
};

/** The alpha a painted color has, 1 when it has none or cannot be read. */
const alphaOf = (color: string): number => channels(color)?.[3] ?? 1;

// The color xterm last painted its screen in, the theme's or a program's (OSC 11), taken from the screen while see-through.
let screenColor: string | null = null;
const seeThrough = (): boolean => backgroundAlpha < 1;

/**
 * Solid, the page, the body and xterm's viewport are each painted in the theme's color, as they always were, and xterm paints
 * its screen over them. See-through, layers at the same alpha would add up (four at 70 % come to 99 %), so only the page is
 * painted, in the screen's color at the alpha, and the rest are clear: one layer, the padding and the screen alike.
 */
const paintBackground = (opaque: string): void => {
  backgroundColor = opaque;
  const solid = !seeThrough();
  const shown = solid ? opaque : atBackgroundAlpha(screenColor ?? opaque);
  document.documentElement.style.backgroundColor = shown;
  document.documentElement.style.setProperty('--terminal-background', solid ? opaque : 'transparent');
  // Letters drawn in the background's color (terminal.css, inverse text in a light terminal) keep it solid.
  document.documentElement.style.setProperty('--terminal-inverse-ink', opaque);
  document.body.style.backgroundColor = solid ? opaque : 'transparent';
};
paintBackground(initialBackground);

// A pane without keyboard focus draws the inactive style, which xterm leaves as a hollow box whatever the chosen cursor, so a
// cursor changed in Settings (where the focus is) would not show until the pane was clicked. The inactive cursor keeps the
// chosen shape instead, never blinking; a block stays hollow, the usual sign of a terminal that is not taking keys.
const inactiveCursor = (style: CursorStyle): 'outline' | CursorStyle => style === 'block' ? 'outline' : style;

// The chosen font's faces, as setFont loads them, before the terminal measures its cells: a face of the page's own
// (terminal.css) loads only when asked for, and one Windows has resolves at once.
try {
  const face = `${initialFontSize}px ${firstFamily(initialFontFamily)}`;
  await Promise.all([document.fonts.load(face), document.fonts.load('bold ' + face)]);
} catch { /* The fallback measures the cells, as a font that fails to load from Settings leaves it. */ }

// Ctrl+click opens a web link in the PC's browser, through the host. A link a program writes as a hyperlink (OSC 8, as Claude
// Code writes its URLs) takes the same path as one found in the text: left to xterm, a hyperlink asks in a browser dialog
// and then opens a window, which the host refuses, so nothing opened.
// Claude Code, in its fullscreen mode, takes the mouse and opens a link itself on the same gesture, so opening it here too
// opened it twice (Chris, December 4, 2026). Where the host says the program does that and the program has the mouse, the
// click is left to it, as Windows Terminal leaves it. With Shift the click is the terminal's alone (xterm reports none to
// the program then), so Ctrl+Shift+click still opens the link from here.
// Only for a hyperlink, the kind seen to open twice: an address the terminal finds in the text is opened from here as ever,
// since a link opened twice is a smaller fault than one that neither side opens.
let programOpensLinks = false;
// No address longer than a browser takes whole (MAX_LINK, the same on the host): one cut short on its way could open
// another site than the strip showed.
const MAX_LINK = 2048;
const openLink = (event: MouseEvent, uri: string): void => {
  if (event.ctrlKey && uri.length <= MAX_LINK && /^https?:\/\//i.test(uri)) post({ type: 'link', uri });
};
const openHyperlink = (event: MouseEvent, uri: string): void => {
  if (programOpensLinks && terminal.modes.mouseTrackingMode !== 'none' && !event.shiftKey) return;
  openLink(event, uri);
};

// A hyperlink's text need not be its address: a program, or a file it prints, can show one address and open another. The
// address is shown while the pointer is on the link, in a strip at the foot of the terminal, or at its head when the link is
// near the foot, as a browser shows a link's address. xterm's own question, which also showed it, went with the fix above.
const linkAddress = document.createElement('div');
linkAddress.id = 'link-address';
document.body.appendChild(linkAddress);
// The site comes first and by itself, as the browser will read it (after any name and password, and in its ASCII form), and
// is never cut short by the address after it (terminal.css): a long address or one dressed up to look like another site's
// cannot push it out of the strip. A site too long to show whole keeps its end, where the name that owns it is.
const showLinkAddress = (event: MouseEvent, uri: string): void => {
  let site = '';
  try { site = new URL(uri).host; } catch { /* Not an address a browser reads: shown as written. */ }
  const address = document.createElement('span');
  address.textContent = uri.length > 300 ? uri.slice(0, 300) + '…' : uri;
  if (site) {
    const host = document.createElement('strong');
    host.textContent = site.length > 60 ? '…' + site.slice(-60) : site;
    linkAddress.replaceChildren(host, address);
  } else linkAddress.replaceChildren(address);
  linkAddress.classList.toggle('top', event.clientY > window.innerHeight * 0.7);
  linkAddress.classList.add('shown');
};
// xterm says the pointer has left a link only on a move or a redraw there, so the strip also goes when the page stops
// showing (another tab). Not when the keyboard goes elsewhere or the terminal scrolls: the pointer may still be on the
// link, and xterm says so only as it comes onto one, so the strip would not come back.
const hideLinkAddress = (): void => linkAddress.classList.remove('shown');
document.addEventListener('visibilitychange', hideLinkAddress);
// Whether Chromium has hidden the page (a tab not showing, the window minimized): the host never holds a hidden page's output
// for acknowledgements, which a hidden page's throttled timers would make late.
document.addEventListener('visibilitychange', () => post({ type: 'visibility', hidden: document.hidden }));

const terminal = new Terminal({
  linkHandler: { activate: openHyperlink, hover: showLinkAddress, leave: hideLinkAddress },
  cursorBlink: true,
  cursorStyle: 'bar',
  cursorInactiveStyle: inactiveCursor('bar'),
  fontFamily: initialFontFamily,
  fontSize: initialFontSize,
  lineHeight: 1,
  scrollback: 10000,
  allowProposedApi: true, // the search addon highlights matches through registerDecoration, still a proposed API in xterm 6
  overviewRuler: { width: 10 },
  theme,
  ...(initialContrast ? { minimumContrastRatio: initialContrast } : {})
});
// Whether Settings has the cursor blink on, for the reduced-motion rule in terminal.css: a blink a program asks for itself
// (DECSCUSR) is let through only when Settings allows one. The host sends the setting with the first appearance.
document.body.classList.add('cursor-blink');
const fit = new FitAddon();
const search = new SearchAddon();
terminal.loadAddon(fit);
terminal.loadAddon(search);
// Character widths as the console and the agents count them: an emoji such as 🔌 or 📖 takes two columns, and so does a symbol
// followed by VS16 (⚠️). xterm's own table is Unicode 6, which gives every emoji one column, so each row holding one was a
// column short of what ConPTY's console host and the program had written, and a later repaint of part of that row landed a
// column off (October 6, 2026: a tool list overwritten with letters out of place). See docs/decisions/terminal-text-width.md.
terminal.loadAddon(new UnicodeGraphemesAddon());
// An address found in the text shows in the same strip as a hyperlink's, so every link reads the same way under the pointer.
terminal.loadAddon(new WebLinksAddon(openLink, { hover: showLinkAddress, leave: hideLinkAddress }));
terminal.open(document.getElementById('terminal')!);

// xterm paints the default background itself, on its scrolling element, in the theme's color or the one a program sets with
// OSC 11, always solid. See-through, each color it paints there is taken for the page (paintBackground) and
// the screen is left clear; solid again, the screen gets back the last color xterm gave it.
const screenElement = terminal.element?.querySelector<HTMLElement>('.xterm-scrollable-element') ?? null;
const matchScreen = (): void => {
  if (!screenElement) return;
  const painted = screenElement.style.backgroundColor;
  if (seeThrough()) {
    if (!painted || painted === 'transparent' || !channels(painted)) return;
    screenColor = painted;
    screenElement.style.backgroundColor = 'transparent';
    paintBackground(backgroundColor);
  } else if (painted === 'transparent') {
    screenElement.style.backgroundColor = screenColor ?? backgroundColor;
  }
};
if (screenElement) new MutationObserver(matchScreen).observe(screenElement, { attributes: true, attributeFilter: ['style'] });
matchScreen();
// What terminal.css puts right in a light terminal goes by the theme's own colors.
if (initialContrast) watchOwnColors(terminal, own => document.body.classList.toggle('own-colors', own));
const pointer = trackPointer(terminal, post);
const pasteText = connectInput(terminal, post, pointer);
terminal.onResize(({ cols, rows }) => post({ type: 'resize', columns: cols, rows }));
// The bell and the title are read by the host from the output before it gets here (TerminalOscScanner), so a hidden tab's
// are not late; the page reports neither.
search.onDidChangeResults(({ resultIndex, resultCount }) => post({ type: 'search-results', index: resultIndex, count: resultCount }));

// Output tells the host the agent may be working (docs/decisions/agent-presence.md); throttled so a burst posts once. Output
// inside the throttle window posts once when it ends, so a burst just after a post is not lost: the redraw that answers a focus
// report posts at once, and the host takes it for an echo, not work; the work that follows within the window must still reach it.
// Each post says how long ago the latest output was, so the host dates the output and not the post.
let lastActivity = 0;
let lastOutput = 0;
let trailingActivity: number | undefined;
const postActivity = (): void => {
  lastActivity = performance.now();
  post({ type: 'activity', age: Math.round(lastActivity - lastOutput) });
};
const noteActivity = (): void => {
  lastOutput = performance.now();
  const since = lastOutput - lastActivity;
  if (since >= 750) { postActivity(); return; }
  trailingActivity ??= window.setTimeout(() => { trailingActivity = undefined; postActivity(); }, 750 - since);
};

// Which sides of this pane another pane of its tab lies on, sent by the host whenever the tab's tree changes. Alt+Arrow toward one
// of them moves the focus there, and Alt+Arrow means nothing else: the tab strip is never a side. Toward the tab's edges, or in a
// tab of one pane, the key reaches the terminal, as Windows Terminal passes it on, so an agent's own Alt+Arrow keys (word moves in
// Codex, its prompt stack, OpenCode's tab keys) still work wherever no pane lies that way.
let neighbors: Neighbors = { left: false, right: false, up: false, down: false };
const sides = new Map<string, keyof Neighbors>([['ArrowLeft', 'left'], ['ArrowRight', 'right'], ['ArrowUp', 'up'], ['ArrowDown', 'down']]);

// Application chords. Plain Ctrl+T/W/K reach the agents' own interfaces; Ctrl+Tab and Ctrl+digits
// have no terminal meaning, so they are safe to take. Ctrl+C copies only when text is selected.
// The function keys, as requested, even where a program has its own use for them: F1 shows the keyboard reference
// (PSReadLine's ShowCommandHelp gives way), F2 renames the pane of a split tab or the tab of one pane (PSReadLine's
// SwitchPredictionView and Codex's warnings give way), Ctrl+F2 renames the tab, F3 finds in the pane (Shift+F3 back), Ctrl+F4
// closes the pane as Ctrl+Shift+W does (Ctrl+Shift+F4 pins the tab and closes it), F5 resumes all tabs (Ctrl+F5 this workspace's alone), F6 consolidates them and
// F11 fills the display. With any other modifier they still reach the terminal.
const shortcutFor = (event: KeyboardEvent): string | null => {
  const { ctrlKey: ctrl, shiftKey: shift, altKey: alt, key, code } = event;
  const upper = key.length === 1 ? key.toUpperCase() : key;
  if (!shift && !alt && !ctrl) {
    if (key === 'F1') return 'help';
    if (key === 'F2') return 'rename';
    if (key === 'F3') return 'find-next';
    if (key === 'F5') return 'resume-all';
    if (key === 'F6') return 'consolidate';
    if (key === 'F11') return 'full-screen';
  }
  if (key === 'F3' && shift && !ctrl && !alt) return 'find-previous';
  if (key === 'F2' && ctrl && !shift && !alt) return 'rename-tab';
  if (key === 'F4' && ctrl && !alt) return shift ? 'pin-close-tab' : 'close-pane';
  if (key === 'F5' && ctrl && !shift && !alt) return 'resume-workspace';
  if (ctrl && !alt && key === 'Tab') return shift ? 'previous-tab' : 'next-tab';
  if (ctrl && shift && !alt) {
    switch (upper) {
      case 'T': return 'new-tab';
      case 'W': return 'close-pane';
      case 'D': return 'duplicate-tab';
      case 'R': return 'resume-all';
      case 'F': return 'find';
      case 'E': return 'open-folder';
      case 'S': return 'toggle-panel';
      case 'A': return 'workspace-list';
      case 'Z': return 'zoom';
      case 'M': return 'tab-menu';
      case 'J': return 'next-wanted';
      case 'C': return 'copy';
      case 'V': return 'paste';
      case 'K': return 'search';
    }
  }
  if (ctrl && !shift && !alt) {
    if (/^[1-9]$/.test(key)) return 'tab-' + key;
    // Not the selection find holds on its match: with a find open Ctrl+C would copy the word looked for and never interrupt.
    if (upper === 'C' && terminal.hasSelection() && !findSelection.holds()) return 'copy';
    // Ctrl+V pastes as Ctrl+Shift+V does, as in Windows Terminal. The host sends ^V on to the program when the clipboard has
    // no text or files (an image only), so an agent that reads the clipboard itself on Ctrl+V still gets the key.
    if (upper === 'V') return 'paste-or-key';
  }
  // Shift+Insert pastes too, as in Windows Terminal, through the host like the rest; left to the browser, it reached xterm's own
  // paste, which sends the clipboard on unfiltered.
  if (shift && !ctrl && !alt && key === 'Insert') return 'paste';
  // Alt+1…9 as well, the modifier the pane keys use; PSReadLine's and prompt_toolkit's Alt+digit repeat counts give way. The
  // digit row only (event.code), so Alt with the numeric keypad still types Windows' Alt codes.
  if (alt && !ctrl && !shift && /^Digit[1-9]$/.test(code)) return 'tab-' + code.slice(5);
  // Ctrl+Alt+1…9 picks a workspace, Ctrl+Alt+Left and Right step through them, and with Shift the tab goes along. On a layout
  // where Ctrl+Alt is AltGr the digit row types nothing anyway; a program's own Ctrl+Alt+Arrow gives way.
  if (ctrl && alt && !shift && /^Digit[1-9]$/.test(code)) return 'workspace-' + code.slice(5);
  if (ctrl && alt && (key === 'ArrowLeft' || key === 'ArrowRight')) return (shift ? 'move-tab-' : '') + (key === 'ArrowRight' ? 'next-workspace' : 'previous-workspace');
  // Windows Terminal's pair: Plus splits into columns (a new pane to the right), Minus into rows (below).
  if (alt && shift && !ctrl && (key === '+' || key === '=')) return 'split';
  if (alt && shift && !ctrl && (key === '-' || key === '_')) return 'split-down';
  // Windows Terminal's pane keys, taken only toward a pane.
  const side = sides.get(key);
  if (alt && !shift && !ctrl && side !== undefined && neighbors[side]) return 'focus-' + side;
  return null;
};
// xterm cancels keydown even when it sends the key to the program. Verification asks which chords SicTerm took.
const shortcutsTaken = new WeakSet<KeyboardEvent>();
terminal.attachCustomKeyEventHandler(event => {
  if (event.type !== 'keydown') return true;
  const name = shortcutFor(event);
  if (name === null) return true;
  if (!event.isTrusted) shortcutsTaken.add(event);
  event.preventDefault();
  if (name === 'copy') {
    post({ type: 'shortcut', name, text: findSelection.copy() });
  } else {
    post({ type: 'shortcut', name });
  }
  return false;
});

// Ctrl+wheel steps the font size and Ctrl+Shift+wheel the terminal opacity, as Windows Terminal has them; the host applies
// either to every terminal and saves it. Taken on the window ahead of xterm, so neither scrolls nor reaches a program that
// reads the mouse. A touchpad's small deltas add up to a step; a mouse notch is one (Chromium turns Shift+wheel sideways).
let wheelSum = 0;
window.addEventListener('wheel', event => {
  if (!event.ctrlKey || event.altKey) { wheelSum = 0; return; }
  event.preventDefault();
  event.stopPropagation();
  const delta = event.deltaY !== 0 ? event.deltaY : event.deltaX;
  if (delta === 0) return;
  if (Math.sign(delta) !== Math.sign(wheelSum)) wheelSum = 0;
  wheelSum += delta;
  if (Math.abs(wheelSum) < 50) return;
  const up = wheelSum < 0;
  wheelSum = 0;
  post({ type: 'shortcut', name: (event.shiftKey ? 'opacity-' : 'font-') + (up ? 'up' : 'down') });
}, { capture: true, passive: false });

// When the user last pressed a key or a mouse button in this pane, or dragged with one held: a program's copy that follows such
// an action within moments was asked for, and an agent says "copied" itself. Captured on the window, ahead of xterm.
let lastGesture = -Infinity;
const noteGesture = (): void => { lastGesture = performance.now(); };
for (const type of ['keydown', 'mousedown', 'mouseup'] as const) window.addEventListener(type, noteGesture, true);
window.addEventListener('mousemove', event => { if (event.buttons !== 0) noteGesture(); }, true);

// A program's own copy (OSC 52, "ESC ] 52 ; <targets> ; <base64> BEL"): Claude Code and Codex select with the mouse
// themselves while mouse reporting is on, and put the text on the clipboard this way, as Windows Terminal lets them. Writes
// only: a read ("?") is never answered, so nothing on the clipboard reaches the program. Windows has one clipboard, so the
// targets are ignored. Anything a pane prints can send one, so the host is told how long after the user's last action in the
// pane it came (none: null), and tells of a copy nobody asked for (docs/decisions/clipboard.md). A copy the host could not take
// in one message (it takes 1 MB) is refused and reported. programCopied says whether the program has copied since the last
// press of the left button, so the menu's Copy offers that text only for the selection just made.
const PROGRAM_COPY_LIMIT = 1_000_000;
let programCopied = false;
terminal.parser.registerOscHandler(52, data => {
  const separator = data.indexOf(';');
  const payload = data.slice(separator + 1);
  if (separator < 0 || payload === '?') return true;
  // Whatever comes of this one, an earlier copy is not the program's last any more.
  programCopied = false;
  if (payload === '') return true;
  if (payload.length > PROGRAM_COPY_LIMIT * 2) { post({ type: 'program-copy-refused', length: Math.floor(payload.length * 3 / 4) }); return true; }
  let text: string;
  try { text = new TextDecoder('utf-8', { fatal: true }).decode(decodeBase64(payload)); }
  catch { return true; }
  if (text === '') return true;
  if (JSON.stringify(text).length > PROGRAM_COPY_LIMIT) { post({ type: 'program-copy-refused', length: text.length }); return true; }
  programCopied = true;
  const since = performance.now() - lastGesture;
  post({ type: 'program-copy', text, sinceGesture: Number.isFinite(since) ? Math.round(since) : null });
  return true;
});
window.addEventListener('mousedown', event => { if (event.button === 0) programCopied = false; }, true);

// A program's own state (OSC 7501, the Program Status Protocol: "ESC ] 7501 ; key=value:key=value ST"), which Claude Code,
// Codex and OpenCode report, working, blocked, done, idle or error, in place of the titles and the output the host otherwise
// judges them by (docs/decisions/program-status.md). The host reads the reports, and answers a program's query ("?"), from the
// output before it reaches the page (TerminalOscScanner), so a hidden tab's are neither late nor lost; here they are only taken
// so nothing of them is drawn.
terminal.parser.registerOscHandler(7501, () => true);

// Every paste goes through the host, which takes control characters out as Windows Terminal does and, in a PowerShell pane,
// asks before sending several lines (docs/decisions/clipboard.md). A paste the browser makes itself would reach xterm, which
// sends the clipboard on as it is, so it stops here and the host pastes the clipboard instead, as for Ctrl+V.
window.addEventListener('paste', event => {
  event.preventDefault();
  event.stopPropagation();
  post({ type: 'shortcut', name: 'paste' });
}, true);

// The selection as the right-click found it goes with the request, since a program at work may draw over it while the menu is open.
// A longer one is kept as it was for the host to fetch (window.sic.menuSelection): escaped, it could pass what the host takes in one message.
const snapshots = keepSnapshots(128 * 1024);

// The host draws the context menu in XAML; coordinates are CSS pixels, which match the control's DIPs.
document.addEventListener('contextmenu', event => {
  event.preventDefault();
  // With mouse reporting on (Claude Code, OpenCode, Codex), a plain drag goes to the program, which selects in its own way:
  // Copy takes the text the program copied for that selection, or a terminal selection made with Shift+drag, and the menu
  // says so when there is neither.
  post({ type: 'contextmenu', x: event.clientX, y: event.clientY, ...snapshots.of(findSelection.picked()),
    mouseReporting: terminal.modes.mouseTrackingMode !== 'none', programCopied });
});
// Right-click opens that menu and nothing else. A program that turns on mouse reporting would also get the right button from
// xterm, and Claude Code pastes on its release, so the press and release stop here, before xterm sees them. The contextmenu
// event is separate and still fires.
for (const type of ['mousedown', 'mouseup'] as const) {
  window.addEventListener(type, event => { if (event.button === 2) event.stopPropagation(); }, true);
}

// Copy on select: once, when the mouse button is released over a selection, never on each step of the drag. A double- or
// triple-click selects on mousedown, so its release copies the word or line too. The selection stays, as Windows Terminal leaves
// it. The last text sent is kept for the verification hook.
let lastCopied = '';
document.addEventListener('mouseup', event => {
  if (event.button !== 0 || !copyOnSelect || !terminal.hasSelection() || findSelection.holds()) return;
  const text = terminal.getSelection();
  if (!text) return;
  lastCopied = text;
  post({ type: 'shortcut', name: 'copy', text });
});

// Files and folders dragged from Explorer, or text: an accent outline while the drag is over the terminal, and on drop the
// host pastes the paths quoted for PowerShell, never with Enter. A real drag from Explorer did not reach these listeners
// (October 4, 2026: a not-allowed cursor and no outline), as WebView2 under WinUI's visual hosting expects the host to forward
// it; TerminalView takes such a drop itself and lights the outline through window.sic. Only the host can read a dropped File's full path, so the File
// objects themselves go across. dragenter and dragleave fire for every child element crossed; the depth says whether the drag
// is still somewhere inside.
const droppable = (event: DragEvent): boolean => {
  const types = event.dataTransfer?.types ?? [];
  return types.includes('Files') || types.includes('text/plain');
};
let dragDepth = 0;
const outlineDrop = (on: boolean): void => { document.body.classList.toggle('drop-target', on); };
document.addEventListener('dragenter', event => {
  if (!droppable(event)) return;
  dragDepth++;
  outlineDrop(true);
});
document.addEventListener('dragleave', event => {
  if (!droppable(event) || --dragDepth > 0) return;
  dragDepth = 0;
  outlineDrop(false);
});
document.addEventListener('dragover', event => {
  event.preventDefault();
  if (event.dataTransfer) event.dataTransfer.dropEffect = droppable(event) ? 'copy' : 'none';
});
document.addEventListener('drop', event => {
  event.preventDefault();
  dragDepth = 0;
  outlineDrop(false);
  const transfer = event.dataTransfer;
  if (!transfer) return;
  if (transfer.files.length > 0) {
    bridge?.postMessageWithAdditionalObjects({ type: 'drop' }, transfer.files);
    return;
  }
  const text = transfer.getData('text/plain');
  if (text) post({ type: 'drop', text });
});

const isHex = (value: unknown): value is string => typeof value === 'string' && HEX.test(value);
const decorations = (): ISearchOptions['decorations'] => ({
  matchBackground: searchMatch, matchOverviewRuler: searchMatch,
  activeMatchBackground: searchActive, activeMatchColorOverviewRuler: searchActive
});

// The find bar on the alternate screen, where a full-screen program (Claude Code, Codex, OpenCode) draws every row itself
// and scrolls by drawing them again: the terminal keeps no scrollback there, only the screen shown. The addon marks the matches
// once and marks them again only after 200 ms without output, which a program that redraws all the time never gives it, so the
// marks stayed where the words had been (Chris, December 2, 2026, in Claude Code). Here they are marked again at most every
// 200 ms while it draws, and before each step, so a step goes on from the match on screen. The host is told which screen
// shows, and the find bar says that only the screen shown is searched.
let activeFind: string | undefined;
// The search selects the match it is on, and xterm paints a selection over a mark: the match in hand was drawn in the
// selection's color, the unfocused one while the keyboard is in the find bar, fainter than the marks round it (Chris,
// December 4, 2026). While a find is open the selection takes the find's own color, with ink that reads on it, through
// the style sheet (terminal.css, body.finding). Not through the theme: setting it puts back every color a program has
// set for itself (OSC 4, 10, 11), and the program does not send them again.
const paintFind = (): void => {
  const open = activeFind !== undefined;
  document.body.classList.toggle('finding', open);
  if (!open) return;
  const [red, green, blue] = channels(searchActive) ?? [0, 0, 0, 1];
  document.documentElement.style.setProperty('--find-active', searchActive);
  document.documentElement.style.setProperty('--find-ink', (0.299 * red + 0.587 * green + 0.114 * blue) > 150 ? '#000000' : '#ffffff');
};
const onAlternate = (): boolean => terminal.buffer.active.type === 'alternate';
// The search keeps its place in the terminal's selection, and xterm clears the selection at any input to the program, a mouse
// report included: under a program that takes the mouse (Claude Code), the pointer moving over the pane lost the
// place, and the next marking began again from the foot of the screen, on the last match (Chris, December 4, 2026: F3
// reached a match and at once went to the last one). The place is noted after each search and put back, where the
// selection has gone, just before the next one. Not between searches: a selection that came back by itself kept Ctrl+C
// copying where it should interrupt, could not be put away with a click, and stayed on text that no longer matched.
let findPlace: { column: number; row: number; length: number } | undefined;
/** Whether the selection is the one find holds on its match, which is no selection of the user's to copy. */
const findSelection = trackFindSelection(terminal);
// A press begins a selection of the user's own, find's going as any does: one of just the match (a double-click on it) is no change that xterm tells of.
window.addEventListener('mousedown', event => {
  if (event.button === 0 && event.target instanceof Node && terminal.element?.contains(event.target)) findSelection.release();
}, true);
const noteFindPlace = (): void => {
  findSelection.found();
  const selected = activeFind === undefined ? undefined : terminal.getSelectionPosition();
  findPlace = selected && { column: selected.start.x, row: selected.start.y, length: (selected.end.y - selected.start.y) * terminal.cols + selected.end.x - selected.start.x };
};
const holdFindPlace = (): void => {
  if (activeFind === undefined || findPaused) return;
  if (findPlace && findPlace.length > 0 && !terminal.hasSelection()) terminal.select(findPlace.column, findPlace.row, findPlace.length);
};
// Every search goes through the addon's findNext and findPrevious: those made here, and the addon's own, which marks the
// matches again 200 ms after a write from the selection too. Both are wrapped, so each takes the place before it looks and
// leaves the place it found, or none.
type Finder = (...parameters: unknown[]) => boolean;
const finders = search as unknown as { findNext: Finder; findPrevious: Finder };
for (const name of ['findNext', 'findPrevious'] as const) {
  const find = finders[name].bind(search);
  finders[name] = (...parameters) => {
    holdFindPlace();
    const found = find(...parameters);
    noteFindPlace();
    return found;
  };
}
// A new size moves the text: the place is no longer where it was. The selection is still find's, and no pick of the user's, until the
// search the addon makes 200 ms later goes on from it.
terminal.onResize(() => { findPlace = undefined; });

// A pane following its agent's output stays at the bottom through a resize and the redraw after it, and one scrolled up to read
// keeps its place (follow.ts).
const follow = followOutput(terminal);
if (!follow.viewportReachable()) post({ type: 'renderer-warning', message: 'SicTerm cannot reach xterm\'s scrollbar. A pane may stop following its output after a resize.' });
const findOptions = (incremental: boolean): ISearchOptions => ({ caseSensitive: false, regex: false, incremental, decorations: decorations() });
// Cleared, the remembered term goes with the marks, so the search keeps the match under the selection where it still stands (as
// the addon's own refresh does) and marks every match afresh. No scrollback, so nothing scrolls.
const remark = (): void => {
  if (activeFind === undefined || findPaused) return;
  search.clearDecorations();
  search.findPrevious(activeFind, findOptions(true));
};
let lastRemark = 0;
let pendingRemark: number | undefined;
// The addon keeps each line's text for 15 s and drops it only on a line feed, a resize, or a write that leaves the cursor somewhere
// else. A full-screen program redraws and puts the cursor back where it was, so a search after its redraw found the words where
// they had been, and marked text that was no longer there (Chris, December 2, 2026: F3 after a scroll in Claude Code). While a
// search is open the cache is dropped after every write. The addon has no public way to drop it, so it is reached by name;
// lineCacheReachable lets the smoke fail if a new addon renames it.
type LineCacheHolder = { _lineCache?: { value?: { _destroyLinesCache?: () => void } } };
const lineCache = (): { _destroyLinesCache?: () => void } | undefined => (search as unknown as LineCacheHolder)._lineCache?.value;
terminal.onWriteParsed(() => { if (activeFind !== undefined) lineCache()?._destroyLinesCache?.(); });
terminal.onWriteParsed(() => {
  if (activeFind === undefined || !onAlternate() || pendingRemark !== undefined) return;
  pendingRemark = window.setTimeout(() => {
    pendingRemark = undefined;
    lastRemark = performance.now();
    if (onAlternate()) remark();
  }, Math.max(0, 200 - (performance.now() - lastRemark)));
});
// Marks from the other screen mark nothing on this one: cleared, and drawn again at once on the alternate screen; on the main
// one the next step marks them again, so leaving a program does not scroll the view to a match.
terminal.buffer.onBufferChange(buffer => {
  post({ type: 'screen', alternate: buffer.type === 'alternate' });
  if (activeFind === undefined) return;
  findPlace = undefined;
  search.clearDecorations();
  if (buffer.type === 'alternate') remark();
});
// The wheel, where the program takes it (on the alternate screen, or with mouse reporting on, as Claude Code has it): the program
// draws other rows where the marks were, so the marks went over other words (Chris, December 2, 2026). The search is paused
// instead: its marks and selection are cleared, they stay cleared while the program draws, and the find bar says so; the next
// step (F3, Enter, the buttons) or a change to the query searches the screen as it then is. On the main screen without mouse
// reporting the wheel scrolls the terminal's own scrollback, and the marks move with the rows they mark.
let findPaused = false;
window.addEventListener('wheel', event => {
  // Ctrl+wheel is the font size and Ctrl+Shift+wheel the opacity (above): neither reaches the program, so neither pauses the search.
  if (event.ctrlKey || activeFind === undefined || findPaused || !(onAlternate() || terminal.modes.mouseTrackingMode !== 'none')) return;
  findPaused = true;
  findPlace = undefined;
  search.clearDecorations();
  terminal.clearSelection();
  post({ type: 'find-paused' });
}, { capture: true, passive: true });

// A font of the page's own (terminal.css) loads only when asked for, and the terminal measures its cells when the font is set:
// set before the font had loaded, the cells would be measured in the fallback. So the faces are loaded first, regular and bold;
// a font Windows has needs no loading and is set at once. Only the latest request is applied.
let fontRequest = 0;
const setFont = (family: string): void => {
  const request = ++fontRequest;
  const face = `${terminal.options.fontSize ?? 14}px ${firstFamily(family)}`;
  void Promise.all([document.fonts.load(face), document.fonts.load('bold ' + face)]).catch(() => undefined).then(() => {
    if (request !== fontRequest) return;
    terminal.options.fontFamily = family;
    fit.fit();
  });
};

const setAppearance = (settings: Appearance): void => {
  const alpha = settings.backgroundOpacity;
  if (typeof alpha === 'number' && alpha >= MIN_ALPHA && alpha <= 1 && alpha !== backgroundAlpha) {
    backgroundAlpha = alpha;
    paintBackground(backgroundColor);
    matchScreen();
  }
  if (settings.theme && isHex(settings.theme.background)) {
    const next: Record<string, string> = {};
    for (const [name, value] of Object.entries(settings.theme)) if (isHex(value)) next[name] = value;
    // The same colors again (every appearance carries them, and the palette is fixed) are not set: xterm takes any new theme
    // object as a change and repaints every cell for it.
    const sent = JSON.stringify(next);
    if (sent !== themeSent) {
      themeSent = sent;
      theme = ruled(next as ITheme);
      terminal.options.theme = theme;
      paintBackground(theme.background!);
    }
  }
  const contrast = initialContrast && contrastOf(settings.minimumContrast);
  if (contrast) { terminal.options.minimumContrastRatio = contrast; setContrast(contrast); }
  const findColors = searchMatch + searchActive;
  if (isHex(settings.searchMatch)) searchMatch = settings.searchMatch.slice(0, 7);
  if (isHex(settings.searchActive)) searchActive = settings.searchActive.slice(0, 7);
  // New colors for find: the match in hand at once, and the other marks, which keep the color they were made in, made again.
  if (findColors !== searchMatch + searchActive) { paintFind(); remark(); }
  if (isHex(settings.accent)) document.documentElement.style.setProperty('--terminal-accent', settings.accent.slice(0, 7));
  if (typeof settings.fontSize === 'number' && settings.fontSize >= 8 && settings.fontSize <= 48) terminal.options.fontSize = settings.fontSize;
  if (typeof settings.fontFamily === 'string' && settings.fontFamily.length <= 128) setFont(settings.fontFamily);
  if (settings.cursorStyle === 'bar' || settings.cursorStyle === 'block' || settings.cursorStyle === 'underline') {
    terminal.options.cursorStyle = settings.cursorStyle;
    terminal.options.cursorInactiveStyle = inactiveCursor(settings.cursorStyle);
  }
  if (typeof settings.cursorBlink === 'boolean') {
    terminal.options.cursorBlink = settings.cursorBlink;
    document.body.classList.toggle('cursor-blink', settings.cursorBlink);
  }
  if (typeof settings.scrollback === 'number' && Number.isInteger(settings.scrollback) && settings.scrollback >= 1000 && settings.scrollback <= 50000) terminal.options.scrollback = settings.scrollback;
  if (typeof settings.copyOnSelect === 'boolean') copyOnSelect = settings.copyOnSelect;
  if (typeof settings.programOpensLinks === 'boolean') programOpensLinks = settings.programOpensLinks;
  fit.fit();
};

bridge?.addEventListener('message', event => {
  const message = event.data as { type?: string; data?: string; buildNumber?: number } & Appearance & Partial<Neighbors>;
  if (message.type === 'output' && typeof message.data === 'string') {
    // Acknowledged once xterm has parsed it: the host keeps a shown pane's output at most a few messages ahead of the parser
    // (TerminalView's output credits), so a flood cannot queue seconds of writes ahead of a Ctrl+C.
    terminal.write(decodeBase64(message.data), () => post({ type: 'output-ack' }));
    noteActivity();
  } else if (message.type === 'insert') {
    // It comes the way the output does, so it is after all of that the host had sent (TerminalView.InsertExactAsync).
    const { id, ...request } = event.data as InsertRequest & { id: string };
    insertWhenParsed(terminal, text => pasteText(text, false, id), request, outcome => post({ type: 'insert-result', id, outcome }));
  } else if (message.type === 'measure') {
    // A view made ahead of need has joined a pane: the host asks for the grid there before its program starts.
    fit.fit();
    post({ type: 'resize', columns: terminal.cols, rows: terminal.rows });
  } else if (message.type === 'focus') {
    terminal.focus();
  } else if (message.type === 'settings') {
    setAppearance(message);
  } else if (message.type === 'neighbors') {
    neighbors = { left: message.left === true, right: message.right === true, up: message.up === true, down: message.down === true };
  } else if (message.type === 'pty' && typeof message.buildNumber === 'number') {
    // The console host under this pane, sent before its first output. A ConPTY host adds the rows of a taller pane at the
    // bottom of its buffer and leaves its cursor where it was; told so, xterm does the same. Otherwise it pulls scrollback down
    // into them, every line then sits rows below where the host has it, and the host's next absolute move (its echo of a typed
    // line, PSReadLine's redraw) lands mid-screen over old lines (docs/decisions/console-host.md). From build 21376 xterm also
    // reflows and keeps its line-wrapping guesses for older ConPTY off.
    terminal.options.windowsPty = { backend: 'conpty', buildNumber: message.buildNumber };
  } else if (message.type === 'zooming') {
    holdFit((event.data as { on?: unknown }).on === true);
  }
});

window.sic = {
  input: data => terminal.input(data, true),
  // Every paste and drop, filtered by the host (TerminalView.PasteAsync); xterm adds the bracketed paste markers when the program asked for them.
  paste: pasteText,
  // Text SicTerm puts in the program's prompt for the user to send (TerminalView.InsertAsync): it never presses Enter.
  // With onOwnScreen it goes in only while the program shows its own screen, judged here in the same step.
  insert: (text, onOwnScreen) => {
    if (onOwnScreen && !hasOwnScreen(terminal)) return false;
    pasteText(unsentText(text, terminal.modes.bracketedPasteMode));
    return true;
  },
  selection: () => terminal.getSelection(),
  // What the user has picked (SessionPane.PickedTextAsync): their selection, and whether the program has copied since the last press.
  picked: () => ({ selection: findSelection.picked(), programCopied }),
  // The selection the last right-click found, when it was too long to go with its request; null once it is fetched or another came.
  menuSelection: snapshot => snapshots.take(snapshot),
  clearSelection: () => terminal.clearSelection(),
  // Cleared, nothing is left to read: the view follows the output again.
  clear: () => { terminal.clear(); follow.followAgain(); },
  // Logical lines: a row the terminal wrapped onto the next is joined back, so text that wraps at a narrow pane's edge still
  // reads as written. At 150% scaling a pane of a six-way split wrapped a 37-character reply, and the smoke never found it.
  screenText: () => {
    const buffer = terminal.buffer.active;
    const lines: string[] = [];
    for (let row = 0; row < buffer.length; row++) {
      const line = buffer.getLine(row);
      const text = line?.translateToString(buffer.getLine(row + 1)?.isWrapped !== true) ?? '';
      if (line?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
      else lines.push(text);
    }
    return lines.join('\n');
  },
  dimensions: () => ({ columns: terminal.cols, rows: terminal.rows }),
  // Verification hook: the top row in view, the bottom of the scrollback's top, the rows shown, the row the selection (a find's
  // match) starts on, -1 with none, whether the view follows the output, and whether xterm's scrollbar shows the row in view.
  viewport: () => ({ top: terminal.buffer.active.viewportY, base: terminal.buffer.active.baseY, rows: terminal.rows, selectionRow: terminal.getSelectionPosition()?.start.y ?? -1, following: follow.following(), scrollbarSynced: follow.scrollbarSynced() }),
  // Verification hook: whether the xterm internals follow.ts lays the scrollbar out through are there.
  viewportReachable: () => follow.viewportReachable(),
  // Verification hook: the column the text starts at on the last buffer line that holds it, -1 when none does. A wide
  // character's second cell holds no text, so the columns come from the cells, not from the line's string.
  columnOf: text => {
    const buffer = terminal.buffer.active;
    for (let row = buffer.length - 1; row >= 0; row--) {
      const line = buffer.getLine(row);
      if (!line) continue;
      let joined = '';
      const cells: number[] = [];
      for (let column = 0; column < line.length; column++) {
        const chars = line.getCell(column)?.getChars() ?? '';
        for (let index = 0; index < chars.length; index++) cells.push(column);
        joined += chars;
      }
      const at = joined.indexOf(text);
      if (at >= 0) return cells[at];
    }
    return -1;
  },
  // Verification hook: the screen row (0 at the top of the viewport) of the last buffer line holding the text, negative when
  // that line is in the scrollback, and -1000 when no line holds it.
  rowOf: text => {
    const buffer = terminal.buffer.active;
    for (let row = buffer.length - 1; row >= 0; row--) {
      if (buffer.getLine(row)?.translateToString(true).includes(text)) return row - buffer.baseY;
    }
    return -1000;
  },
  windowsPty: () => ({ ...terminal.options.windowsPty }),
  focus: () => terminal.focus(),
  find: (text, options) => {
    const resumed = findPaused;
    findPaused = false;
    if (!text) { findSelection.release(); activeFind = undefined; findPlace = undefined; search.clearDecorations(); paintFind(); return false; }
    const incremental = options?.incremental === true;
    // A step on the alternate screen starts from the matches as drawn now (remark), the one selected included. After a pause the
    // marks are already gone, and the step marks them afresh and goes from the top of the screen (Shift+F3 from the bottom).
    if (!incremental && !resumed && onAlternate() && activeFind === text) remark();
    // From the screen shown, not from the top of a main screen's scrollback: a one-cell selection at its first cell (its last for
    // Shift+F3) is where the addon starts a search it has not cached.
    if (resumed && !incremental) {
      const top = terminal.buffer.active.viewportY;
      if (options?.backward === true) terminal.select(terminal.cols - 1, top + terminal.rows - 1, 1);
      else terminal.select(0, top, 1);
    }
    activeFind = text;
    paintFind();
    const searchOptions = findOptions(incremental);
    return options?.backward === true ? search.findPrevious(text, searchOptions) : search.findNext(text, searchOptions);
  },
  clearFind: () => { activeFind = undefined; findPaused = false; findPlace = undefined; search.clearDecorations(); terminal.clearSelection(); paintFind(); },
  alternateScreen: () => onAlternate(),
  lineCacheReachable: () => typeof lineCache()?._destroyLinesCache === 'function',
  setAppearance,
  appearance: () => ({ background: theme.background ?? initialBackground, foreground: theme.foreground ?? initialForeground }),
  lineHeight: () => terminal.options.lineHeight ?? 1,
  // Verification hook: the font the terminal draws with, whether its faces have loaded (always so for a font Windows has), and
  // the width of an M in it as the page measures it.
  font: () => {
    const family = terminal.options.fontFamily ?? '';
    const face = `${terminal.options.fontSize ?? 14}px ${firstFamily(family)}`;
    const context = document.createElement('canvas').getContext('2d')!;
    context.font = face + ', monospace';
    return { family, loaded: document.fonts.check(face) && document.fonts.check('bold ' + face), cellWidth: context.measureText('M').width };
  },
  options: () => ({
    cursorStyle: terminal.options.cursorStyle ?? 'bar', cursorInactiveStyle: terminal.options.cursorInactiveStyle ?? 'outline',
    cursorBlink: terminal.options.cursorBlink === true, scrollback: terminal.options.scrollback ?? 0, copyOnSelect
  }),
  // Verification hook: the cursor as drawn, its classes, the animation the page's styles leave on it, and whether the page
  // is being told to reduce motion.
  cursor: () => {
    const element = document.querySelector('.xterm-rows .xterm-cursor');
    return {
      focused: document.querySelector('.xterm-rows')?.classList.contains('xterm-focus') === true,
      classes: element?.className ?? '',
      animation: element ? getComputedStyle(element).animationName : '',
      reducedMotion: matchMedia('(prefers-reduced-motion: reduce)').matches
    };
  },
  // Verification hook: renders text as if the program had printed it, for control sequences the fixture cannot send.
  render: data => terminal.write(data),
  // Verification hook: whether the program has copied (OSC 52) since the last press of the left button.
  programCopied: () => programCopied,
  // Verification hook: as if the user had not pressed a key or a button in this pane, so a copy that follows is one nobody asked for.
  forgetGesture: () => { lastGesture = -Infinity; },
  // Verification hook: a paste event carrying the text, on xterm's textarea, as the browser fires one; true when the page
  // stopped it before xterm could paste the text itself.
  pasteEvent: text => {
    const data = new DataTransfer();
    data.setData('text/plain', text);
    const target = terminal.textarea ?? document.body;
    return !target.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  },
  // Verification hook: selects the last buffer line containing the text, then releases the mouse over the terminal the way a
  // drag ends, through the page's own mouseup listener. Returns what that listener sent to be copied.
  selectAndRelease: (text, keep) => {
    const buffer = terminal.buffer.active;
    for (let row = buffer.length - 1; row >= 0; row--) {
      const line = buffer.getLine(row)?.translateToString(true) ?? '';
      const column = line.indexOf(text);
      if (column < 0) continue;
      terminal.select(column, row, text.length);
      lastCopied = '';
      (document.querySelector('.xterm-screen') ?? document.body).dispatchEvent(new MouseEvent('mouseup', { bubbles: true, button: 0 }));
      if (!keep) terminal.clearSelection();
      return lastCopied;
    }
    return '';
  },
  // Verification: a primary click, drag or vertical notch through the same listeners as a physical mouse.
  pointer: action => {
    const target = document.querySelector<HTMLElement>('.xterm-screen')!;
    const rect = target.getBoundingClientRect();
    const at = { bubbles: true, cancelable: true, clientX: rect.left + 5, clientY: rect.top + 5 };
    if (action === 'wheel') {
      target.dispatchEvent(new WheelEvent('wheel', { ...at, deltaY: -1, deltaMode: WheelEvent.DOM_DELTA_LINE }));
      return;
    }
    target.dispatchEvent(new MouseEvent('mousedown', { ...at, buttons: 1 }));
    if (action === 'drag') {
      at.clientX += 60;
      target.dispatchEvent(new MouseEvent('mousemove', { ...at, buttons: 1 }));
    }
    target.dispatchEvent(new MouseEvent('mouseup', at));
  },
  // Verification hook: a keydown through xterm's own key pipeline; true when an application chord took it.
  key: (name, modifiers) => {
    const event = new KeyboardEvent('keydown', {
      key: name, code: modifiers?.code ?? '', bubbles: true, cancelable: true,
      keyCode: verificationKeyCode(name, modifiers?.code),
      ctrlKey: modifiers?.ctrlKey === true, shiftKey: modifiers?.shiftKey === true, altKey: modifiers?.altKey === true
    });
    terminal.textarea?.dispatchEvent(event);
    return shortcutsTaken.has(event);
  },
  // Verification hook: the sides Alt+Arrow is taken toward, as the page last heard them.
  neighbors: () => ({ ...neighbors }),
  // Verification hook: a text drop through the page's own drag listeners, which a drop from another app reaches the same way.
  // Accepted means dragover was cancelled; Chromium ignores dropEffect on a DataTransfer that no real drag created.
  drop: text => {
    const transfer = new DataTransfer();
    transfer.setData('text/plain', text);
    const target = document.querySelector('.xterm-screen') ?? document.body;
    const fire = (type: string): boolean => !target.dispatchEvent(new DragEvent(type, { dataTransfer: transfer, bubbles: true, cancelable: true }));
    fire('dragenter');
    const accepted = fire('dragover');
    const outlined = document.body.classList.contains('drop-target');
    const outline = getComputedStyle(document.body, '::after').borderTopColor;
    fire('drop');
    return { accepted, outlined, outline, cleared: !document.body.classList.contains('drop-target') };
  },
  // The host's own drop target (TerminalView) shows the same outline as a drag that reaches the page.
  outlineDrop: on => outlineDrop(on),
  // Verification hook: the alpha Settings asks for; the alpha and color (red,green,blue) the page is painted in, where a
  // see-through terminal shows a program's OSC 11; and the most alpha any layer over it has (body, viewport, screen): none
  // while see-through, so the layers do not add up, and full while solid.
  backgroundAlphas: () => {
    const page = channels(getComputedStyle(document.documentElement).backgroundColor);
    const layers = [document.body, terminal.element?.querySelector<HTMLElement>('.xterm-viewport'), screenElement]
      .map(layer => layer ? channels(getComputedStyle(layer).backgroundColor)?.[3] ?? 0 : -1);
    return {
      wanted: backgroundAlpha,
      page: page?.[3] ?? -1,
      pageColor: page ? page.slice(0, 3).join(',') : '',
      layers: Math.max(...layers)
    };
  }
};

// Refit once the size settles: the panel slides and the window is dragged over many frames, and every fit resizes the
// pseudoconsole, which makes an agent's interface repaint in full each time, and an agent that draws inline on the main screen
// (agy) print its whole conversation again at each new width. While the host moves the pane for a zoom, a pane divider is
// dragged or the window is sized by its edge ('zooming'), the refit waits for the end, so the agent repaints once and not at
// every pause of the pointer; a hold the host never ends lets go a second after the size last changed. The settle stays
// short (40 ms) on either screen: a longer one on the main screen let the refit after the find bar opens (it takes rows from
// the terminal) land between F3 steps, and the resize lost find's place.
let fitTimer: number | undefined;
let fitHold: number | undefined;
const HOLD_LIMIT = 1000;
const settle = (): void => {
  if (document.documentElement.clientWidth > 0 && document.documentElement.clientHeight > 0) fit.fit();
};
const letGo = (): void => { fitHold = undefined; settle(); };
const holdFit = (on: boolean): void => {
  if (fitTimer !== undefined) { clearTimeout(fitTimer); fitTimer = undefined; }
  if (fitHold !== undefined) { clearTimeout(fitHold); fitHold = undefined; }
  if (on) fitHold = window.setTimeout(letGo, HOLD_LIMIT);
  else settle();
};
new ResizeObserver(() => {
  if (fitHold !== undefined) {
    clearTimeout(fitHold);
    fitHold = window.setTimeout(letGo, HOLD_LIMIT);
    return;
  }
  if (fitTimer !== undefined) clearTimeout(fitTimer);
  fitTimer = window.setTimeout(() => {
    fitTimer = undefined;
    settle();
  }, 40);
}).observe(document.getElementById('terminal')!);
await document.fonts.ready;
// Ready on the first frame, or on a short timer when no frame comes: a page loaded while the window is hidden (minimized
// or in the tray) runs no animation frames until it is shown, so a ready that waited for one never came and the host gave
// up on the start. A hidden page's timers still run, though Chromium may slow them down.
let reported = false;
const reportReady = (): void => {
  if (reported) return;
  reported = true;
  if (document.documentElement.clientWidth > 0 && document.documentElement.clientHeight > 0) fit.fit();
  terminal.focus();
  post({ type: 'ready', columns: terminal.cols, rows: terminal.rows, hidden: document.hidden });
};
requestAnimationFrame(reportReady);
window.setTimeout(reportReady, 100);
