/**
 * How long ago, in milliseconds, the latest output came, and whether it was a replay of output kept while there was no page.
 * Earlier are the ages of the last output before each send since the report before this one, oldest first, replays left out.
 */
export type ActivityReport = { type: 'activity'; age: number; replay: boolean; earlier: number[] };

/** The least time between two reports. */
export const ACTIVITY_EVERY = 750;

/** Whether a message to the host is input for the program or a new size, either of which makes it draw its screen again. */
export const isSend = (message: unknown): boolean => {
  const type = (message as { type?: unknown } | null)?.type;
  return type === 'input' || type === 'program-click' || type === 'resize';
};

/**
 * Output tells the host the agent may be working (docs/decisions/agent-presence.md); throttled so a burst posts once. Output
 * inside the throttle window posts once when it ends, so a burst just after a post is not lost: the redraw that answers a focus
 * report posts at once, and the host takes it for an echo, not work; the work that follows within the window must still reach it.
 * Each post says how long ago the latest output was, so the host dates the output and not the post, and whether it was a replay,
 * whose own time is long past: the host had noted it as it came.
 *
 * The host passes over a redraw as a sign of life, so one that ends a window must not hide the agent's own output before it: call
 * sent before each send, and the last output until then is told too. Nothing else can be hidden, since only a send makes an
 * echo. When a report is posted does not depend on it.
 */
export const reportActivity = (post: (report: ActivityReport) => void, now = () => performance.now(),
  later: (run: () => void, delay: number) => unknown = (run, delay) => setTimeout(run, delay)): { output: (replay: boolean) => void; sent: () => void } => {
  let lastPost = 0;
  let lastOutput = 0;
  let lastReplay = false;
  let waiting = false;
  // Whether the latest output is the program's own and neither reported nor among those before a send.
  let untold = false;
  let earlier: number[] = [];
  const report = (): void => {
    lastPost = now();
    const age = (at: number): number => Math.round(lastPost - at);
    post({ type: 'activity', age: age(lastOutput), replay: lastReplay, earlier: earlier.map(age) });
    untold = false;
    earlier = [];
  };
  return {
    output: replay => {
      lastOutput = now();
      lastReplay = replay;
      untold = !replay;
      const since = lastOutput - lastPost;
      if (since >= ACTIVITY_EVERY) { report(); return; }
      if (waiting) return;
      waiting = true;
      later(() => { waiting = false; report(); }, ACTIVITY_EVERY - since);
    },
    sent: () => {
      if (untold) earlier.push(lastOutput);
      untold = false;
    }
  };
};
