import xterm from '@xterm/xterm';
import assert from 'node:assert/strict';
import test from 'node:test';
import { changesCells, followScreen } from './appearance.ts';

test('A new background opacity alone refits nothing', () => {
  assert.equal(changesCells({ backgroundOpacity: 1 }), false);
  assert.equal(changesCells({ backgroundOpacity: 0.7 }), false);
});

test('Colors alone refit nothing', () => {
  assert.equal(changesCells({ searchMatch: '#264f78', searchActive: '#4cc2ff', minimumContrast: 7 }), false);
});

test('A font or its size refits, with an opacity beside it too', () => {
  assert.equal(changesCells({ fontSize: 16 }), true);
  assert.equal(changesCells({ fontFamily: 'Consolas' }), true);
  assert.equal(changesCells({ fontFamily: 'Consolas', fontSize: 14, scrollback: 10000, backgroundOpacity: 0.7 }), true);
});

// The installed xterm reads what the program writes; its screen is painted from its own color events, as its theme service does,
// in the form the browser gives a color back in.
const THEME = '#141414';
const pane = (alpha = 1) => {
  const terminal = new xterm.Terminal({ allowProposedApi: true });
  const screen = { backgroundColor: THEME };
  const state = { alpha, page: null, own: [] };
  const match = followScreen(screen, {
    seeThrough: () => state.alpha < 1, theme: () => THEME, taken: color => { state.page = color; }, own: color => state.own.push(color)
  });
  terminal._core._inputHandler.onColor(events => {
    for (const { type, index, color } of events) {
      if (index !== 257 || type === 0) continue;
      screen.backgroundColor = type === 1 ? `rgb(${color.join(', ')})` : THEME;
      match();
      match(); // The observer hears of the follower's own change too.
    }
  });
  match();
  return { screen, state, match, write: data => new Promise(done => terminal.write(data, done)) };
};

test('A background a program sets (OSC 11) is told once, and its end (OSC 111) too', async () => {
  const { screen, state, write } = pane();
  assert.deepEqual(state.own, []);
  await write('\x1b]11;?\x07');
  assert.deepEqual(state.own, []);
  await write('\x1b]11;rgb:20/30/40\x1b\\');
  await write('\x1b]11;#203040\x07');
  assert.deepEqual(state.own, ['#203040']);
  assert.equal(screen.backgroundColor, 'rgb(32, 48, 64)');
  await write('\x1b]111\x07');
  assert.deepEqual(state.own, ['#203040', null]);
});

test('At a reduced opacity the program\'s background is told as it is solid, while the screen is left clear', async () => {
  const { screen, state, write } = pane(0.7);
  assert.deepEqual([screen.backgroundColor, state.page, state.own], ['transparent', THEME, []]);
  await write('\x1b]11;#203040\x07');
  assert.deepEqual([screen.backgroundColor, state.page, state.own], ['transparent', 'rgb(32, 48, 64)', ['#203040']]);
  await write('\x1b]111\x07');
  assert.deepEqual([screen.backgroundColor, state.page, state.own], ['transparent', THEME, ['#203040', null]]);
});

test('A program\'s background lasts through a change of opacity either way, and is not told again', async () => {
  const { screen, state, match, write } = pane(0.7);
  await write('\x1b]11;#203040\x07');
  state.alpha = 1; match();
  assert.equal(screen.backgroundColor, 'rgb(32, 48, 64)');
  state.alpha = 0.5; match();
  assert.equal(screen.backgroundColor, 'transparent');
  assert.deepEqual(state.own, ['#203040']);
  state.alpha = 1; match();
  await write('\x1b]111\x07');
  assert.deepEqual(state.own, ['#203040', null]);
});
