import xterm from '@xterm/xterm';
import assert from 'node:assert/strict';
import test from 'node:test';
import { connectInput, hasOwnScreen, insertWhenParsed, keepSnapshots, MESSAGE_LIMIT, trackFindSelection, trackPointer, unsentText, verificationKeyCode, watchOwnColors, withinLimit } from './input.ts';

test('Synthetic key codes distinguish the number row, keypad and arrows', () => {
  assert.equal(verificationKeyCode('1', 'Numpad1'), 97);
  assert.equal(verificationKeyCode('1', 'Digit1'), 49);
  assert.equal(verificationKeyCode('!', 'Digit1'), 49);
  assert.deepEqual(['ArrowLeft', 'ArrowUp', 'ArrowRight', 'ArrowDown'].map(key => verificationKeyCode(key)), [37, 38, 39, 40]);
});

test('Colors a program sets for text and background are its own until it takes both back, and a question sets none', () => {
  const handlers = new Map();
  let own = false;
  watchOwnColors({ parser: { registerOscHandler: (code, handler) => handlers.set(code, handler) } }, now => { own = now; });
  const after = (code, data) => { assert.equal(handlers.get(code)(data), false); return own; };
  assert.deepEqual([after(10, '?'), after(11, '?'), after(10, '?;?')], [false, false, false]);
  assert.deepEqual([after(11, 'rgb:00/00/00'), after(10, '#ffffff'), after(111, ''), after(110, '')], [true, true, true, false]);
  // The background's part after the text's, and the cursor's after both.
  assert.deepEqual([after(10, '?;#000000'), after(110, ''), after(111, '')], [true, true, false]);
  assert.deepEqual([after(11, '?;#000000'), after(10, '?;?;#000000')], [false, false]);
});

test('Input a mouse button made says so, and only a paste or a drop says it is one', () => {
  let data;
  const messages = [];
  const paste = connectInput({
    _core: { coreService: { onUserInput() {} } },
    onData(callback) { data = callback; },
    onKey() {},
    paste(text) { data(text); }
  }, message => messages.push(message));
  try {
    globalThis.window = { event: { type: 'mouseup' } };
    data('\x1b[C');
  } finally { delete globalThis.window; }
  paste('pasted');
  paste('dropped', true);
  data('a');
  assert.deepEqual(messages.map(m => [m.data, m.button, m.source]),
    [['\x1b[C', true, undefined], ['pasted', false, 'paste'], ['dropped', false, 'drop'], ['a', false, undefined]]);
});

test('Input says whether a key press sent it', () => {
  let data;
  const messages = [];
  connectInput({
    _core: { coreService: { onUserInput() {} } },
    onData(callback) { data = callback; },
    onKey() {}
  }, message => messages.push(message));
  try {
    for (const type of ['keydown', 'keypress', 'wheel', 'mouseup', 'input', undefined]) {
      globalThis.window = { event: type && { type } };
      data('\x1b[A');
    }
  } finally { delete globalThis.window; }
  assert.deepEqual(messages.map(m => m.key), [true, true, false, false, false, false]);
});

test('Only a key sent to the program uses up the focusing click', t => {
  const listeners = {};
  const textarea = {};
  const messages = [];
  let onKey;
  globalThis.Node = class {};
  globalThis.window = { addEventListener(type, listener) { listeners[type] = listener; } };
  globalThis.document = { hasFocus: () => true, activeElement: textarea };
  t.after(() => { delete globalThis.window; delete globalThis.document; delete globalThis.Node; });
  const press = { target: new Node(), button: 0, clientX: 5, clientY: 5 };
  trackPointer({
    textarea, element: { contains: target => target === press.target },
    focus() {}, onKey(listener) { onKey = listener; }
  }, message => messages.push(message));

  const click = () => {
    listeners.mousedown(press);
    listeners.mouseup(press);
    return messages.shift().focusing;
  };
  listeners.keydown?.({ key: 'Control', ctrlKey: true });
  assert.equal(click(), true);
  assert.equal(click(), false);
  listeners.blur();
  const copy = { key: 'c', ctrlKey: true };
  listeners.keydown?.(copy); // Copying a selection stops before xterm emits onKey.
  assert.equal(click(), true);
  listeners.blur();
  onKey({ key: '\x03', domEvent: copy }); // Without a selection Ctrl+C reaches the program.
  assert.equal(click(), false);
});

for (const [name, core] of [['missing', undefined], ['throwing', { coreService: { onUserInput() { throw Error(); } } }]]) {
  test('Input still reaches the host with a ' + name + ' source hook', () => {
    let data, key;
    const messages = [];
    connectInput({
      _core: core,
      onData(callback) { data = callback; },
      onKey(callback) { key = callback; }
    }, message => messages.push(message));
    assert.equal(messages.shift().type, 'renderer-warning');
    data('a');
    data('\x1b[1;1R');
    data('\r'); // Pasted newline
    key({ key: '\r', domEvent: { key: 'Enter', shiftKey: true } });
    data('\r');
    key({ key: '\r', domEvent: { key: 'Enter' } });
    data('\r');
    assert.deepEqual(messages.map(m => m.data), ['a', '\x1b[1;1R', '\r', '\r', '\r']);
    assert.ok(messages.every(m => m.type === 'input' && m.fromUser));
    assert.deepEqual(messages.map(m => m.enter), [false, false, false, false, true]);
    messages.length = 0;
    data('\x1b[I');
    data('\x1b[O');
    assert.deepEqual(messages.map(m => [m.data, m.fromUser]), [['\x1b[I', false], ['\x1b[O', false]]);
  });
}

test('The installed xterm marks no focus report or query reply as user input', async () => {
  const terminal = new xterm.Terminal();
  const messages = [];
  try {
    connectInput(terminal, message => messages.push(message));
    // A key just before must not lend its origin to the reports after it.
    terminal.input('a', true);
    // Focus reporting on (which reports the focus at once), then device attributes, status, cursor, mode and setting queries.
    await new Promise(done => terminal.write('\x1b[?1004h\x1b[c\x1b[>c\x1b[5n\x1b[6n\x1b[?2004$p\x1bP$qm\x1b\\', done));
    const [key, ...reports] = messages;
    assert.deepEqual([key.data, key.fromUser], ['a', true]);
    // Only the key is an Enter: a carriage return handed to xterm is input like any other.
    terminal.input('\r', true);
    const typed = messages.pop();
    assert.deepEqual([typed.data, typed.fromUser, typed.enter], ['\r', true, false]);
    assert.equal(reports[0].data, '\x1b[O');
    assert.equal(reports.length, 7);
    assert.deepEqual(reports.filter(m => m.fromUser), []);
  } finally {
    terminal.dispose();
  }
});

test('An answer about the colors is left to the host, unless it was typed, and nothing else is', () => {
  let data, user;
  const messages = [];
  connectInput({
    _core: { coreService: { onUserInput(callback) { user = callback; } } },
    onData(callback) { data = callback; },
    onKey() {}
  }, message => messages.push(message.data));
  const [text, background] = ['\x1b]10;rgb:e3e3/ebeb/f0f0\x1b\\', '\x1b]11;rgb:0101/1717/2626\x1b\\'];
  data(text);
  data(background);
  assert.deepEqual(messages, []);
  const others = ['\x1b]12;rgb:0101/1717/2626\x1b\\', '\x1b]4;1;rgb:0101/1717/2626\x1b\\', '\x1b[1;1R', '\x1b[I', background + 'a'];
  others.forEach(other => data(other));
  user();
  data(background);
  assert.deepEqual(messages, [...others, background]);
});

test('Text put in a prompt has no line break a program without bracketed pastes would take for Enter', async () => {
  const terminal = new xterm.Terminal();
  try {
    const text = 'Second opinion:\r\rIt races.\r  Use a lock.\r\r';
    assert.equal(terminal.modes.bracketedPasteMode, false);
    assert.equal(unsentText(text, terminal.modes.bracketedPasteMode), 'Second opinion: It races. Use a lock.');
    await new Promise(done => terminal.write('\x1b[?2004h', done));
    assert.equal(terminal.modes.bracketedPasteMode, true);
    // The blank line at its end is there for what is typed next, and goes in between the marks of the paste, where it is no Enter.
    assert.equal(unsentText(text, terminal.modes.bracketedPasteMode), text);
    const sent = [];
    // A paste empties the box the page has for it.
    terminal._core.textarea = {};
    terminal.onData(data => sent.push(data));
    connectInput(terminal, () => {})(unsentText(text, terminal.modes.bracketedPasteMode));
    assert.deepEqual(sent, ['\x1b[200~' + text + '\x1b[201~']);
  } finally {
    terminal.dispose();
  }
});

test('A tab in text put in a prompt is a space where the program would take it for a completion', () => {
  assert.equal(unsentText('if a:\r\treturn\tb', false), 'if a: return b');
  assert.equal(unsentText('a\tb', false), 'a b');
  // No line break of any kind is left there, wherever it stands.
  for (const text of ['a\r', 'a\r\r', 'a\n\n', 'a\r\n\t', '\r\ra', '\r\r']) assert.doesNotMatch(unsentText(text, false), /[\r\n]/);
  assert.equal(unsentText('a\tb', true), 'a\tb');
});

test('Text to be kept as it is goes in whole as a bracketed paste, or not at all', async () => {
  const terminal = new xterm.Terminal({ allowProposedApi: true });
  const messages = [];
  terminal._core.textarea = {};
  const paste = connectInput(terminal, message => messages.push(message));
  const insert = (text, options = {}) => new Promise(done => insertWhenParsed(terminal, paste, { text, onOwnScreen: false, onlyPaste: false, probe: false, ...options },
    outcome => done([outcome, messages.splice(0).map(message => message.data)])));
  const code = '  if a:\r\treturn b\r\r    done';
  try {
    // No bracketed pastes: a line break or a tab refuses it all, and one line goes in as it is.
    for (const text of [code, 'a\rb', 'a\nb', 'a\r', 'a\tb']) assert.deepEqual(await insert(text), ['no-paste', []]);
    assert.deepEqual(await insert('  one line  '), ['inserted', ['  one line  ']]);
    assert.deepEqual(await insert('one line', { onlyPaste: true }), ['no-paste', []]);
    terminal.write('\x1b[?2004h');
    for (const text of [code, 'one line', 'a\tb']) assert.deepEqual(await insert(text), ['inserted', ['\x1b[200~' + text + '\x1b[201~']]);
    // A probe puts nothing in.
    assert.deepEqual(await insert(code, { probe: true, onlyPaste: true }), ['ready', []]);
    // On a screen of its own only where that is asked for.
    assert.deepEqual(await insert(code, { onOwnScreen: true }), ['no-screen', []]);
    terminal.write('\x1b[?1049h');
    assert.deepEqual(await insert(code, { onOwnScreen: true }), ['inserted', ['\x1b[200~' + code + '\x1b[201~']]);
    terminal.write('\x1b[?2004l');
    assert.deepEqual([await insert(code), await insert('one line', { onOwnScreen: true })], [['no-paste', []], ['no-screen', []]]);
  } finally {
    terminal.dispose();
  }
});

test('Text is judged by all the output given before it, however much waits to be parsed', async () => {
  const terminal = new xterm.Terminal({ allowProposedApi: true });
  const pasted = [];
  const insert = onOwnScreen => new Promise(done => insertWhenParsed(terminal, text => pasted.push(text), { text: 'a\rb', onOwnScreen, onlyPaste: false, probe: false }, done));
  // As a tab started in the background is given its output: many pieces at once, none parsed yet.
  const replay = last => { for (let i = 0; i < 200; i++) terminal.write(('line ' + i + ' ').repeat(400) + '\r\n'); terminal.write(last); };
  try {
    await new Promise(done => terminal.write('\x1b[?2004h\x1b[?1049h', done));
    replay('\x1b[?2004l');
    // What the terminal says of itself is still of before the replay; the insert goes by what is after it.
    assert.equal(terminal.modes.bracketedPasteMode, true);
    assert.equal(await insert(false), 'no-paste');
    replay('\x1b[?2004h\x1b[?1049l');
    assert.equal(terminal.buffer.active.type, 'alternate');
    assert.equal(await insert(true), 'no-screen');
    assert.deepEqual(pasted, []);
    replay('\x1b[?1049h');
    assert.equal(await insert(true), 'inserted');
    assert.deepEqual(pasted, ['a\rb']);
  } finally {
    terminal.dispose();
  }
});

test('Text kept as it is is told of as one paste of the user\'s, with no Enter, under the id of its insert alone', async () => {
  const terminal = new xterm.Terminal();
  const messages = [];
  terminal._core.textarea = {};
  try {
    const paste = connectInput(terminal, message => messages.push(message));
    terminal.write('\x1b[?2004h');
    const outcome = await new Promise(done => insertWhenParsed(terminal, text => paste(text, false, 'seven'), { text: 'a\rb', onOwnScreen: false, onlyPaste: false, probe: false }, done));
    assert.equal(outcome, 'inserted');
    paste('pasted');
    terminal.input('k');
    assert.deepEqual(messages.map(m => [m.fromUser, m.enter, m.source, m.insert]), [[true, false, 'paste', 'seven'], [true, false, 'paste', undefined], [true, false, undefined, undefined]]);
  } finally {
    terminal.dispose();
  }
});

// xterm makes its selection only on a page, so the parts of it the tracking goes by stand in here, as SelectionService has them.
function selecting() {
  let selected = '';
  const heard = [];
  return {
    onSelectionChange: listener => { heard.push(listener); },
    hasSelection: () => selected !== '',
    getSelection: () => selected,
    clearSelection() { selected = ''; heard.forEach(listener => listener()); },
    select(text) { if (text === selected) return; selected = text; heard.forEach(listener => listener()); }
  };
}

test('A match find has selected is no pick of the user\'s, nor once the query is erased or the text has moved', () => {
  const terminal = selecting();
  const find = trackFindSelection(terminal);
  terminal.select('match');
  find.found();
  // Neither a new width nor old lines leaving the scrollback tells of a change: it is find's as long as it stands.
  assert.deepEqual([find.holds(), find.picked()], [true, '']);
  // The query erased, with find left open.
  find.release();
  assert.deepEqual([find.holds(), terminal.hasSelection(), find.picked()], [false, false, '']);
  // A search that found nothing holds nothing.
  find.found();
  assert.equal(find.holds(), false);
});

test('A copy key takes the user\'s selection and never find\'s match, which stays', () => {
  const terminal = selecting();
  const find = trackFindSelection(terminal);
  assert.equal(find.copy(), '');
  terminal.select('match');
  find.found();
  assert.deepEqual([find.copy(), terminal.getSelection(), find.holds()], ['', 'match', true]);
  terminal.select('mine');
  assert.deepEqual([find.copy(), terminal.getSelection()], ['mine', '']);
});

test('A selection too large to be copied stays, and one just within the limit goes with its copy', () => {
  const terminal = selecting();
  const find = trackFindSelection(terminal);
  const room = MESSAGE_LIMIT - JSON.stringify({ type: 'shortcut', name: 'copy', text: '' }).length;
  terminal.select('x'.repeat(room + 1));
  assert.equal(find.copy().length, room + 1);
  assert.equal(terminal.getSelection().length, room + 1);
  terminal.select('x'.repeat(room));
  assert.equal(find.copy().length, room);
  assert.equal(terminal.getSelection(), '');
});

test('Text the host would not take is told of without the text, whether pasted, dropped or copied', () => {
  const input = { type: 'input', fromUser: true, enter: false, wheel: false, button: false, key: false };
  const of = {
    paste: text => ({ ...input, source: 'paste', data: text }),
    drop: text => ({ ...input, source: 'drop', data: text }),
    page: text => ({ type: 'drop', text }),
    copy: text => ({ type: 'shortcut', name: 'copy', text })
  };
  for (const [kind, message] of Object.entries(of)) {
    // As the host measures it: by its JSON, where a line break is two characters and an escape six.
    for (const character of ['x', '\r', '\x1b', '✓']) {
      const size = JSON.stringify(character).length - 2;
      const most = Math.floor((MESSAGE_LIMIT - JSON.stringify(message('')).length) / size);
      const taken = message(character.repeat(most));
      assert.ok(JSON.stringify(taken).length <= MESSAGE_LIMIT);
      assert.equal(withinLimit(taken), taken);
      assert.deepEqual(withinLimit(message(character.repeat(most + 1))), { type: 'too-large', copy: kind === 'copy' });
    }
  }
});

test('Everything else goes to the host as it is', () => {
  const long = 'x'.repeat(MESSAGE_LIMIT + 1);
  for (const message of [{ type: 'output-ack' }, { type: 'shortcut', name: 'paste' }, { type: 'input', data: 'a', fromUser: true, source: undefined },
    // insert-result tells what became of an insert.
    { type: 'input', data: long, source: 'paste', insert: 'id' }, { type: 'program-copy', text: long }]) assert.equal(withinLimit(message), message);
});

test('A selection the user makes while find is open is theirs, one of just the match too', () => {
  const terminal = selecting();
  const find = trackFindSelection(terminal);
  terminal.select('match');
  find.found();
  terminal.select('mine');
  assert.equal(find.holds(), false);
  find.release();
  assert.equal(terminal.getSelection(), 'mine');
  // The press takes find's away, so the same word selected by a double-click is a change.
  terminal.select('match');
  find.found();
  find.release();
  terminal.select('match');
  assert.deepEqual([find.holds(), terminal.getSelection()], [false, 'match']);
});

test('A long selection is kept as the right-click found it, for one fetch and until the next right-click', () => {
  const snapshots = keepSnapshots(4);
  assert.deepEqual(snapshots.of(''), { hasSelection: false });
  assert.deepEqual(snapshots.of('four'), { hasSelection: true, selection: 'four' });
  const first = snapshots.of('longer');
  assert.deepEqual(first, { hasSelection: true, snapshot: 3 });
  assert.deepEqual([snapshots.take(first.snapshot), snapshots.take(first.snapshot)], ['longer', null]);
  const second = snapshots.of('second');
  const third = snapshots.of('another');
  assert.deepEqual([snapshots.take(second.snapshot), snapshots.take(third.snapshot)], [null, 'another']);
  const fourth = snapshots.of('fourth');
  snapshots.of('');
  assert.equal(snapshots.take(fourth.snapshot), null);
});

test('A screen of the program\'s own is one that takes pastes, and is no proof of a prompt', async () => {
  const terminal = new xterm.Terminal({ allowProposedApi: true });
  const after = async data => { await new Promise(done => terminal.write(data, done)); return hasOwnScreen(terminal); };
  try {
    assert.deepEqual([hasOwnScreen(terminal), await after('\x1b[?2004h'), await after('\x1b[?1049h')], [false, false, true]);
    // The same on an empty screen as on a sign-in, so nothing is typed on its account alone.
    assert.deepEqual([await after('Sign in to continue'), await after('\x1b[?2004l')], [true, false]);
  } finally {
    terminal.dispose();
  }
});

test('The installed xterm distinguishes user input from identical cursor reply bytes', async () => {
  const terminal = new xterm.Terminal();
  const messages = [];
  try {
    connectInput(terminal, message => messages.push(message));
    terminal.input('\x1b[1;1R', true);
    await new Promise(done => terminal.write('\x1b[6n', done));
    assert.deepEqual(messages.map(m => [m.data, m.fromUser]), [['\x1b[1;1R', true], ['\x1b[1;1R', false]]);
  } finally {
    terminal.dispose();
  }
});
