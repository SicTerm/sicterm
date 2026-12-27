import type { IMarker, Terminal } from '@xterm/xterm';

// xterm 6.0.0 internals reached by name: the viewport that keeps the scrollbar, the renderer's measure it is laid out from, the
// buffer service that holds the view's row and whether the user has scrolled away, and the event of the user's input.
// viewportReachable() says whether they are all there, for the smoke and the tests: a new xterm that renames one must fail there,
// not leave panes jumping to the top.
type Scrollable = {
  setScrollDimensions(dimensions: { height: number; scrollHeight: number }): void;
  setScrollPosition(position: { scrollTop: number }): void;
  getScrollDimensions(): { height: number; scrollHeight: number };
  getScrollPosition(): { scrollTop: number };
};
type Viewport = { _sync: (ydisp?: number) => void; _scrollableElement: Scrollable; _suppressOnScrollHandler: boolean };
type Renderer = { dimensions: { css: { cell: { height: number } } } };
type BufferService = {
  isUserScrolling: boolean;
  scrollLines(disp: number, suppressScrollEvent?: boolean): void;
  buffer: { ydisp: number; ybase: number; lines: { length: number } };
};
type CoreService = { onUserInput(listener: () => void): unknown };
type Core = { _viewport: Viewport; _renderService: Renderer; _bufferService: BufferService; coreService: CoreService };

/** Every internal used below, each of the kind it is used as. One that throws when read is as good as missing. */
const isReachable = (core: Partial<Core> | undefined): core is Core => {
  try {
    const scrollable = core?._viewport?._scrollableElement;
    const buffer = core?._bufferService?.buffer;
    return typeof core?._viewport?._sync === 'function' && typeof core._viewport._suppressOnScrollHandler === 'boolean'
      && typeof scrollable?.setScrollDimensions === 'function' && typeof scrollable.setScrollPosition === 'function'
      && typeof scrollable.getScrollDimensions === 'function' && typeof scrollable.getScrollPosition === 'function'
      && typeof scrollable.getScrollDimensions()?.height === 'number' && typeof scrollable.getScrollDimensions().scrollHeight === 'number'
      && typeof scrollable.getScrollPosition()?.scrollTop === 'number'
      && typeof core._renderService?.dimensions?.css?.cell?.height === 'number'
      && typeof core._bufferService?.scrollLines === 'function' && typeof core._bufferService.isUserScrolling === 'boolean'
      && typeof buffer?.ydisp === 'number' && typeof buffer.ybase === 'number' && typeof buffer.lines?.length === 'number'
      && typeof core.coreService?.onUserInput === 'function';
  } catch {
    return false;
  }
};

/** How long a redraw after a cleared scrollback may go quiet before it counts as done, and how long it may take at most. */
export const REDRAW_QUIET = 150;
export const REDRAW_LIMIT = 2000;

export type Follow = {
  /** Whether the view follows the output: the user has not scrolled away from the bottom. */
  following(): boolean;
  /** Whether xterm's scrollbar shows the row in view, measured as the renderer now measures. */
  scrollbarSynced(): boolean;
  /** Whether the xterm internals this relies on are there (they are not in a terminal never opened, which has no viewport). */
  viewportReachable(): boolean;
  /** After the terminal is cleared: nothing is left to read, so the view follows the output again. */
  followAgain(): void;
};

/**
 * Keeps a terminal's view where the user means it to be through resizes and redraws.
 *
 * The fault (December 26, 2026): xterm takes every move of its scrollbar for the user's. Laying the scrollbar out again after the
 * buffer changed can move it, and xterm lays it out from the renderer's measure, which it does not update while the screen is
 * out of sight (a pane laid out again or hidden), and a frame after a resize. A pane made shorter there had its scrollbar clamped
 * above the last row; xterm took the clamp for a scroll up by the user and stopped following the output; and an agent that clears
 * the scrollback and prints its whole conversation again at each new size (agy: CSI 2 J, 3 J and H in one synchronized update,
 * which the console host passes on as it is) left the pane at the top of that conversation after every resize, pages up, until
 * the user scrolled down by hand.
 *
 * 1. The scrollbar follows the buffer and never the other way round: xterm's layout of it is replaced by one that cannot be taken
 *    for a scroll, always shows the row in view (xterm's could keep an old row, so the next wheel jumped there), and is done at
 *    once at a resize, and again when the renderer's measure changes, as when the pane comes back into sight. xterm's own record
 *    of whether the user has scrolled away is then the user's alone, and the view follows the output exactly while it says not.
 * 2. A reader (scrolled up) keeps the line at the foot of the view through a resize and its reflow, by a marker on it, which
 *    xterm moves with the text; and on the normal screen alone, so a program's own screen coming and going does not move it.
 * 3. When the program clears the scrollback under a reader (CSI 3 J), xterm would leave the view at the top of whatever comes
 *    next; it is kept as far above the last line of text as it was, through the redraw, however many writes it takes, until the program ends
 *    the synchronized update it cleared in, the output goes quiet with as many rows back as there were, the user scrolls or types,
 *    or REDRAW_LIMIT has passed.
 */
export function followOutput(terminal: Terminal): Follow {
  const core = (terminal as unknown as { _core?: Partial<Core> })._core;
  const buffer = () => terminal.buffer.active;
  // Without the internals xterm is left as it is: half of this would move a view it cannot tell the reader of.
  if (!isReachable(core)) return {
    following: () => buffer().viewportY >= buffer().baseY,
    scrollbarSynced: () => false,
    viewportReachable: () => false,
    followAgain: () => terminal.scrollToBottom()
  };
  const { _bufferService: service, _viewport: viewport, _renderService: renderer } = core;
  const scrollable = viewport._scrollableElement;
  const normal = (): boolean => buffer().type === 'normal';
  const userScrolled = (): boolean => service.isUserScrolling;

  // 1. The scrollbar, laid out from the buffer with xterm's scroll handler off, so laying it out is never a scroll. Its height is
  // the rows the terminal has now by the height of a row: the canvas's own height is still the old one out of sight, and would
  // clamp the scrollbar. Where the row in view is already the one it shows, its position is left alone: a touchpad scrolls by less
  // than a row at a time, and put back on the row at each layout those moves would never add up to one.
  const cellHeight = (): number => renderer.dimensions.css.cell.height;
  const wantedSize = () => ({ height: terminal.rows * cellHeight(), scrollHeight: service.buffer.lines.length * cellHeight() });
  const showsRow = (): boolean => Math.round(scrollable.getScrollPosition().scrollTop / cellHeight()) === service.buffer.ydisp;
  let laidOutFor = 0;
  const syncScrollbar = (): void => {
    // Not measured yet (opened out of sight): the first render lays it out.
    if (!(cellHeight() > 0)) return;
    viewport._suppressOnScrollHandler = true;
    try {
      scrollable.setScrollDimensions(wantedSize());
      if (laidOutFor !== cellHeight() || !showsRow()) scrollable.setScrollPosition({ scrollTop: service.buffer.ydisp * cellHeight() });
      laidOutFor = cellHeight();
    } finally {
      viewport._suppressOnScrollHandler = false;
    }
  };
  const scrollbarSynced = (): boolean => {
    if (!(cellHeight() > 0)) return false;
    const wanted = wantedSize();
    const shown = scrollable.getScrollDimensions();
    return shown.height === wanted.height && shown.scrollHeight === wanted.scrollHeight && showsRow();
  };
  const correctScrollbar = (): void => { if (!scrollbarSynced()) syncScrollbar(); };
  // xterm calls its layout after every scroll, resize and buffer switch, and a frame after (with a row of its own, which may be
  // old): each now lays it out as above. The renderer measures again on its own (back in sight, a font), so after it draws, a
  // scrollbar that no longer fits is laid out again. Laying it out asks for no frame, so this cannot draw frame after frame.
  viewport._sync = syncScrollbar;
  terminal.onRender(correctScrollbar);

  // Moves the view itself, through the buffer, which a stale scrollbar cannot stop short. At the bottom it follows the output, as
  // xterm has it, except while a redraw is under way, when a reader is there only until there are rows enough above.
  const scrollLines = service.scrollLines.bind(service);
  const moveTo = (line: number, redrawing = false): void => {
    const target = Math.max(0, Math.min(line, buffer().baseY));
    const moved = target !== buffer().viewportY;
    if (moved) scrollLines(target - buffer().viewportY);
    service.isUserScrolling = redrawing || target < buffer().baseY;
    if (moved) terminal.refresh(0, terminal.rows - 1);
  };
  // A view that follows is at the bottom, which xterm sees to itself now; anything that leaves one above it is put right.
  const pin = (): void => {
    if (normal() && !userScrolled() && buffer().viewportY < buffer().baseY) moveTo(buffer().baseY);
  };

  // 2. The reader's line: the line at the foot of the view, so a pane made shorter keeps the rows nearest the bottom in view as xterm
  // keeps them. A marker on its first row (the rows a line wraps onto merge into it in a wider pane and would take a marker with
  // them), and how many rows into it the view's foot was, at the width it was then.
  let place: { marker: IMarker; row: number; columns: number } | undefined;
  const dropPlace = (): void => { place?.marker.dispose(); place = undefined; };
  const notePlace = (): void => {
    if (!normal()) return;
    if (!userScrolled()) { dropPlace(); return; }
    const foot = Math.min(buffer().viewportY + terminal.rows - 1, buffer().length - 1);
    if (place && !place.marker.isDisposed && place.marker.line + place.row === foot && place.columns === terminal.cols) return;
    let start = foot;
    while (start > 0 && buffer().getLine(start)?.isWrapped) start--;
    dropPlace();
    const marker = terminal.registerMarker(start - (buffer().baseY + buffer().cursorY));
    if (marker) place = { marker, row: foot - start, columns: terminal.cols };
  };
  const restorePlace = (): void => {
    if (!normal() || !userScrolled()) return;
    if (place && !place.marker.isDisposed) {
      const start = place.marker.line;
      let end = start;
      // Only as far as the buffer goes: past its end a full scrollback gives its first rows again, and one that is a single
      // wrapped line would never end.
      while (end + 1 < buffer().length && buffer().getLine(end + 1)?.isWrapped) end++;
      // The line the cursor is on is the program's to draw again: xterm does not reflow it, and its rows are the ones they were.
      const cursor = buffer().baseY + buffer().cursorY;
      const reflowed = cursor < start || cursor > end;
      const row = reflowed ? Math.round(place.row * place.columns / terminal.cols) : place.row;
      const foot = start + Math.min(row, end - start);
      moveTo(foot - terminal.rows + 1);
    }
    notePlace();
  };

  // 3. The scrollback cleared under a reader: how many rows of text were below the foot of the view, to keep while the program draws
  // again. Counted from the last row with text and not from the end of the buffer: a pane made taller has blank rows added there
  // (ConPTY's way, Buffer.resize), which what is printed again does not have, and counted in they would take the reader to the top.
  let disposed = false;
  let anchor: number | undefined;
  // The last row with text before the clear, which a program printing everything again comes back to.
  let endBefore = 0;
  // A row of spaces alone is blank: a program or the console host may paint the added rows with them.
  const textEnd = (): number => {
    let row = buffer().length - 1;
    while (row >= 0 && !buffer().getLine(row)?.translateToString(true).trim()) row--;
    return row;
  };
  // The same before the screen was erased, which a program does ahead of the scrollback, its last text with it. Held by a marker on the
  // row above the screen, and good only while that row is there and the screen still blank: whatever is printed, scrolled or
  // cleared after the erase puts an end to it, and a redraw later on does not take it for its own.
  let erased: { marker: IMarker; rows: number; above: number } | undefined;
  const dropErased = (): void => { erased?.marker.dispose(); erased = undefined; };
  const rowsAbove = (marker: IMarker): number => buffer().baseY - marker.line;
  const erasedEnd = (): number | undefined => erased && !erased.marker.isDisposed && rowsAbove(erased.marker) === erased.above ? erased.marker.line + erased.rows : undefined;
  const noteErased = (end: number): void => {
    // Nothing on the screen to erase: an erase just before may have taken it.
    if (end < buffer().baseY) { if (erasedEnd() === undefined) dropErased(); return; }
    dropErased();
    const marker = terminal.registerMarker(-1 - buffer().cursorY);
    if (marker) erased = { marker, rows: end - marker.line, above: 1 };
  };
  // The synchronized update it was cleared in: none, still open, or ended while the program's own screen showed.
  let update: 'none' | 'open' | 'ended' = 'none';
  let deadline = 0;
  let quietTimer: ReturnType<typeof setTimeout> | undefined;
  let limitTimer: ReturnType<typeof setTimeout> | undefined;
  const stopTimers = (): void => {
    clearTimeout(quietTimer);
    clearTimeout(limitTimer);
  };
  const dropAnchor = (): void => { anchor = undefined; stopTimers(); };
  const holdAnchor = (): void => { if (anchor !== undefined && normal() && userScrolled()) moveTo(textEnd() - anchor - terminal.rows + 1, true); };
  // The view stays where the redraw left it: a reader still, or following again when nothing is below.
  const endRedraw = (): void => {
    dropAnchor();
    if (disposed || !normal()) return;
    if (userScrolled()) moveTo(buffer().viewportY);
    notePlace();
  };
  // Ahead of xterm's own handlers, which clear the scrollback and end the update (returning false leaves the sequence to them).
  terminal.parser.registerCsiHandler({ final: 'J' }, params => {
    if (disposed || !normal() || !userScrolled()) return false;
    if (params[0] !== 3) {
      if (anchor === undefined) noteErased(textEnd());
      return false;
    }
    if (anchor === undefined) {
      // With text on the screen that is the end; with none, what the erase just before took.
      const end = textEnd();
      endBefore = end < buffer().baseY ? erasedEnd() ?? end : end;
      anchor = endBefore - (buffer().viewportY + terminal.rows - 1);
    }
    dropErased();
    update = terminal.modes.synchronizedOutputMode ? 'open' : 'none';
    deadline = performance.now() + REDRAW_LIMIT;
    stopTimers();
    limitTimer = setTimeout(endRedraw, REDRAW_LIMIT);
    dropPlace();
    return false;
  });
  // The end of the update it cleared in is the program's own word that the redraw is done, and what follows is ordinary output, even
  // in the same write. An update that began after the clear is only a part of the redraw, and says nothing.
  terminal.parser.registerCsiHandler({ prefix: '?', final: 'l' }, params => {
    if (anchor === undefined || update !== 'open' || !params.includes(2026)) return false;
    if (!normal()) { update = 'ended'; return false; }
    if (performance.now() < deadline) holdAnchor();
    endRedraw();
    return false;
  });
  terminal.onWriteParsed(() => {
    // Kept for a clear of the scrollback in the next write, and only for that.
    if (erased && normal() && (!userScrolled() || erasedEnd() === undefined || textEnd() >= buffer().baseY)) dropErased();
    if (anchor === undefined) notePlace();
    else if (normal()) {
      clearTimeout(quietTimer);
      // The timer of the limit can come late (a page out of sight has its timers slowed): past it, the view is not moved.
      if (!userScrolled() || performance.now() >= deadline) endRedraw();
      else {
        holdAnchor();
        // Quiet means done only once there is as much text as before the clear, or the scrollback is full: a program may pause
        // anywhere in what it prints again, and ended there the reader would be left far above their place. One that prints less
        // than there was is waited for until the limit.
        const whole = textEnd() >= endBefore || buffer().length >= (terminal.options.scrollback ?? 0) + terminal.rows;
        if (!terminal.modes.synchronizedOutputMode && whole) quietTimer = setTimeout(endRedraw, REDRAW_QUIET);
      }
    }
    pin();
    correctScrollbar();
  });

  // Every scroll of the user's (wheel, scrollbar, keys, find, a key typed that takes the view to the bottom) comes through here, and
  // no output does: a full scrollback that drops its oldest rows moves the view's row too, which is no scroll. It ends the wait
  // for a redraw, and the reader's line is noted again.
  service.scrollLines = (disp, suppressScrollEvent) => {
    const before = service.buffer.ydisp;
    scrollLines(disp, suppressScrollEvent);
    if (service.buffer.ydisp !== before) dropAnchor();
    if (anchor === undefined) notePlace();
  };
  // Typed or pasted between the clear and what is printed again, when the view is at the bottom already and nothing scrolls.
  core.coreService.onUserInput(() => {
    if (anchor === undefined || !normal()) return;
    service.isUserScrolling = false;
    endRedraw();
    pin();
  });
  terminal.onResize(() => {
    // A pane made shorter may move rows of the erased screen above it.
    if (erased && normal() && !erased.marker.isDisposed) erased.above = rowsAbove(erased.marker);
    if (anchor === undefined) restorePlace();
    else holdAnchor();
    pin();
    // At once, not at the next frame: a wheel or a paste before it would start from where the scrollbar was.
    correctScrollbar();
  });
  // While a program's own screen shows, nothing is drawn on the normal one, and no timer ends a redraw there. Back on the normal
  // screen the redraw goes on where it was, unless its update ended or its time ran out meanwhile.
  terminal.buffer.onBufferChange(active => {
    if (active.type !== 'normal') stopTimers();
    else if (anchor === undefined) restorePlace();
    else {
      holdAnchor();
      const left = deadline - performance.now();
      if (update === 'ended' || left <= 0) endRedraw();
      else limitTimer = setTimeout(endRedraw, left);
    }
  });
  // Disposed with the terminal, as its addons are: no timer is left to run on it, and a write still queued starts none.
  terminal.loadAddon({ activate: () => undefined, dispose: () => { disposed = true; dropAnchor(); dropPlace(); dropErased(); } });

  return {
    following: () => !userScrolled(),
    scrollbarSynced,
    viewportReachable: () => true,
    followAgain: () => {
      dropAnchor();
      dropPlace();
      dropErased();
      moveTo(buffer().baseY);
      correctScrollbar();
    }
  };
}
