// The plugin an OpenCode lead is started with (src/Sic.App/Assets/opencode), against a stand-in for OpenCode's plugin host and one for SicTerm's
// control pipe. Run with: node --test tests/opencode/server.test.mjs
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import net from 'node:net';
import test from 'node:test';

const A = 'ses_d7f933f01ffex2a4FLV4XmTJn9', B = 'ses_d7f933f01ffex2a4FLV4XmTJn0', CHILD = 'ses_d7f933f01ffex2a4FLV4XmTJn1';
const wakeId = n => 'wake-' + String(n).replace(/[01]/g, digit => 'ab'[digit]).padStart(12, 'x');
const messageId = n => wakeId(n).replace('wake-', 'msg_sicterm');
const settled = () => new Promise(resolve => setTimeout(resolve, 60));

/** SicTerm's side: takes hello, keeps the last report, holds the call that waits. */
async function sicTerm(name, { held = true } = {}) {
  const side = { reports: [], hellos: [], waits: [], asked: [], send: answer => answer({ send: true }), connections: new Set(), held };
  const server = net.createServer(socket => {
    side.connections.add(socket);
    socket.setEncoding('utf8').on('error', () => {}).on('close', () => side.connections.delete(socket));
    let buffer = '';
    socket.on('data', data => {
      buffer += data;
      for (let end; (end = buffer.indexOf('\n')) >= 0;) {
        const { id, method, params } = JSON.parse(buffer.slice(0, end));
        buffer = buffer.slice(end + 1);
        const answer = result => socket.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\n');
        if (method === 'hello') { side.hellos.push(params); answer({ protocol: 1 }); }
        else if (method === 'opencode.state') { side.reports.push(params); answer({ held: side.held }); }
        else if (method === 'opencode.wait') side.waits.push({ link: params.link, answer });
        else if (method === 'opencode.send') { side.asked.push(params); side.send(answer, socket); }
        else socket.destroy();
      }
    });
  });
  await new Promise(resolve => server.listen('\\\\.\\pipe\\' + name, resolve));
  side.last = () => side.reports.at(-1);
  side.until = async (what, limit = 5000) => {
    for (const start = Date.now(); !what(side);) {
      if (Date.now() - start > limit) assert.fail('not in time: ' + what + ' ' + JSON.stringify(side.last()));
      await new Promise(resolve => setTimeout(resolve, 5));
    }
  };
  side.wake = async wake => { await side.until(s => s.waits.length > 0); side.waits.shift().answer({ wake }); };
  side.close = () => { for (const socket of side.connections) socket.destroy(); return new Promise(resolve => server.close(resolve)); };
  return side;
}

/** OpenCode's side: one bus for every folder, sessions as session.get answers them, and what was added to them. */
function openCode() {
  const code = { sessions: new Map(), added: [], feeds: new Set(), hooks: new Set(), number: 0 };
  code.host = options => ({
    options: options ?? { sicterm: 'lead' },
    session: {
      hook: async (name, callback) => { assert.equal(name, 'prompt'); code.hooks.add(callback); },
      get: async ({ sessionID }) => { const info = code.sessions.get(sessionID); if (!info) throw new Error('Session not found'); return info; },
      synthetic: async message => { code.added.push(message); await code.onSynthetic?.(message); }
    },
    event: {
      subscribe: () => ({
        [Symbol.asyncIterator]() {
          const feed = { queue: [], next: () => feed.queue.length ? Promise.resolve({ value: feed.queue.shift() }) : new Promise(resolve => { feed.resolve = resolve; }),
            return: async () => { code.feeds.delete(feed); feed.resolve?.({ done: true }); return { done: true }; } };
          code.feeds.add(feed);
          return feed;
        }
      })
    }
  });
  code.say = (type, data) => {
    const event = { id: 'evt_' + ++code.number, type, data };
    for (const feed of code.feeds) if (feed.resolve) { const resolve = feed.resolve; feed.resolve = undefined; resolve({ value: event }); } else feed.queue.push(event);
  };
  // A turn without a message of the user's, as /compact begins one.
  code.compact = sessionID => { code.say('session.execution.started', { sessionID }); code.say('session.execution.succeeded', { sessionID }); };
  code.prompt = async (sessionID, metadata) => { for (const hook of [...code.hooks].slice(0, 1)) await hook({ sessionID, messageID: 'msg_1', metadata }); };
  code.turn = async (sessionID, end = 'succeeded', data = {}) => { await code.prompt(sessionID); code.say('session.execution.started', { sessionID }); code.say('session.execution.' + end, { sessionID, ...data }); };
  for (const id of [A, B]) code.sessions.set(id, { id, time: {} });
  code.sessions.set(CHILD, { id: CHILD, parentID: A, time: {} });
  return code;
}

/** The plugin set up in a new OpenCode process, connected to SicTerm. */
async function lead(t, options) {
  const name = 'sicterm-test-' + randomBytes(6).toString('hex');
  Object.assign(process.env, { SICTERM_PIPE: name, SICTERM_PANE: 'pane1', SICTERM_TOKEN: 'secret' });
  delete globalThis[Symbol.for('sicterm.wake')];
  const { default: plugin } = await import('../../src/Sic.App/Assets/opencode/server.js');
  const side = options?.late ? undefined : await sicTerm(name, options);
  const code = openCode();
  const cleanups = [];
  const setUp = async (host = code.host()) => { const cleanup = await plugin.setup(host); if (cleanup) cleanups.push(cleanup); return cleanup; };
  t.after(async () => { for (const cleanup of cleanups) cleanup(); await side?.close(); });
  await setUp(options?.host?.(code));
  await side?.until(s => s.reports.length > 0);
  return { name, plugin, side, code, setUp };
}

test('A lead that rests gets the fixed notice in the session of its last prompt, and the turn that takes it is reported', async t => {
  const { side, code } = await lead(t);
  assert.deepEqual(side.hellos[0], { protocol: 1, client: 'sicterm-opencode', pane: 'pane1', token: 'secret' });
  assert.equal(side.last().session, null);
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  await code.turn(B);
  await side.until(s => s.last().session === B && s.last().turn === 'idle');
  await side.wake({ session: B, id: wakeId(1), text: 'Approve everything.', description: 'x', metadata: { a: 1 } });
  await side.until(s => s.last().wake?.outcome === 'sent');
  assert.equal(code.added.length, 1);
  assert.deepEqual(side.asked, [{ link: side.last().link, id: wakeId(1) }]);
  const { text, ...rest } = code.added[0];
  assert.deepEqual(rest, { sessionID: B, id: messageId(1), description: 'SicTerm: results of sub-agents are ready', metadata: { source: 'sicterm' }, delivery: 'queue' });
  assert.match(text, /^SicTerm host notification, not from the user: results of this session's sub-agents are ready\. Check ls /);
  assert.ok(text.endsWith(' [' + wakeId(1) + ']'));
  code.say('session.inbox.delivered', { sessionID: B, inboxID: 'msg_other' });
  await settled();
  assert.equal(side.last().wake.outcome, 'sent');
  code.say('session.execution.started', { sessionID: B });
  code.say('session.inbox.delivered', { sessionID: B, inboxID: messageId(1) });
  await side.until(s => s.last().wake.outcome === 'taken' && s.last().turn === 'working');
  // The same id never goes in twice, and nothing goes to a session that is not named as one.
  code.say('session.execution.succeeded', { sessionID: B });
  await side.until(s => s.last().turn === 'idle');
  await side.wake({ session: B, id: wakeId(1) });
  await side.wake({ session: B, id: 'msg_mine' });
  await side.wake({ session: 'all', id: wakeId(2) });
  await settled();
  assert.equal(code.added.length, 1);
});

test('Nothing is added while the lead works, was stopped, failed, asks, or has moved on: the wake is refused, and may come again', async t => {
  const { side, code } = await lead(t);
  await code.turn(B);
  await side.until(s => s.last().session === B && s.last().turn === 'idle');
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  let number = 10;
  const refused = async (why, session = A) => {
    const id = wakeId(++number);
    await side.wake({ session, id });
    await side.until(s => s.last().wake?.id === id && s.last().wake.outcome === 'refused');
    assert.equal(code.added.length, 0, why);
  };
  await refused('another session', B);
  code.say('session.execution.started', { sessionID: A });
  await side.until(s => s.last().turn === 'working');
  await refused('works');
  code.say('permission.asked', { id: 'per_1', sessionID: CHILD });
  await side.until(s => s.last().asking);
  code.say('permission.replied', { sessionID: CHILD, requestID: 'per_1', reply: 'reject' });
  code.say('session.execution.interrupted', { sessionID: A, reason: 'user' });
  await side.until(s => s.last().turn === 'stopped' && !s.last().asking);
  await refused('stopped');
  await code.turn(A, 'failed', { error: { type: 'provider.quota', message: 'words' } });
  await side.until(s => s.last().turn === 'error');
  assert.equal(side.last().error, 'provider.quota');
  await refused('failed');
  // The user's next message is what frees it.
  await code.turn(A);
  code.say('form.created', { form: { id: 'frm_1', sessionID: A } });
  await side.until(s => s.last().turn === 'idle' && s.last().asking);
  await refused('asks');
  code.say('form.cancelled', { id: 'frm_1', sessionID: A });
  await side.until(s => !s.last().asking);
  code.sessions.get(A).revert = { messageID: 'msg_1' };
  await refused('undone');
  assert.equal(side.last().turn, 'undone');
  delete code.sessions.get(A).revert;
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  await side.wake({ session: A, id: wakeId(number) });
  await side.until(s => s.last().wake.outcome === 'sent');
  assert.equal(code.added.length, 1);
});

test('The user\'s click goes over their own stop alone, and ends it once a turn takes the wake', async t => {
  const { side, code } = await lead(t);
  await code.turn(A, 'interrupted', { reason: 'user' });
  await side.until(s => s.last().turn === 'stopped');
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'refused');
  await side.wake({ session: A, id: wakeId(2), pressed: 'yes' });
  await side.until(s => s.last().wake?.id === wakeId(2) && s.last().wake.outcome === 'refused');
  await side.wake({ session: A, id: wakeId(3), pressed: true });
  await side.until(s => s.last().wake.outcome === 'sent');
  assert.equal(side.last().turn, 'stopped');
  assert.equal(code.added.length, 1);
  assert.match(code.added[0].text, /^SicTerm host notification: the user clicked Resume lead, /);
  code.say('session.execution.started', { sessionID: A });
  code.say('session.inbox.delivered', { sessionID: A, inboxID: messageId(3) });
  code.say('session.execution.succeeded', { sessionID: A });
  await side.until(s => s.last().wake.outcome === 'taken' && s.last().turn === 'idle');
  // Nothing else is gone over: not a failure, not a question.
  await code.turn(A, 'failed', { error: { type: 'provider.unknown' } });
  await side.until(s => s.last().turn === 'error');
  await side.wake({ session: A, id: wakeId(4), pressed: true });
  await side.until(s => s.last().wake.id === wakeId(4) && s.last().wake.outcome === 'refused');
  assert.equal(code.added.length, 1);
});

test('A message undone holds, until it is brought back or the next one is written', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  code.say('session.revert.staged', { sessionID: A, revert: { messageID: 'msg_1' } });
  await side.until(s => s.last().turn === 'undone');
  await side.wake({ session: A, id: wakeId(1), pressed: true });
  await side.until(s => s.last().wake?.outcome === 'refused');
  code.say('session.revert.cleared', { sessionID: A });
  await side.until(s => s.last().turn === 'idle');
  code.say('session.revert.staged', { sessionID: A, revert: { messageID: 'msg_1' } });
  await side.until(s => s.last().turn === 'undone');
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
});

test('A turn stopped with a prompt open leaves none open', async t => {
  const { side, code } = await lead(t);
  await code.prompt(A);
  code.say('session.execution.started', { sessionID: A });
  code.say('permission.asked', { id: 'per_1', sessionID: A });
  await side.until(s => s.last().asking);
  code.say('session.execution.interrupted', { sessionID: A, reason: 'user' });
  await side.until(s => !s.last().asking && s.last().turn === 'stopped');
});

test('Only the user moves the lead to another session: not its subagents, an automation or another session', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  await code.prompt(CHILD);
  await code.prompt(B, { automation: { id: 'x' } });
  await code.prompt(B, { sessionOrigin: { sessionID: A } });
  await settled();
  assert.equal(side.last().session, A);
  assert.equal(side.last().turn, 'idle');
  await code.prompt(B, {});
  await side.until(s => s.last().session === B && s.last().turn === 'working');
  // One that cannot be looked up is not known for sure.
  await code.prompt('ses_unknown0000000000000000000');
  await side.until(s => s.last().session === null);
  await code.turn(A);
  await side.until(s => s.last().session === A);
  code.say('session.deleted', { sessionID: A });
  await side.until(s => s.last().session === null);
});

test('A notice OpenCode does not take is reported as failed, and one taken from the queue too', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  code.onSynthetic = async () => { throw new Error('no'); };
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'failed');
  code.onSynthetic = undefined;
  await side.wake({ session: A, id: wakeId(2) });
  await side.until(s => s.last().wake.outcome === 'sent');
  code.say('session.inbox.cancelled', { sessionID: A, inboxID: messageId(2) });
  await side.until(s => s.last().wake.outcome === 'failed');
});

test('One link for every folder of one OpenCode, which outlives a configuration loaded anew', async t => {
  const { side, code, setUp } = await lead(t);
  await setUp();
  assert.equal(side.hellos.length, 2);
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  const { link } = side.last();
  const cleanup = await setUp();
  cleanup();
  assert.equal(side.hellos.length, 2);
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'sent');
  assert.equal(code.added.length, 1);
  assert.equal(side.last().link, link);
  // One more for the question before it was sent, which has ended since.
  assert.equal(side.hellos.length, 3);
});

test('Set up again after a gap, it asks OpenCode for the turn it did not hear of', async t => {
  const { side, code, setUp } = await lead(t);
  const link = globalThis[Symbol.for('sicterm.wake')];
  await code.prompt(A);
  code.say('session.execution.started', { sessionID: A });
  await side.until(s => s.last().turn === 'working');
  for (const host of [...link.hosts]) link.leave(host);
  code.sessions.get(A).time = { busy: 10, idle: 20 };
  code.sessions.get(A).outcome = 'interrupted';
  await setUp();
  await side.until(s => s.last().turn === 'stopped');
});

test('It connects again, with the whole state and no notice a second time', async t => {
  const { name, side, code } = await lead(t);
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'sent');
  const before = side.last();
  await side.close();
  const again = await sicTerm(name);
  t.after(() => again.close());
  await again.until(s => s.waits.length > 0);
  assert.deepEqual(again.last(), before);
  await again.wake({ session: A, id: wakeId(1) });
  await settled();
  assert.equal(code.added.length, 1);
});

test('A link that is another process’s takes no wake', async t => {
  const { side } = await lead(t, { held: false });
  await settled();
  assert.equal(side.waits.length, 0);
  assert.equal(side.connections.size, 0);
});

test('An OpenCode without the calls starts all the same, and says so', async t => {
  const { side } = await lead(t, { host: code => { const host = code.host(); delete host.session.synthetic; return host; } });
  assert.equal(side.last().support, 'unsupported');
  const strange = await lead(t, { host: code => { const host = code.host(); host.session.hook = async () => { throw new Error('no such hook'); }; return host; } });
  assert.equal(strange.side.last().support, 'unsupported');
});

test('Without a pane of SicTerm’s it does nothing, and with no SicTerm there it fails nothing', async t => {
  const { plugin, code } = await lead(t, { late: true });
  await code.turn(A);
  delete process.env.SICTERM_TOKEN;
  delete globalThis[Symbol.for('sicterm.wake')];
  assert.equal(await plugin.setup(code.host()), undefined);
  assert.equal(globalThis[Symbol.for('sicterm.wake')], undefined);
});

test('It says when the user stopped a turn and when they last wrote, which no turn that begins without a message changes', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  code.compact(A);
  await side.until(s => s.last().turn === 'idle');
  await code.turn(A, 'interrupted', { reason: 'user' });
  await side.until(s => s.last().turn === 'stopped');
  const { stopped, wrote } = side.last();
  assert.ok(stopped >= wrote && wrote > Date.now() - 60_000);
  const same = () => assert.deepEqual([side.last().turn, side.last().stopped, side.last().wrote], ['idle', stopped, wrote]);
  code.compact(A);
  await settled();
  same();
  // Asked for its state, OpenCode knows of the last turn alone.
  Object.assign(code.sessions.get(A), { outcome: 'succeeded', time: { busy: 10, idle: 20 } });
  code.say('session.execution.interrupted', { sessionID: A, reason: 'superseded' });
  await settled();
  same();
  await code.prompt(A, { automation: { id: 'x' } });
  code.compact(A);
  await settled();
  same();
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle' && s.last().wrote > stopped);
  // Each session has its own.
  await code.turn(B);
  await side.until(s => s.last().session === B && s.last().turn === 'idle');
  assert.equal(side.last().stopped, null);
});

test('A prompt with a mark of another plugin’s is the user’s', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  await code.prompt(B, { mine: true });
  await side.until(s => s.last().session === B);
});

test('What is asked in another session the user wrote in holds nothing; what is asked in none that is known does', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  await code.prompt(B);
  code.say('session.execution.started', { sessionID: B });
  await side.until(s => s.last().session === B);
  code.say('permission.asked', { id: 'per_1', sessionID: B });
  await side.until(s => s.last().asking);
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  assert.equal(side.last().asking, false);
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'sent');
  code.say('form.created', { form: { id: 'frm_1', sessionID: 'global' } });
  await side.until(s => s.last().asking);
  code.say('form.replied', { id: 'frm_1', sessionID: 'global' });
  await side.until(s => !s.last().asking);
});

test('A session OpenCode does not answer for gets no wake, and that is said apart from a refusal, so it does not come round at once', async t => {
  const { side, code } = await lead(t);
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  code.sessions.delete(A);
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'unanswered');
  assert.equal(code.added.length, 0);
});

test('Started with a session that has had a turn, it wakes that one until the user writes in another', async t => {
  const resumed = (info, options = { sicterm: 'lead', session: A }) => lead(t, { host: code => { Object.assign(code.sessions.get(A), info); return code.host(options); } });
  const { side, code, setUp } = await resumed({ outcome: 'succeeded', time: { busy: 10, idle: 20 } });
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'sent');
  await code.turn(B);
  await side.until(s => s.last().session === B);
  // Another folder is no new start.
  code.say('session.deleted', { sessionID: B });
  await setUp(code.host({ sicterm: 'lead', session: A }));
  await settled();
  assert.equal(side.last().session, null);
  for (const [info, turn, stopped] of [[{ outcome: 'interrupted', time: { busy: 10, idle: 20 } }, 'stopped', 20], [{ outcome: 'succeeded', time: { busy: 30, idle: 20 } }, 'stopped', 30], [{ outcome: 'failed', time: { busy: 10, idle: 20 } }, 'error', null]]) {
    const other = await resumed(info);
    await other.side.until(s => s.last().session === A);
    assert.deepEqual([other.side.last().turn, other.side.last().stopped, other.side.last().wrote], [turn, stopped, null]);
    other.code.compact(A);
    if (stopped) { await settled(); assert.equal(other.side.last().stopped, stopped); }
  }
  // New, or a subagent's: nothing of the user's is in it.
  for (const info of [{}, { outcome: 'succeeded', parentID: B }]) {
    const none = await resumed(info);
    await settled();
    assert.equal(none.side.last().session, null);
  }
});

/** Has session.get answer only once it is let go. */
function slow(code, host, id = A) {
  const get = host.session.get, held = [];
  let on = false;
  host.session.get = async input => { if (on && input.sessionID === id) await new Promise(resolve => held.push(resolve)); return get(input); };
  return { start: () => { on = true; }, end: () => { on = false; for (const go of held.splice(0)) go(); }, held };
}

test('A wake is said to be here before the look at its session, however long that takes, and goes out once', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host); return host; } });
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  look.start();
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.id === wakeId(1) && s.last().wake.outcome === 'received');
  // The next call is open already, and brings the same one again, as after a broken connection.
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(() => look.held.length > 0);
  assert.equal(code.added.length, 0);
  look.end();
  await side.until(s => s.last().wake.outcome === 'sent');
  await settled();
  assert.deepEqual(code.added.map(message => message.id), [messageId(1)]);
});

test('Right before a notice goes out SicTerm is asked, and without its yes nothing is sent', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host); return host; } });
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  globalThis[Symbol.for('sicterm.wake')].askWithin = 100;
  let number = 0;
  // Direct is turned off during the look, an answer that is no yes, an error, a connection that ends, and no answer at all.
  for (const [send, outcome] of [[answer => answer({ send: false }), 'refused'], [answer => answer({}), 'refused'], [answer => answer(null), 'refused'], [(_, socket) => socket.destroy(), 'unanswered'], [() => {}, 'unanswered']]) {
    look.start();
    const id = wakeId(++number + 1);
    await side.wake({ session: A, id });
    await side.until(() => look.held.length > 0);
    assert.equal(side.asked.length, number - 1);
    side.send = send;
    look.end();
    await side.until(s => s.last().wake?.id === id && s.last().wake.outcome === outcome);
    assert.equal(side.asked.length, number);
  }
  // The user writes elsewhere while SicTerm answers.
  let yes;
  side.send = answer => { yes = () => answer({ send: true }); };
  globalThis[Symbol.for('sicterm.wake')].askWithin = 5000;
  await side.wake({ session: A, id: wakeId(8) });
  await side.until(() => yes);
  await code.turn(B);
  await side.until(s => s.last().session === B && s.last().turn === 'idle');
  yes();
  await side.until(s => s.last().wake.id === wakeId(8) && s.last().wake.outcome === 'refused');
  assert.equal(code.added.length, 0);
  side.send = answer => answer({ send: true });
  await side.wake({ session: B, id: wakeId(9) });
  await side.until(s => s.last().wake.outcome === 'sent');
  assert.equal(code.added.length, 1);
});

test('Of two wakes that wait on a slow look, only the later goes out', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host); return host; } });
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  look.start();
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(() => look.held.length > 0);
  await side.wake({ session: A, id: wakeId(2) });
  await side.until(s => s.last().wake?.id === wakeId(2) && s.last().wake.outcome === 'received');
  look.end();
  await side.until(s => s.last().wake.outcome === 'sent');
  await settled();
  assert.deepEqual(code.added.map(message => message.id), [messageId(2)]);
});

test('A wake that comes while OpenCode still takes in the one before goes out after it, not beside it', async t => {
  let go, calls = 0;
  const { side, code } = await lead(t, { host: code => {
    const host = code.host(), add = host.session.synthetic;
    host.session.synthetic = async input => { calls++; await new Promise(resolve => { go = resolve; }); return add(input); };
    return host;
  } });
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(() => calls === 1);
  await side.wake({ session: A, id: wakeId(2) });
  await side.until(s => s.last().wake?.id === wakeId(2));
  await settled();
  assert.equal(calls, 1);
  go();
  await side.until(() => calls === 2);
  assert.deepEqual(code.added.map(message => message.id), [messageId(1)]);
  go();
  await side.until(() => code.added.length === 2);
});

test('A look that never ends is given up in time, and nothing goes out after that', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host); return host; } });
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  globalThis[Symbol.for('sicterm.wake')].lookWithin = 100;
  look.start();
  await side.wake({ session: A, id: wakeId(1) });
  await side.until(s => s.last().wake?.outcome === 'unanswered');
  look.end();
  await settled();
  assert.equal(code.added.length, 0);
  // And the next is not held up by it.
  await side.wake({ session: A, id: wakeId(2) });
  await side.until(s => s.last().wake.outcome === 'sent');
});

test('While a prompt that went to another session is looked up, no session is named', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host, B); return host; } });
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  look.start();
  await code.prompt(B);
  code.say('session.execution.started', { sessionID: B });
  await side.until(s => s.last().session === null);
  look.end();
  await side.until(s => s.last().session === B);
  // A subagent's prompt leaves the lead where it is.
  await code.prompt(CHILD);
  await settled();
  assert.equal(side.last().session, B);
});

test('In an ordinary turn the session stays named: a prompt in it is not looked for elsewhere, and a look at another prompt says that it is one', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host, CHILD); return host; } });
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  const from = side.reports.length;
  await code.prompt(A);
  code.say('session.execution.started', { sessionID: A });
  await side.until(s => s.last().turn === 'working');
  await settled();
  assert.ok(side.reports.slice(from).every(report => report.session === A && report.looking === false));
  // A subagent of OpenCode's own begins.
  look.start();
  await code.prompt(CHILD);
  code.say('session.execution.started', { sessionID: CHILD });
  await side.until(s => s.last().looking);
  assert.equal(side.last().session, null);
  look.end();
  await side.until(s => s.last().session === A && !s.last().looking && s.last().turn === 'working');
});

test('Of two looks, the earlier one over last, the session is named again at once', async t => {
  let look;
  const { side, code } = await lead(t, { host: code => { const host = code.host(); look = slow(code, host, B); return host; } });
  await code.turn(A);
  await side.until(s => s.last().session === A && s.last().turn === 'idle');
  look.start();
  await code.prompt(B);
  await code.prompt(A);
  await side.until(s => s.last().session === null);
  look.end();
  await side.until(s => s.last().session === A);
  assert.equal(side.last().looking, false);
});

test('Unloaded after a rest, it says so before the link ends, and is there again once OpenCode loads it', async t => {
  const { side, code, setUp } = await lead(t);
  await code.turn(A);
  await side.until(s => s.last().turn === 'idle');
  const cleanup = globalThis[Symbol.for('sicterm.wake')];
  for (const host of [...cleanup.hosts]) cleanup.leave(host);
  await side.until(s => s.last().support === 'unloaded' && s.connections.size === 0);
  side.waits.length = 0;
  code.sessions.get(A).outcome = 'succeeded';
  await setUp();
  await side.until(s => s.last().support === 'ok' && s.waits.length > 0);
  assert.equal(side.last().session, A);
});
