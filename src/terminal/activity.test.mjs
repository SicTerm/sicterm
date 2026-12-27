import assert from 'node:assert/strict';
import test from 'node:test';
import { ACTIVITY_EVERY, isSend, reportActivity } from './activity.ts';

// A clock moved by hand, which runs what is due as it passes.
const page = (start = 10_000) => {
  let time = start;
  const timers = [];
  const reports = [];
  const { output, sent } = reportActivity(report => reports.push({ at: time - start, ...report }), () => time, (run, delay) => timers.push({ due: time + delay, run }));
  const to = at => {
    for (const timer of timers.splice(0).sort((a, b) => a.due - b.due)) {
      if (timer.due > start + at) { timers.push(timer); continue; }
      time = timer.due;
      timer.run();
    }
    time = start + at;
  };
  return { output, sent, reports, to };
};
const report = (at, age, replay, earlier = []) => ({ at, type: 'activity', age, replay, earlier });

test('A burst reports at its start and once at its end, dated by its latest output', () => {
  const { output, reports, to } = page();
  output(false);
  to(20); output(false);
  to(100); output(false);
  to(2000);
  assert.deepEqual(reports, [report(0, 0, false), report(ACTIVITY_EVERY, 650, false)]);
});

test('Output kept while there was no page is reported as a replay, and what the program writes after it is not', () => {
  const { output, reports, to } = page();
  output(true); output(true); output(true);
  to(2000);
  assert.deepEqual(reports, [report(0, 0, true), report(ACTIVITY_EVERY, 750, true)]);
  output(false);
  assert.deepEqual(reports.at(-1), report(2000, 0, false));
});

test('Output that comes in the window of a replay is reported as itself', () => {
  const { output, reports, to } = page();
  output(true); output(true);
  to(300); output(false);
  to(2000);
  assert.deepEqual(reports, [report(0, 0, true), report(ACTIVITY_EVERY, 450, false)]);
});

test('A page that has only just loaded reports a replay when its first window ends', () => {
  const { output, reports, to } = page(200);
  output(true);
  assert.deepEqual(reports, []);
  to(2000);
  assert.deepEqual(reports, [report(550, 550, true)]);
});

test('The redraw for a new size does not hide what the agent wrote before it, and reports come when they did', () => {
  const { output, sent, reports, to } = page();
  // A focus report's redraw at 0, the agent's own output at 300, a new size at 500 and its redraw at 520.
  sent(); output(false);
  to(300); output(false);
  to(500); sent();
  to(520); output(false);
  to(2000);
  assert.deepEqual(reports, [report(0, 0, false), report(ACTIVITY_EVERY, 230, false, [450])]);
  // Told once.
  output(false);
  assert.deepEqual(reports.at(-1), report(2000, 0, false));
});

test('Each send keeps the last output before it, once, and none already reported or replayed', () => {
  const { output, sent, reports, to } = page();
  output(false);
  to(50); sent();
  to(100); output(false);
  to(200); output(false);
  to(300); sent(); sent();
  to(400); output(false);
  to(500); sent();
  to(510); output(false);
  to(1000);
  assert.deepEqual(reports, [report(0, 0, false), report(ACTIVITY_EVERY, 240, false, [550, 350])]);
  const replayed = page();
  replayed.output(true); replayed.output(true);
  replayed.to(100); replayed.sent();
  replayed.to(120); replayed.output(false);
  replayed.to(1000);
  assert.deepEqual(replayed.reports, [report(0, 0, true), report(ACTIVITY_EVERY, 630, false)]);
});

test('Only input and a new size are sends', () => {
  assert.deepEqual(['input', 'program-click', 'resize', 'activity', 'output-ack', 'pointer-down'].map(type => isSend({ type })), [true, true, true, false, false, false]);
  assert.equal(isSend(null), false);
});
