/*
The acceptance test for waking leads: the same steps and the same measure for a lead of any agent, in the real window. Opt-in: nothing runs it.

  node tests/LeadWake/lead-wake.mjs --agent claude|codex|opencode|agy [--steps batch,busy,...] [--app <SicTerm.exe>] [--model <name>]
       [--out <folder>] [--minutes 61] [--stand-in] [--lead-arguments <JSON list of further options for the leads>]

It starts a rig build of SicTerm (-p:SicTermTestRig=true, artifacts\SicTerm-rig) on a data folder of its own and drives it over the rig's pipe: keys go to
its panes' pages, none to the desktop. The window goes to the tray, hidden, as soon as it is up, so runs may go beside others. Panes open in
%TEMP%\SicTerm-RigWorkspace, marked by the rig and trusted once by hand for each agent; a question whether to trust it is never answered here.

Each step has a lead of its own. Its sub-agents are Claude Code on its cheapest model whatever the lead is, and each does no more than wait for a file, which
is made as its result is to be ready: so the order of things is the test's to say, not a model's. What is measured is SicTerm's own: the wakes in Team Comms, the state
the lead's agent reports, what its header says of results held back, and which results the lead has collected. agents.mjs has what differs. --stand-in (not for agy) answers for the models itself, with no account, a home
of the test's own for the lead's agent (Claude Code's stays the user's) and every connection to elsewhere closed off, before anything of the agent's first starts. The step "long" rests for --minutes and is run only when it is named.

One line for each step, and all of it in <out>\lead-wake-<agent>.json: PASS, FAIL where the lead was not woken as it is to be, or BLOCKED where the step could not be set up, a second
time either, and so says nothing. Exit code: 0 when every step passed, 1 otherwise. The workspace is one run's of tests\Sic.RigDriver too, which empties it: not both at once.
*/
import crypto from "node:crypto"; import fs from "node:fs"; import net from "node:net"; import os from "node:os"; import path from "node:path"; import { spawn } from "node:child_process"; import { fileURLToPath } from "node:url";
import { agents } from "./agents.mjs"; import { standIn } from "./stand-in.mjs";

const option = (name, otherwise) => { const at = process.argv.indexOf("--" + name); return at < 0 ? otherwise : process.argv[at + 1]; };
const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", ".."), kind = option("agent", "claude"), agent = agents[kind];
if (!agent) throw new Error("--agent is one of " + Object.keys(agents).join(", ") + ".");
const app = path.resolve(option("app", path.join(repo, "artifacts", "SicTerm-rig", "SicTerm.exe"))), model = option("model", process.argv.includes("--stand-in") && agent.standIn?.model || agent.model), minutes = Number(option("minutes", "61"));
const out = path.resolve(option("out", path.join(repo, "artifacts", "lead-wake", kind))), fake = process.argv.includes("--stand-in"), further = JSON.parse(option("lead-arguments", "[]"));
if (fake && !agent.standIn) throw new Error("--stand-in has no answers for " + kind + ".");
const workspace = path.join(process.env.TEMP, "SicTerm-RigWorkspace"), sleep = ms => new Promise(done => setTimeout(done, ms));
fs.mkdirSync(out, { recursive: true });
const log = (...words) => fs.appendFileSync(path.join(out, "log.txt"), new Date().toISOString().slice(11, 19) + " " + words.map(word => typeof word === "string" ? word : JSON.stringify(word)).join(" ") + "\n");

/** One SicTerm of the test's own, on the data folder of its run. */
async function start(run) {
  // What it starts needs memory that the PC's other programs are not to go short of.
  for (let tries = 0; os.freemem() < 2 * 2 ** 30; tries++) { if (tries === 0) log("waits for 2 GB of free memory"); if (tries > 120) throw new Error("Less than 2 GB of memory is free."); await sleep(5000); }
  // The script and what it waits for are in the workspace, which an agent reads without a question.
  const at = path.join(workspace, path.basename(run)); for (const folder of [path.join(run, "data"), path.join(run, "temp"), at]) fs.mkdirSync(folder, { recursive: true });
  // It ends by itself before any agent's own limit for a command, and is run again.
  fs.writeFileSync(path.join(at, "wait.mjs"), `import fs from "node:fs"; const file = new URL("./" + process.argv[2] + ".go", import.meta.url), end = Date.now() + 540000;
while (!fs.existsSync(file)) { if (Date.now() > end) { console.log("AGAIN"); process.exit(); } await new Promise(done => setTimeout(done, 300)); } console.log("GO");\n`);
  const settings = path.join(run, "data", "settings.json");
  if (!fs.existsSync(settings)) fs.writeFileSync(settings, JSON.stringify({ Version: 1, WelcomeSeen: 99, ShowUsageLimits: !fake, AllowAgentTeams: true, TeamAutoWake: true, TeamNotifications: false }));
  const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !/^(SIC_|SICTERM_|CLAUDE_)|^CLAUDECODE$/i.test(name)));
  Object.assign(env, { TEMP: path.join(run, "temp"), TMP: path.join(run, "temp") }, agent.env?.(model, run.includes("-asking")));
  const home = fake && kind !== "claude" ? path.join(run, "home") : undefined;
  if (fake) {
    const address = await (start.fake ??= standIn(path.join(out, "stand-in.txt"))), nowhere = "http://127.0.0.1:9", here = "127.0.0.1,localhost"; if (home) fs.mkdirSync(home, { recursive: true });
    Object.assign(env, { HTTPS_PROXY: nowhere, HTTP_PROXY: nowhere, https_proxy: nowhere, http_proxy: nowhere, NO_PROXY: here, no_proxy: here },
      { ANTHROPIC_BASE_URL: address, ANTHROPIC_AUTH_TOKEN: "stand-in", ENABLE_TOOL_SEARCH: "false", DISABLE_AUTO_COMPACT: "1" }, agent.standIn.env(home, address, workspace));
  }
  const pipe = "sic-rig-" + crypto.randomBytes(16).toString("hex");
  const process_ = spawn(app, ["--data-dir", path.join(run, "data"), "--rig-pipe", pipe, "--rig-workspace", workspace], { env, cwd: path.dirname(app), detached: true, stdio: "ignore" }); process_.unref();
  let socket; for (let tries = 0; tries < 60 && !socket; tries++) { await sleep(500); socket = await new Promise(done => { const made = net.connect("\\\\.\\pipe\\" + pipe, () => done(made)); made.on("error", () => done(null)); }); }
  if (!socket) throw new Error("SicTerm opened no rig pipe.");
  let buffer = "", next = 0, last = Promise.resolve(); const open = new Map();
  socket.on("error", () => { }); socket.setEncoding("utf8");
  socket.on("data", chunk => { buffer += chunk; for (let end; (end = buffer.indexOf("\n")) >= 0; buffer = buffer.slice(end + 1)) { const answer = JSON.parse(buffer.slice(0, end).replace(/^\uFEFF/, "")); open.get(answer.id)?.(answer); open.delete(answer.id); } });
  const call = (method, params = {}) => {
    const turn = last.then(() => new Promise((done, fail) => {
      const id = String(++next), limit = setTimeout(() => fail(new Error(method + ": no answer")), 90000);
      open.set(id, answer => { clearTimeout(limit); answer.ok ? done(answer.result) : fail(new Error(method + ": " + answer.code + ": " + answer.error)); });
      socket.write(JSON.stringify({ id, method, params }) + "\n");
    }));
    last = turn.catch(() => { }); return turn;
  };
  while (!(await call("ping")).ready) await sleep(500);
  await call("configure_teams", { allow_profiles: ["claude-auto"], auto_approve_first_spawn: "auto" });
  await call("set_profile", { id: "check-wake", tool: "claude", arguments: ["--model", "haiku", "--permission-mode", "acceptEdits", "--allowedTools", "Bash(node *)"] });
  const end = async () => {
    try { await call("quit"); } catch { }
    for (let tries = 0; tries < 60; tries++) { try { process.kill(process_.pid, 0); } catch { return; } await sleep(500); }
    throw new Error("SicTerm did not end, process " + process_.pid + ".");
  };
  // One at a time: the options are Settings', and what starts afterwards, a sub-agent of the same agent too, is to have none of them.
  let turn = Promise.resolve();
  const asLead = (asking, open) => turn = turn.catch(() => { }).then(async () => {
    await call("set_agent", { agent: kind, arguments: [...(asking ? agent.asking : agent.arguments)(model), ...further] });
    try { return await open(); } finally { await call("set_agent", { agent: kind, arguments: [] }); }
  });
  return { run, home, leads: {}, call, end, asLead, hide: async () => { if (!process.argv.includes("--show")) log("window hidden", !(await call("hide")).visible); }, file: word => path.join(at, word + ".go"), go: word => fs.writeFileSync(path.join(at, word + ".go"), "") };
}

/** Holds a step to one thing, and keeps what was found. */
class Missed extends Error { }
/** What a step begins with did not come about: it says nothing of waking. */
class Unready extends Error { }
const setUp = ["sub-agents at work", "result ready"];
const require_ = (held, what) => { if (!held) throw new Missed(what); };

/** A lead of the agent's, and what is seen of it; made anew for a pane that is there already. */
async function lead(rig, step, facts, { asking = false, pane } = {}) {
  const id = pane ?? (await rig.asLead(asking, () => rig.call("open_pane", { agent: kind, folder: workspace, direct: true }))).pane_id, at = { pane_id: id };
  (rig.leads[step] ??= new Set()).add(id);
  const wait = path.join(workspace, path.basename(rig.run), "wait.mjs").replaceAll("\\", "/");
  const self = {
    id, state: () => rig.call("team_state", at),
    screen: async () => (await rig.call("read_screen", at)).text, flat: async () => (await self.screen()).replace(/\s+/g, " "),
    /** Whether the lead has collected these sub-agents' results: SicTerm's own word, whatever the lead says of it. One it has closed since is gone. */
    took: async (...words) => {
      const mine = (await rig.call("list_panes")).filter(shown => shown.lead_id === id && words.some(word => shown.role.includes(word)));
      for (const { pane_id } of mine) if ((await rig.call("team_state", { pane_id })).turns.some(turn => turn.pending)) return false;
      return true;
    },
    comms: async kind => (await rig.call("read_comms", { lead_id: id })).entries.filter(entry => entry.kind === kind),
    wakes: async () => (await self.comms("Wake")).filter(entry => entry.detail === "sent"),
    /** A call of the lead's own to SicTerm, as its agent makes it, without its model. */
    calls: async (...words) => { const { answer, text, error } = await rig.call("team_cli", { ...at, arguments: words }); return answer ?? { failed: text + error }; },
    /** What a person does in the pane. */
    keys: text => rig.call("send_input", { ...at, text }), enter: () => rig.call("send_input", { ...at, enter: true }),
    say: async text => {
      await self.keys(text); await sleep(1000);
      // Never again once it works, or asks something: that Enter would answer it.
      const taken = async () => ["working", "blocked"].includes((await self.state()).presence);
      for (let tries = 0; tries < 4; tries++) { if (tries > 0 && await taken()) return; await self.enter(); if (await self.until(null, taken, 4, 150)) return; }
      log(step, "no work reported after Enter");
    },
    until: async (what, test, seconds, every = 500) => {
      const from = Date.now();
      do { if (await test()) { if (what) { facts[what] = Math.round((Date.now() - from) / 100) / 10; log(step, what, facts[what] + " s"); } return true; } await sleep(every); } while (Date.now() - from < seconds * 1000);
      if (what) { const state = await self.state(); facts.held = state.wake_held; fs.writeFileSync(path.join(out, step + "-missed.txt"), await self.screen()); log(step, "NOT", what, seconds + " s", state, (await rig.call("list_panes")).filter(shown => shown.lead_id === id)); } return false;
    },
    must: async (what, test, seconds) => { if (!await self.until(what, test, seconds)) throw new (setUp.includes(what) ? Unready : Missed)("not in " + seconds + " s: " + what + (facts.held ? " (" + facts.held.text + ")" : "")); },
    /** Starts sub-agents that wait for their files. own: what the lead then runs itself, in the same turn. */
    begin: async (words, own) => {
      for (const word of [...words, own]) fs.rmSync(rig.file(word), { force: true });
      await self.say(`START ${words.join(" ")}. Call the sicterm tool ls, then spawn ${words.length === 1 ? "one sub-agent" : words.length + " sub-agents"}: ${words.map(word => "one with the role " + word).join(", ")}. Profile check-wake, no worktree, and this task: `
        + `"Run in the foreground, with a timeout of 600000 ms: node ${wait} WORD - if it prints AGAIN, run it again, as often as it does. When it prints GO, reply with the single word WORD and nothing else." with the role in place of WORD. `
        + (own ? `Then run this command yourself${asking && agent.asks || ""}: node ${wait} ${own} and wait until it ends. ` : "") + "Do not call wait in this turn. Then end the turn with the reply STARTED. "
        + "Later, when SicTerm says that results are ready: call ls, collect each ready result with wait, and reply with COLLECTED and the words you got.");
      await self.must("sub-agents at work", async () => (await rig.call("list_panes")).filter(pane => pane.lead_id === id && pane.state === "working").length === words.length, 120);
    },
    rest: () => self.must("turn over", async () => (await self.state()).presence !== "working" && (await sleep(1500), (await self.state()).presence !== "working"), 60),
    ready: async (...words) => { for (const word of words) rig.go(word); await self.must("result ready", async () => (await self.comms("Reply")).length >= words.length, 90); },
    /** That nothing wakes the lead for so long. */
    quiet: async (what, seconds) => { const before = (await self.wakes()).length; await sleep(seconds * 1000); const now = (await self.wakes()).length; facts[what] = seconds; require_(now === before, "woken: " + what); },
    collected: async (words, wakes = 1) => {
      await self.must("woken and collected", () => self.took(...words), 120);
      // Told a moment after the turn began, which may be over by then; and one too many would come soon.
      await self.until(null, async () => (await self.wakes()).length >= wakes, 20); await sleep(3000);
      facts.wakes = (await self.wakes()).map(entry => entry.text); require_(facts.wakes.length === wakes, facts.wakes.length + " wakes, not " + wakes);
    },
    /** The results are shown as held, with this button and, where one is given, this reason. */
    held: async (button, reason) => {
      await self.must("held results shown", async () => (await self.state()).wake_held, 100); facts.held = (await self.state()).wake_held;
      require_(facts.held.button === button && (facts.held.pane_button ?? null) === (button === "Resume lead" ? button : null) && (!reason || reason.test(facts.held.reason ?? "")),
        "shown as held: " + facts.held.text + " (" + facts.held.button + ", " + facts.held.reason + ")");
    },
    stopped: async () => { await sleep(3000); for (const key of agent.stop) { await self.keys(key); await sleep(300); } await self.must("turn stopped", async () => (await self.state()).presence !== "working", 20); }
  };
  if (!pane) { await self.until("lead up", async () => (await rig.call("list_panes")).some(shown => shown.pane_id === id && shown.tools === "connected"), 40); await sleep(1500); }
  return self;
}

const DRAFT = "half a thought";
const steps = {
  async batch(rig, facts) {
    const it = await lead(rig, "batch", facts); await it.begin(["ALPHA", "BRAVO"]); await it.rest(); await it.ready("ALPHA", "BRAVO");
    // Two answers of two models are seldom one batch: then the second is one of its own.
    await it.must("both collected", () => it.took("ALPHA", "BRAVO"), 120);
    await sleep(20000); facts.wakes = (await it.wakes()).map(entry => entry.text);
    require_(facts.wakes.length === 1 || (facts.wakes.length === 2 && facts.wakes.every(text => / 1 result$/.test(text))), "a batch woke the lead more than once");
  },
  async busy(rig, facts) {
    const it = await lead(rig, "busy", facts); await it.begin(["CHARLIE"], "OWN1"); await it.ready("CHARLIE"); require_((await it.state()).presence === "working", "the lead's own command did not run");
    await it.quiet("no wake while it works", 15); rig.go("OWN1"); await it.collected(["CHARLIE"]);
  },
  async esc(rig, facts) {
    const it = await lead(rig, "esc", facts); await it.begin(["DELTA"], "OWN2"); await it.stopped(); await it.ready("DELTA"); await it.quiet("no wake after Esc", 20);
    await it.say("Reply with the single word HELLO."); await it.collected(["DELTA"]);
  },
  async wakenow(rig, facts) {
    const it = await lead(rig, "wakenow", facts); await it.begin(["ECHO"], "OWN3"); await it.stopped(); await it.ready("ECHO");
    if (agent.afterEsc) {
      await it.held("Show lead", agent.afterEsc); require_(facts.held.text === "Sub-agent result ready. Send the lead a message to continue.", "the note after Esc: " + facts.held.text); await it.quiet("no wake while the note is shown", 15);
      facts.differs = "takes no wake after Esc: the note asks for a message, and Team Comms has Show lead"; return;
    }
    await it.held("Resume lead");
    require_((await it.wakes()).length === 0, "woken before the click"); await rig.call("click_held", { pane_id: it.id }); await it.collected(["ECHO"]);
  },
  async draft(rig, facts) {
    const it = await lead(rig, "draft", facts); await it.begin(["FOXTROT"]); await it.rest(); await it.keys(DRAFT); await sleep(1000); await it.ready("FOXTROT"); await it.collected(["FOXTROT"]);
    // The screen as it is after that turn.
    await it.must("the turn on the screen", async () => /COLLECTED(?! and the words)/.test(await it.flat()), 60);
    const lines = (await it.screen()).split("\n").filter(line => line.trim()); facts.draft = lines.slice(-12).some(line => line.includes(DRAFT)); require_(facts.draft && lines.filter(line => line.includes(DRAFT)).length === 1, "the draft is not in the input box, once");
    const record = agent.transcript((await it.state()).conversation, rig.home); facts.transcript = record.length; require_(record.length > 0 && !record.includes(DRAFT), record.length > 0 ? "the draft was sent" : "no transcript to look for the draft in");
  },
  async question(rig, facts) {
    const it = await lead(rig, "question", facts, { asking: true }); await it.begin(["GOLF"], "OWN4"); await it.must("question open", async () => (await it.state()).presence === "blocked", 60);
    await it.ready("GOLF"); await it.quiet("no wake while the question is open", 20); require_((await it.state()).presence === "blocked", "the question is gone");
    await it.keys(agent.allow); await it.must("goes on once answered", async () => (await it.state()).presence !== "blocked", 20); rig.go("OWN4"); await it.collected(["GOLF"]);
  },
  async fresh(rig, facts) {
    const it = await lead(rig, "fresh", facts); await it.begin(["HOTEL"]); await it.rest(); const before = (await it.state()).conversation; await it.keys(agent.fresh); await sleep(1500); await it.enter(); await sleep(5000);
    rig.go("HOTEL"); await it.quiet("no wake in the new conversation", 45); await it.say("Reply with the single word HELLO."); await it.quiet("nor after its first message", 30);
    const state = await it.state(); facts.session_changed = state.conversation !== before; require_(facts.session_changed, "SicTerm has the old conversation's session");
    await it.held("Show lead", /earlier conversation/); await it.quiet("nor while they are shown as held", 10); require_(!await it.took("HOTEL"), "the new conversation collected the old one's result");
    // Nor is it given anything of the sub-agent when it asks.
    const { pane_id } = (await rig.call("list_panes")).find(shown => shown.lead_id === it.id), child = "local:" + pane_id, turn = (await rig.call("team_state", { pane_id })).turns[0].id;
    const shown = (await it.calls("ls")).children?.find(one => one.pane === child); require_(/started in another conversation/.test(shown?.auto_wake ?? ""), "ls does not say so: " + JSON.stringify(shown));
    for (const words of [["wait"], ["wait", child, turn], ["read", child], ["send", child, "Carry on."], ["end_turn", child, turn]]) {
      const answer = await it.calls(...words); require_(answer.refused === "other_conversation", words[0] + " was not refused: " + JSON.stringify(answer).slice(0, 300));
    }
    facts.refused = "wait, read, send and end_turn"; require_(!await it.took("HOTEL"), "a refused call collected the result");
  },
  async direct(rig, facts) {
    const it = await lead(rig, "direct", facts); await it.begin(["INDIA"]); await it.rest(); await rig.call("set_direct", { pane_id: it.id, on: false }); await it.ready("INDIA"); await it.quiet("no wake while Direct is off", 20);
    await rig.call("set_direct", { pane_id: it.id, on: true }); await it.collected(["INDIA"]);
  },
  async restart(rig, facts) {
    let it = await lead(rig, "restart", facts); await it.begin(["JULIET"]); await it.rest(); await rig.call("set_direct", { pane_id: it.id, on: false }); await it.ready("JULIET");
    const child = (await rig.call("list_panes")).find(pane => pane.lead_id === it.id).pane_id; await rig.end(); Object.assign(rig, await start(rig.run)); await rig.hide();
    for (const pane of [it.id, child]) { const resume = () => rig.call("resume_pane", { pane_id: pane }), resumed = await (pane === child ? resume() : rig.asLead(false, resume)); log("restart", "resumed", resumed); if (!resumed.is_running) throw new Unready("a pane was not resumed: " + resumed.said.join(" ")); await sleep(6000); }
    it = await lead(rig, "restart", facts, { pane: it.id }); await it.must("joined again", async () => (await rig.call("team_state", { pane_id: child })).joined, 30);
    await rig.call("set_direct", { pane_id: it.id, on: true }); await it.held("Resume lead"); require_((await it.wakes()).length === 0, "woken by results from before the restart");
    await rig.call("click_held", { pane_id: it.id }); await it.collected(["JULIET"]);
  },
  async long(rig, facts) {
    const it = await lead(rig, "long", facts); await it.begin(["KILO"]); await it.rest(); facts.minutes = minutes; log("long", "rests for", minutes + " min"); await sleep(minutes * 60000);
    require_((await it.wakes()).length === 0, "woken with nothing ready"); await it.ready("KILO"); await it.collected(["KILO"]);
  }
};

// Steps that share one SicTerm, and those that end it or need it started another way.
const alone = ["question", "restart", "long"], asked = option("steps", Object.keys(steps).filter(step => step !== "long").join(",")).split(",");
for (const step of asked) if (!steps[step]) throw new Error("--steps are " + Object.keys(steps).join(", ") + ".");
const report = { agent: kind, model: fake ? "stand-in" : model, app, started: new Date().toISOString(), steps: [] };
async function run(name, group) {
  const rig = await start(path.join(process.env.TEMP, "SicTerm-RigScratch", "lead-wake-" + kind + "-" + name + "-" + crypto.randomBytes(3).toString("hex")));
  try {
    await rig.hide(); let next = 0;
    // A few at a time: a lead and its sub-agents are as many programs starting at once.
    await Promise.all([0, 1].map(async lane => {
      await sleep(lane * 5000);
      while (next < group.length) {
        const step = group[next++], from = Date.now(), before = []; let facts, failure, verdict;
        // Once more with a lead of its own where nothing was measured: a busy PC or a small model's misreading.
        do {
          if (failure) before.push(failure);
          facts = {}; failure = null; verdict = "PASS";
          try { await steps[step](rig, facts); } catch (error) { failure = error instanceof Error && error.constructor !== Error ? error.message : String(error); verdict = error instanceof Missed ? "FAIL" : "BLOCKED"; }
        } while (verdict === "BLOCKED" && before.length === 0 && step !== "long");
        // What it opened is closed: the steps after it get the memory.
        if (group.length > 1) try {
          for (const lead of rig.leads[step] ?? []) for (const { pane_id } of (await rig.call("list_panes")).filter(shown => shown.lead_id === lead).concat({ pane_id: lead })) await rig.call("close_pane", { pane_id });
        } catch (error) { log(step, "not closed", String(error)); }
        const result = { step, verdict, seconds: Math.round((Date.now() - from) / 1000), ...(failure && { failure }), ...(before.length && { before }), facts };
        report.steps.push(result); console.log(`${verdict.padEnd(7)} ${step.padEnd(8)} ${String(result.seconds).padStart(4)} s  ${failure ?? facts.differs ?? facts.wakes?.join(", ") ?? "no wake"}`);
      }
    }));
  } finally {
    try { await rig.end(); } catch (error) { log(String(error)); }
    const data = path.join(rig.run, "data"); for (const file of fs.readdirSync(data).filter(file => file.endsWith(".log"))) fs.copyFileSync(path.join(data, file), path.join(out, name + ".log"));
    try { for (const folder of [rig.run, path.join(workspace, path.basename(rig.run))]) fs.rmSync(folder, { recursive: true, maxRetries: 5, retryDelay: 1000 }); } catch (error) { log(String(error)); }
  }
}
const shared = asked.filter(step => !alone.includes(step));
// One SicTerm after the other: with all at once, the PC can run out of memory for what they start.
if (shared.length) await run("shared", shared);
for (const step of asked.filter(step => alone.includes(step))) await run(step === "question" ? "asking" : step, [step]);
report.steps.sort((one, other) => Object.keys(steps).indexOf(one.step) - Object.keys(steps).indexOf(other.step)); report.passed = report.steps.every(step => step.verdict === "PASS"); report.ended = new Date().toISOString();
fs.writeFileSync(path.join(out, "lead-wake-" + kind + ".json"), JSON.stringify(report, null, 2) + "\n"); process.exit(report.passed ? 0 : 1);
