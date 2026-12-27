import xterm from '@xterm/xterm';
import assert from 'node:assert/strict';
import test from 'node:test';
import { followOutput, REDRAW_LIMIT, REDRAW_QUIET } from './follow.ts';

// A terminal never opened has no viewport, scrollbar or renderer: Node has no page to draw on. These tests give the real xterm
// (its buffer, reflow, markers, parser and record of the user's scrolling) the viewport xterm 6.0.0 opens with, ported line for
// line from browser/Viewport.ts with its scrollbar (vs/base/common/scrollable.ts) and the renderer's measure, which, like the
// renderer, is not taken again while the screen is out of sight. The faults the review found came from those parts.
const CELL = 10;
function installViewport(terminal) {
  const core = terminal._core;
  const service = core._bufferService;
  const css = { canvas: { width: 0, height: terminal.rows * CELL }, cell: { width: 1, height: CELL } };
  let paused = false;
  let needsFullRefresh = false;
  let refreshes = 0;
  // Out of sight a refresh waits for the screen to be back, and in a synchronized update for its end (RenderService.refreshRows).
  const updating = () => core.coreService.decPrivateModes.synchronizedOutput;
  const refreshRows = () => { if (paused) needsFullRefresh = true; else if (!updating()) refreshes++; };
  core._renderService = { dimensions: { css }, refreshRows };
  terminal.onResize(({ rows }) => { if (!paused) css.canvas.height = rows * CELL; refreshRows(); });

  const state = { height: 0, scrollHeight: 0, scrollTop: 0 };
  const listeners = [];
  const apply = next => {
    next.scrollTop = Math.max(0, Math.min(next.scrollTop, next.scrollHeight - next.height));
    const moved = next.scrollTop !== state.scrollTop || next.height !== state.height || next.scrollHeight !== state.scrollHeight;
    Object.assign(state, next);
    if (moved) for (const listener of listeners) listener({ scrollTop: state.scrollTop });
  };
  const scrollable = {
    getScrollDimensions: () => ({ height: state.height, scrollHeight: state.scrollHeight }),
    getScrollPosition: () => ({ scrollTop: state.scrollTop }),
    setScrollDimensions: dimensions => apply({ ...state, ...dimensions }),
    setScrollPosition: position => apply({ ...state, scrollTop: position.scrollTop })
  };
  let frameCallbacks = [];
  let queued = false;
  const viewport = {
    _scrollableElement: scrollable, _latestYDisp: undefined, _isSyncing: false, _isHandlingScroll: false, _suppressOnScrollHandler: false,
    scrollLines(disp) { scrollable.setScrollPosition({ scrollTop: state.scrollTop + disp * css.cell.height }); },
    scrollToLine(line, disableSmoothScroll) {
      if (disableSmoothScroll) this._latestYDisp = line;
      scrollable.setScrollPosition({ scrollTop: line * css.cell.height });
    },
    queueSync(ydisp) {
      if (ydisp !== undefined) this._latestYDisp = ydisp;
      if (queued) return;
      queued = true;
      frameCallbacks.push(() => { queued = false; this._sync(this._latestYDisp); });
    },
    _sync(ydisp = service.buffer.ydisp) {
      if (this._isSyncing) return;
      this._isSyncing = true;
      this._suppressOnScrollHandler = true;
      scrollable.setScrollDimensions({ height: css.canvas.height, scrollHeight: css.cell.height * service.buffer.lines.length });
      this._suppressOnScrollHandler = false;
      if (ydisp !== this._latestYDisp) scrollable.setScrollPosition({ scrollTop: ydisp * css.cell.height });
      this._isSyncing = false;
    },
    _handleScroll(e) {
      if (this._isHandlingScroll || this._suppressOnScrollHandler) return;
      this._isHandlingScroll = true;
      const newRow = Math.round(e.scrollTop / css.cell.height);
      const diff = newRow - service.buffer.ydisp;
      if (diff !== 0) {
        this._latestYDisp = newRow;
        // CoreBrowserTerminal: super.scrollLines(e, false) and a refresh.
        service.scrollLines(diff, false);
        terminal.refresh(0, terminal.rows - 1);
      }
      this._isHandlingScroll = false;
    }
  };
  core._viewport = viewport;
  listeners.push(e => viewport._handleScroll(e));
  scrollable.setScrollDimensions({ height: 0, scrollHeight: 0 });
  service.onResize(() => viewport.queueSync());
  service.buffers.onBufferActivate(() => { viewport._latestYDisp = undefined; viewport.queueSync(); });
  service.onScroll(() => viewport._sync());
  core._inputHandler.onScroll(() => viewport.queueSync());
  terminal.onScroll(() => viewport.queueSync());

  // A frame, in the order of RenderDebouncer._innerRefresh: the render where a refresh was asked for, which xterm reports as
  // onRender, and only then what waits on the frame (the viewport's queued layout).
  const frame = () => {
    const render = refreshes > 0 && !updating();
    refreshes = 0;
    if (render) core._onRender.fire({ start: 0, end: terminal.rows - 1 });
    for (const callback of frameCallbacks) callback();
    frameCallbacks = [];
    return render;
  };
  return {
    frame,
    frames: count => { let rendered = 0; for (let i = 0; i < count; i++) if (frame()) rendered++; return rendered; },
    pause: () => { paused = true; },
    // Back in sight: the measure is taken again and every row drawn (RenderService._handleIntersectionChange).
    resume: () => { paused = false; css.canvas.height = terminal.rows * CELL; if (needsFullRefresh) { needsFullRefresh = false; refreshRows(); } },
    // A touchpad's move, by pixels from where the scrollbar is (SmoothScrollableElement._onMouseWheel).
    touchpad: pixels => scrollable.setScrollPosition({ scrollTop: state.scrollTop + pixels }),
    scrollbarRow: () => Math.round(state.scrollTop / CELL)
  };
}

const page = (tag, count, width = 36) => Array.from({ length: count }, (_, i) => `${tag} line ${i} `.padEnd(width, '.')).join('\r\n') + '\r\n';
const clear = '\x1b[2J\x1b[3J\x1b[H';
// What agy writes at every new size (clearScrollbackOnResize), and the packaged console host passes on as it is.
const reprint = (tag, count) => '\x1b[?2026h' + clear + page(tag, count) + '\x1b[?2026l';
const sleep = ms => new Promise(done => setTimeout(done, ms));

function open(columns, rows, { scrollback = 10000 } = {}) {
  const terminal = new xterm.Terminal({ cols: columns, rows, scrollback, allowProposedApi: true });
  terminal.options.windowsPty = { backend: 'conpty', buildNumber: 26100 };
  const view = installViewport(terminal);
  const follower = followOutput(terminal);
  const write = data => new Promise(done => terminal.write(data, done));
  const at = () => ({ top: terminal.buffer.active.viewportY, base: terminal.buffer.active.baseY });
  const scrolled = () => terminal._core._bufferService.isUserScrolling;
  // The text of the line at the foot of the view, every row it wraps onto joined.
  const footText = () => {
    const buffer = terminal.buffer.active;
    let row = buffer.viewportY + terminal.rows - 1;
    while (row > 0 && buffer.getLine(row).isWrapped) row--;
    let text = buffer.getLine(row).translateToString(true);
    while (row + 1 < buffer.length && buffer.getLine(row + 1)?.isWrapped) text += buffer.getLine(++row).translateToString(true);
    return text;
  };
  return { terminal, view, follower, write, at, scrolled, footText };
}

test('The internals the fix lays the scrollbar out through are there in the installed xterm', () => {
  const { terminal, follower } = open(40, 12);
  try {
    assert.equal(follower.viewportReachable(), true);
    assert.equal(typeof terminal._core._bufferService.isUserScrolling, 'boolean');
  } finally { terminal.dispose(); }
});

test('A following pane made shorter out of sight stays at the bottom through the agent printing everything again', async () => {
  const { terminal, view, follower, write, at, scrolled } = open(80, 30);
  try {
    await write(page('first', 150));
    view.frames(2);
    view.pause();
    terminal.resize(70, 12);
    // The next line lays the scrollbar out at the measure of 30 rows: xterm took the clamp for the user's scroll.
    await write('x\r\n');
    view.frames(2);
    await write(reprint('second', 150));
    view.resume();
    view.frames(3);
    assert.ok(at().base > 100);
    assert.deepEqual(at(), { top: at().base, base: at().base });
    assert.equal(scrolled(), false);
    assert.equal(follower.following(), true);
    assert.equal(follower.scrollbarSynced(), true);
    assert.equal(view.scrollbarRow(), at().top);
  } finally { terminal.dispose(); }
});

test('Back in sight after a resize out of sight, the pane draws once and then stops (no frame after frame)', async () => {
  // The review's case: 25 lines in a 50-row pane, out of sight, made 8 rows, the scrollbar laid out at the old measure, back in sight.
  const { terminal, view, follower, write, at } = open(80, 50);
  try {
    await write(page('a', 25));
    view.frames(2);
    view.pause();
    terminal.resize(80, 8);
    await write('x\r\n');
    view.frames(2);
    view.resume();
    view.frames(3);
    assert.deepEqual(at(), { top: at().base, base: at().base });
    assert.equal(view.frames(60), 0, 'Idle, no frame is drawn.');
    assert.equal(follower.scrollbarSynced(), true);
  } finally { terminal.dispose(); }
});

test('The scrollbar shows the row in view after the user scrolls up and back and the pane is resized, so the next scroll starts there', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120, 38));
    view.frames(1);
    terminal.scrollLines(-11);
    view.frames(1);
    terminal.scrollToBottom();
    view.frames(1);
    terminal.resize(25, 8);
    view.frames(3);
    assert.deepEqual(at(), { top: at().base, base: at().base });
    assert.equal(view.scrollbarRow(), at().top, 'xterm left its scrollbar at the row it last scrolled to.');
    assert.equal(follower.scrollbarSynced(), true);
    terminal.scrollLines(-1);
    assert.equal(at().top, at().base - 1);
  } finally { terminal.dispose(); }
});

test('A reader stays as far above the bottom through a clear and a reprint written in several pieces, without a synchronized update', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-33);
    view.frames(1);
    const fromBottom = at().base - at().top;
    assert.equal(fromBottom, 33);
    await write(clear + page('b', 10));
    await sleep(20);
    await write(page('b2', 110));
    await sleep(REDRAW_QUIET + 100);
    assert.equal(at().base - at().top, fromBottom);
    assert.equal(follower.following(), false);
    const held = at().top;
    await write(page('c', 5));
    assert.equal(at().top, held, 'Once the redraw is over, more output does not move the text being read.');
  } finally { terminal.dispose(); }
});

test('A reader 10 rows above the bottom is 10 above it after a resize out of sight and a synchronized reprint', async () => {
  const { terminal, view, follower, write, at } = open(80, 50);
  try {
    await write(page('a', 200));
    terminal.scrollLines(-10);
    view.frames(1);
    view.pause();
    terminal.resize(80, 8);
    view.frames(2);
    await write(reprint('b', 200));
    view.resume();
    view.frames(3);
    await sleep(REDRAW_QUIET + 50);
    assert.equal(at().base - at().top, 10);
    assert.equal(follower.following(), false);
  } finally { terminal.dispose(); }
});

test('A reader keeps the line at the foot of the view when a wider pane reflows wrapped lines, and stays there', async () => {
  const { terminal, view, follower, write, at, footText } = open(40, 12);
  try {
    await write(page('w', 80, 70));
    terminal.scrollLines(-33);
    view.frames(1);
    const read = footText();
    terminal.resize(90, 12);
    view.frames(2);
    assert.equal(footText(), read);
    assert.ok(at().top < at().base);
    assert.equal(follower.following(), false);
    const held = at().top;
    await write(page('more', 5));
    assert.equal(at().top, held);
  } finally { terminal.dispose(); }
});

test('A program\'s own screen coming and going, with a resize while it shows, leaves the reader on the normal screen where they were', async () => {
  const { terminal, view, follower, write, footText } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-22);
    view.frames(1);
    const read = footText();
    await write('\x1b[?1049h' + page('alt', 30));
    terminal.resize(30, 10);
    view.frames(2);
    await write('\x1b[?1049l');
    view.frames(2);
    assert.equal(footText(), read);
    assert.equal(follower.following(), false);
  } finally { terminal.dispose(); }
});

test('A paste takes the reader back to the bottom to follow, and a resize out of sight after it does not lose that', async () => {
  const { terminal, view, follower, write, at } = open(80, 30);
  try {
    await write(page('a', 150));
    terminal.scrollLines(-29);
    view.frames(1);
    terminal._core.textarea = {};
    terminal.paste('hello');
    view.frames(1);
    assert.deepEqual(at(), { top: at().base, base: at().base });
    assert.equal(follower.following(), true);
    view.pause();
    terminal.resize(70, 12);
    await write('x\r\n');
    await write(reprint('b', 150));
    view.resume();
    view.frames(3);
    assert.deepEqual(at(), { top: at().base, base: at().base });
  } finally { terminal.dispose(); }
});

test('Cleared while reading, the pane follows what comes next', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-11);
    view.frames(1);
    terminal.clear();
    follower.followAgain();
    await write(page('b', 60));
    view.frames(1);
    assert.deepEqual(at(), { top: at().base, base: at().base });
    assert.ok(at().base > 0);
    assert.equal(follower.following(), true);
  } finally { terminal.dispose(); }
});

test('A reader is not taken to the bottom by a resize or more output', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-30);
    view.frames(1);
    terminal.resize(40, 8);
    view.frames(2);
    const held = at().top;
    assert.ok(held < at().base);
    await write(page('more', 40));
    assert.equal(at().top, held);
    assert.equal(follower.following(), false);
  } finally { terminal.dispose(); }
});

test('Without one of the internals the terminal is left to xterm, and says so', () => {
  const missing = {
    'the scrollbar\'s size': core => { delete core._viewport._scrollableElement.getScrollDimensions; },
    'the scrollbar\'s position': core => { delete core._viewport._scrollableElement.getScrollPosition; },
    'the renderer\'s measure': core => { delete core._renderService.dimensions.css.cell.height; },
    'the viewport': core => { delete core._viewport; },
    'a renderer that can be asked': core => { Object.defineProperty(core._renderService, 'dimensions', { get() { throw new Error('No renderer.'); } }); }
  };
  for (const [name, remove] of Object.entries(missing)) {
    const terminal = new xterm.Terminal({ cols: 40, rows: 12, allowProposedApi: true });
    try {
      installViewport(terminal);
      remove(terminal._core);
      const layout = terminal._core._viewport?._sync;
      const follower = followOutput(terminal);
      assert.equal(follower.viewportReachable(), false, name);
      assert.equal(follower.scrollbarSynced(), false, name);
      assert.equal(follower.following(), true, name);
      assert.equal(terminal._core._viewport?._sync, layout, name);
    } finally { terminal.dispose(); }
  }
});

test('A full scrollback that is one wrapped line is resized without end (xterm gives its first rows again past its last)', async () => {
  const { terminal, view, follower, write, at } = open(40, 12, { scrollback: 1000 });
  try {
    await write('x'.repeat(42000));
    assert.equal(terminal.buffer.active.length, 1012);
    terminal.scrollLines(-30);
    view.frames(1);
    terminal.resize(39, 12);
    view.frames(2);
    assert.equal(follower.following(), false);
    assert.equal(at().base - at().top, 30);
  } finally { terminal.dispose(); }
});

test('A reader is as far above the bottom after a redraw longer than the scrollback, which drops its oldest rows meanwhile', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 11500));
    terminal.scrollLines(-30);
    view.frames(1);
    await write('\x1b[?2026h' + clear + page('b', 10500));
    view.frames(1);
    await write(page('c', 1000) + '\x1b[?2026l');
    view.frames(2);
    assert.deepEqual(at(), { top: 9970, base: 10000 });
    assert.equal(follower.following(), false);
    assert.equal(follower.scrollbarSynced(), true);
  } finally { terminal.dispose(); }
});

test('Scrolled or pasted into right after a resize, before a frame is drawn, the pane goes from the row in view', async () => {
  for (const hidden of [false, true]) {
    const { terminal, view, follower, write, at } = open(40, 12);
    try {
      await write(page('a', 120, 38));
      view.frames(2);
      if (hidden) view.pause();
      terminal.resize(25, 8);
      assert.equal(view.scrollbarRow(), at().top);
      assert.equal(at().top, at().base);
      terminal.scrollLines(-1);
      assert.equal(at().top, at().base - 1);
      terminal.resize(25, 5);
      terminal._core.textarea = {};
      terminal.paste('hello');
      assert.deepEqual(at(), { top: at().base, base: at().base });
      assert.equal(follower.following(), true);
    } finally { terminal.dispose(); }
  }
});

test('Output after the end of a synchronized redraw does not move the reader, in the same write or at once after it', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-19);
    view.frames(1);
    const { top, base } = at();
    await write(reprint('b', 120) + page('same', 20));
    assert.deepEqual(at(), { top, base: base + 20 });
    await write(page('next', 20));
    await sleep(REDRAW_QUIET + 50);
    assert.deepEqual(at(), { top, base: base + 40 });
    assert.equal(follower.following(), false);
  } finally { terminal.dispose(); }
});

test('A synchronized redraw never ended stops moving the reader at the limit', async () => {
  const { terminal, view, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-19);
    view.frames(1);
    await write('\x1b[?2026h' + clear + page('b', 120));
    assert.equal(at().base - at().top, 19);
    const { top } = at();
    await sleep(REDRAW_LIMIT + 100);
    await write(page('c', 20) + '\x1b[?2026l');
    assert.equal(at().top, top);
    assert.equal(at().base - top, 39);
  } finally { terminal.dispose(); }
});

test('The user\'s scroll in the middle of a redraw stands, after a resize in the middle of it too', async () => {
  for (const resized of [false, true]) {
    const { terminal, view, follower, write, at } = open(40, 12);
    try {
      await write(page('a', 120));
      terminal.scrollLines(-19);
      view.frames(1);
      await write('\x1b[?2026h' + clear + page('b', 80));
      if (resized) {
        terminal.resize(40, 8);
        assert.equal(at().base - at().top, 19, 'The redraw goes on through the resize.');
      }
      terminal.scrollLines(-5);
      const { top, base } = at();
      assert.equal(base - top, 24);
      await write(page('c', 40) + '\x1b[?2026l');
      view.frames(2);
      assert.deepEqual(at(), { top, base: base + 40 });
      assert.equal(follower.following(), false);
    } finally { terminal.dispose(); }
  }
});

test('A pause between the clear and what is printed again does not leave the reader at the top, and the wait ends with the redraw', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-19);
    view.frames(1);
    await write(clear);
    await sleep(REDRAW_QUIET + 80);
    await write(page('b', 10));
    await sleep(REDRAW_QUIET + 80);
    await write(page('b2', 110));
    assert.equal(at().base - at().top, 19);
    await sleep(REDRAW_QUIET + 50);
    const { top } = at();
    await write(page('c', 20));
    assert.equal(at().top, top);
    assert.equal(follower.following(), false);
  } finally { terminal.dispose(); }
});

test('A reader whose scrollback is cleared for good follows what comes later', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-19);
    view.frames(1);
    await write('\x1b[?2026h' + clear + page('b', 4) + '\x1b[?2026l');
    assert.equal(follower.following(), true);
    await write(page('c', 60));
    assert.ok(at().base > 0);
    assert.deepEqual(at(), { top: at().base, base: at().base });
  } finally { terminal.dispose(); }
});

test('A paste between the clear and what is printed again takes the reader back to following', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-19);
    view.frames(1);
    await write(clear);
    terminal._core.textarea = {};
    terminal.paste('hello');
    await write(page('b', 120));
    assert.deepEqual(at(), { top: at().base, base: at().base });
    assert.equal(follower.following(), true);
  } finally { terminal.dispose(); }
});

test('A redraw followed by the program\'s own screen in one write leaves the reader as far above the bottom once it is back', async () => {
  const { terminal, view, follower, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-19);
    view.frames(1);
    await write(clear + page('b', 120) + '\x1b[?1049h');
    await sleep(REDRAW_QUIET + 50);
    await write('\x1b[?1049l');
    assert.equal(at().base - at().top, 19);
    assert.equal(follower.following(), false);
  } finally { terminal.dispose(); }
});

test('A touchpad\'s small moves add up to rows while the pane keeps drawing and printing', async () => {
  for (const printing of [false, true]) {
    const { terminal, view, follower, write, at } = open(40, 12);
    try {
      await write(page('a', 120));
      view.frames(2);
      const { top } = at();
      // 20 moves of 2 pixels are 4 rows of 10.
      for (let i = 0; i < 20; i++) {
        view.touchpad(-2);
        // From the first row scrolled up on; before it the view follows the output, and is at the bottom.
        if (printing && !follower.following()) await write('x\r\n');
        terminal.refresh(0, terminal.rows - 1);
        view.frames(1);
        assert.equal(follower.scrollbarSynced(), true);
      }
      assert.equal(at().top, top - 4);
      assert.equal(follower.following(), false);
    } finally { terminal.dispose(); }
  }
});

test('Disposed during a redraw, the terminal is not touched by its timers, nor are any started by a write still queued', async () => {
  const { terminal, view, write } = open(40, 12);
  await write(page('a', 120));
  terminal.scrollLines(-19);
  view.frames(1);
  await write(clear + page('b', 120));
  const real = globalThis.setTimeout;
  const started = [];
  terminal.write(clear);
  terminal.dispose();
  let scrolled = 0;
  terminal._core._bufferService.scrollLines = () => { scrolled++; };
  globalThis.setTimeout = (callback, ms, ...rest) => { started.push(ms); return real(callback, ms, ...rest); };
  try { await new Promise(done => real(done, REDRAW_QUIET + 100)); } finally { globalThis.setTimeout = real; }
  assert.equal(scrolled, 0);
  assert.deepEqual(started.filter(ms => ms === REDRAW_LIMIT || ms === REDRAW_QUIET), []);
});

test('A pause partway through what is printed again does not end the redraw, without a synchronized update', async () => {
  for (const printed of [41, 60, 119]) {
    const { terminal, view, follower, write, at } = open(40, 12);
    try {
      await write(page('a', 120));
      terminal.scrollLines(-30);
      view.frames(1);
      assert.deepEqual(at(), { top: 79, base: 109 });
      await write(clear + page('b', printed));
      await sleep(230);
      await write(page('b2', 120 - printed));
      assert.deepEqual(at(), { top: 79, base: 109 }, `Paused after ${printed} lines.`);
      await sleep(REDRAW_QUIET + 50);
      await write(page('c', 20));
      assert.deepEqual(at(), { top: 79, base: 129 }, 'The redraw is over once everything is back.');
      assert.equal(follower.following(), false);
    } finally { terminal.dispose(); }
  }
});

test('A redraw at a full scrollback, the pane made shorter during it, is over once the scrollback is full again', async () => {
  const { terminal, view, write, at } = open(40, 12, { scrollback: 1000 });
  try {
    await write(page('a', 1500));
    terminal.scrollLines(-30);
    view.frames(1);
    await write(clear + page('b', 500));
    terminal.resize(40, 8);
    await write(page('b2', 1000));
    assert.deepEqual(at(), { top: 970, base: 1000 });
    await sleep(REDRAW_QUIET + 50);
    // The oldest rows drop, and the reader's text moves up with them.
    await write(page('c', 20));
    assert.deepEqual(at(), { top: 950, base: 1000 });
  } finally { terminal.dispose(); }
});

test('A redraw shorter than what was cleared is over at the limit', async () => {
  const { terminal, view, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-30);
    view.frames(1);
    await write(clear + page('b', 80));
    await sleep(REDRAW_LIMIT + 100);
    const { top, base } = at();
    assert.equal(base - top, 30);
    await write(page('c', 20));
    assert.deepEqual(at(), { top, base: base + 20 });
  } finally { terminal.dispose(); }
});

test('A program\'s own screen coming and going in the middle of a redraw does not end it', async () => {
  const visit = '\x1b[?1049h' + 'own screen' + '\x1b[?1049l';
  for (const synchronized of [true, false]) for (const split of [false, true]) for (const printed of [0, 50]) {
    const { terminal, view, follower, write, at } = open(40, 12);
    try {
      await write(page('a', 120));
      terminal.scrollLines(-30);
      view.frames(1);
      const pieces = [(synchronized ? '\x1b[?2026h' : '') + clear + (printed ? page('b', printed) : ''), visit, page('b2', 120 - printed) + (synchronized ? '\x1b[?2026l' : '')];
      for (const piece of split ? pieces : [pieces.join('')]) await write(piece);
      view.frames(2);
      const name = `synchronized=${synchronized} split=${split} after ${printed} lines`;
      assert.deepEqual(at(), { top: 79, base: 109 }, name);
      assert.equal(follower.following(), false, name);
      if (!synchronized) await sleep(REDRAW_QUIET + 50);
      await write(page('c', 20));
      assert.deepEqual(at(), { top: 79, base: 129 }, name);
    } finally { terminal.dispose(); }
  }
});

test('An update ended on the program\'s own screen ends the redraw when the normal one is back, and one still open there keeps the limit', async () => {
  const { terminal, view, write, at } = open(40, 12);
  try {
    await write(page('a', 120));
    terminal.scrollLines(-30);
    view.frames(1);
    await write('\x1b[?2026h' + clear + page('b', 120) + '\x1b[?1049h\x1b[?2026l\x1b[?2026h\x1b[?1049l' + page('c', 20) + '\x1b[?2026l');
    assert.deepEqual(at(), { top: 79, base: 129 });
    terminal.scrollToBottom();
    terminal.scrollLines(-30);
    await write('\x1b[?2026h' + clear + page('d', 140) + '\x1b[?1049h\x1b[?1049l');
    const { top, base } = at();
    assert.equal(base - top, 30);
    await sleep(REDRAW_LIMIT + 100);
    await write(page('e', 20) + '\x1b[?2026l');
    assert.deepEqual(at(), { top, base: base + 20 });
  } finally { terminal.dispose(); }
});

test('A pane made taller or shorter before everything is printed again keeps the reader on the same line', async () => {
  const erase = { '2J 3J H': ['\x1b[2J', '\x1b[3J\x1b[H'], 'H 2J 3J': ['\x1b[H\x1b[2J', '\x1b[3J'], 'H J 3J': ['\x1b[H\x1b[J', '\x1b[3J'], '3J H 2J': ['\x1b[3J', '\x1b[H\x1b[2J'] };
  // Side by side, each in a terminal of its own: the pauses would add up.
  const cases = [];
  for (const [order, [first, second]] of Object.entries(erase)) for (const synchronized of [true, false]) for (const split of [false, true]) for (const [from, to] of [[24, 48], [48, 24]]) cases.push((async () => {
    const { terminal, view, follower, write, at, footText } = open(40, from);
    const name = `${order} synchronized=${synchronized} split=${split} ${from} to ${to} rows`;
    try {
      await write(page('a', 120));
      terminal.scrollLines(-50);
      view.frames(1);
      const foot = at().top + from - 1;
      assert.match(footText(), new RegExp(`^a line ${foot} `), name);
      terminal.resize(40, to);
      view.frames(2);
      assert.equal(at().top, foot - to + 1, name);
      const pieces = [(synchronized ? '\x1b[?2026h' : '') + first, second + page('b', 60), page('b', 120).split('\r\n').slice(60).join('\r\n') + (synchronized ? '\x1b[?2026l' : '')];
      for (const piece of split ? pieces : [pieces.join('')]) {
        await write(piece);
        if (split && !synchronized) await sleep(REDRAW_QUIET + 30);
      }
      view.frames(2);
      assert.deepEqual(at(), { top: foot - to + 1, base: 121 - to }, name);
      assert.match(footText(), new RegExp(`^b line ${foot} `), name);
      assert.equal(follower.following(), false, name);
      if (!synchronized) await sleep(REDRAW_QUIET + 30);
      await write(page('c', 20));
      assert.deepEqual(at(), { top: foot - to + 1, base: 141 - to }, name + ', and is over');
    } finally { terminal.dispose(); }
  })());
  await Promise.all(cases);
});

test('A pane made taller while everything is printed again keeps the reader on the same line', async () => {
  for (const synchronized of [true, false]) {
    const { terminal, view, write, at, footText } = open(40, 24);
    try {
      await write(page('a', 120));
      terminal.scrollLines(-50);
      view.frames(1);
      await write((synchronized ? '\x1b[?2026h' : '') + clear + page('b', 100));
      terminal.resize(40, 48);
      await write(page('b', 120).split('\r\n').slice(100).join('\r\n') + (synchronized ? '\x1b[?2026l' : ''));
      view.frames(2);
      assert.match(footText(), /^b line 70 /);
      if (!synchronized) await sleep(REDRAW_QUIET + 30);
      const { top } = at();
      await write(page('c', 40));
      assert.equal(at().top, top);
    } finally { terminal.dispose(); }
  }
});

test('A reader with nothing but blank rows below, in a pane made taller, follows again once everything is printed again', async () => {
  const { terminal, view, follower, write, at } = open(40, 24);
  try {
    await write(page('a', 120));
    terminal.resize(40, 48);
    terminal.scrollLines(-2);
    view.frames(1);
    assert.equal(follower.following(), false);
    await write(reprint('b', 120));
    assert.deepEqual(at(), { top: 73, base: 73 });
    assert.equal(follower.following(), true);
  } finally { terminal.dispose(); }
});

test('Rows of spaces alone, at the foot of a pane made taller, are no text to keep the reader above', async () => {
  for (const synchronized of [true, false]) {
    const { terminal, view, write, at, footText } = open(40, 24);
    try {
      await write(page('a', 120));
      terminal.scrollLines(-50);
      view.frames(1);
      terminal.resize(40, 48);
      await write('\x1b[48;1H \x1b[40;1H' + ' '.repeat(40) + '\x1b[24;1H');
      await write((synchronized ? '\x1b[?2026h' : '') + clear + page('b', 120) + (synchronized ? '\x1b[?2026l' : ''));
      view.frames(2);
      assert.deepEqual(at(), { top: 23, base: 73 });
      assert.match(footText(), /^b line 70 /);
    } finally { terminal.dispose(); }
  }
});

test('An erase of the screen long before a redraw does not tell where the text ended', async () => {
  // What came after the erase, each leaving a blank screen under 120 lines or as many as were there.
  const blank = '\r\n'.repeat(24);
  const between = {
    'cleared from the page': async x => { x.terminal.clear(); x.follower.followAgain(); await x.write(page('b', 120) + blank); },
    'back at the bottom, and more printed': async x => { x.terminal.scrollToBottom(); await x.write(page('b', 120) + blank); },
    'more printed under the reader': async x => { await x.write(page('b', 120) + blank); },
    'blank rows printed alone': async x => { await x.write(blank); },
    'reset': async x => { await x.write('\x1bc' + page('b', 120) + blank); }
  };
  for (const scrollback of [10000, 300]) for (const [name, act] of Object.entries(between)) for (const order of [clear, '\x1b[H\x1b[2J\x1b[3J']) {
    const x = open(40, 24, { scrollback });
    const { terminal, view, follower, write, at } = x;
    try {
      await write(page('a', 500));
      terminal.scrollLines(-10);
      await write('\x1b[H\x1b[2J');
      await act(x);
      terminal.scrollToBottom();
      terminal.scrollLines(-50);
      view.frames(1);
      const before = at();
      assert.equal(before.base - before.top, 50, name);
      // The same text again: everything the terminal holds, its blank rows too.
      const buffer = terminal.buffer.active;
      const rows = Array.from({ length: buffer.length }, (_, i) => buffer.getLine(i).translateToString(true));
      await write('\x1b[?2026h' + order + rows.join('\r\n') + '\x1b[?2026l');
      view.frames(2);
      assert.deepEqual(at(), before, `${name}, scrollback ${scrollback}`);
      assert.equal(follower.following(), false, name);
    } finally { terminal.dispose(); }
  }
});

test('The screen erased in one write and the scrollback cleared in a later one, with a resize or an erase between, are one clear', async () => {
  const between = {
    'nothing': async () => undefined,
    'made shorter': async ({ terminal }) => terminal.resize(40, 12),
    'made taller': async ({ terminal }) => terminal.resize(40, 48),
    'erased again': async ({ write }) => write('\x1b[2J')
  };
  for (const home of ['', '\x1b[H']) for (const [name, act] of Object.entries(between)) {
    const x = open(40, 24);
    const { terminal, view, write, footText } = x;
    try {
      await write(page('a', 120));
      terminal.scrollLines(-50);
      view.frames(1);
      await write('\x1b[?2026h' + home + '\x1b[2J');
      await act(x);
      await write('\x1b[3J\x1b[H' + page('b', 120) + '\x1b[?2026l');
      view.frames(2);
      assert.match(footText(), /^b line 70 /, name + (home ? ', home first' : ''));
    } finally { terminal.dispose(); }
  }
});
