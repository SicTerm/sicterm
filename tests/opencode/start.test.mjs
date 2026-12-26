// The plugin that sends the first prompt of an OpenCode sub-agent, its server's part and its window's: node --test tests/opencode/start.test.mjs
import assert from "node:assert/strict"
import { existsSync, mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { after, beforeEach, test } from "node:test"
import plugin from "../../src/Sic.App/Assets/opencode-start/server.js"
import window from "../../src/Sic.App/Assets/opencode-start/tui.js"

const FREE = { providerID: "opencode", id: "free" }, MINE = { providerID: "mine", id: "good" }, OTHER = { providerID: "mine", id: "other" }
const PROMPT = "Read the brief."
const root = mkdtempSync(join(tmpdir(), "sic-start-"))
after(() => rmSync(root, { recursive: true, force: true }))
let state, word, number = 0
beforeEach(() => {
  state = join(root, String(++number))
  mkdirSync(join(state, "opencode"), { recursive: true })
  word = join(state, "word.json")
  process.env.XDG_STATE_HOME = state
  delete globalThis[Symbol.for("sicterm.start")]
})
const modelFile = (text) => writeFileSync(join(state, "opencode", "model.json"), text)
const recent = (...models) => modelFile(JSON.stringify({ recent: models.map(({ providerID, id }) => ({ providerID, modelID: id })) }))
const said = () => (existsSync(word) ? JSON.parse(readFileSync(word, "utf8")) : undefined)

/** An OpenCode with these models. As in the real one, a part of the list added before the configuration's sees no default. */
async function start({ options = {}, now = FREE, models = [FREE, MINE, OTHER], config, agent, without, agentName = "build", agents } = {}) {
  let hook, up = false
  const sessions = new Map([["ses_1", { model: now, agent: agentName }]]), switched = [], transforms = new Set()
  const host = {
    options: { sicterm: "start", session: "ses_1", prompt: PROMPT, word, comesWithin: 0, ...options },
    agent: {
      get: async ({ agentID }) => { assert.equal(agentID, "build"); return { data: { id: "build", model: agent } } },
      list: async () => ({ data: agents ?? [{ id: "build", mode: "primary", model: agent }] }),
    },
    model: {
      list: async () => ({ data: models }),
      transform: async (part) => {
        part({ default: { get: () => (up && config ? { providerID: config.providerID, modelID: config.id, variant: config.variant } : undefined) } })
        transforms.add(part)
        return { dispose: async () => void transforms.delete(part) }
      },
    },
    session: {
      get: async ({ sessionID }) => sessions.get(sessionID),
      hook: async (name, run) => { assert.equal(name, "prompt"); hook = run },
      switchModel: async ({ sessionID, model }) => { switched.push({ sessionID, ...model }); sessions.get(sessionID).model = model },
      switchAgent: async ({ sessionID, agent }) => void (sessions.get(sessionID).agent = agent),
    },
  }
  if (without) delete host[without[0]][without[1]]
  up = true
  const setup = () => plugin.setup(host)
  return { host, setup, prompt: async (sessionID = "ses_1", text = PROMPT, messageID = text === PROMPT ? "msg_sicstart1" : "msg_1") => hook?.({ sessionID, messageID, prompt: { text } }), switched, sessions, transforms, hooked: () => Boolean(hook) }
}
const begun = async (setting) => { const it = await start(setting); await it.setup(); return it }
const to = (model, sessionID = "ses_1") => [{ sessionID, providerID: model.providerID, id: model.id, variant: model.variant }]
const held = async (it, why, about) => {
  await assert.rejects(it.prompt())
  assert.deepEqual(said(), about === undefined ? { held: why } : { held: why, about })
}

for (const [name, setting, right] of [
  ["the one SicTerm names", { options: { model: MINE }, agent: OTHER, config: OTHER }, MINE],
  ["the agent's", { agent: OTHER, config: MINE }, OTHER],
  ["the configuration's", { config: MINE }, MINE],
]) test("a first prompt on its way to another model gets " + name, async () => {
  recent(FREE)
  const { prompt, switched, transforms } = await begun(setting)
  await prompt()
  assert.deepEqual(switched, to(right))
  assert.equal(transforms.size, 0)
  assert.deepEqual(said(), { sent: true })
})

test("the right model stays, and its variant is given when it is another", async () => {
  const good = await begun({ now: { ...MINE, variant: "default" }, config: MINE })
  await good.prompt()
  assert.deepEqual(good.switched, [])
  rmSync(word)
  const high = await begun({ now: MINE, options: { model: { ...MINE, variant: "high" } } })
  await high.prompt()
  assert.deepEqual(high.switched, to({ ...MINE, variant: "high" }))
})

for (const [name, setting] of [["SicTerm's", { options: { model: MINE } }], ["the agent's", { agent: MINE, config: FREE }], ["the configuration's", { config: MINE }]])
  test("where OpenCode does not have " + name + " model, the prompt goes to no other", async () => {
    recent(FREE)
    const it = await begun({ ...setting, models: [FREE] })
    await held(it, "missing", "mine/good")
    assert.deepEqual(it.switched, [])
  })

test("a model that comes a moment later is used", async () => {
  const models = [FREE]
  const { prompt, sessions } = await begun({ config: MINE, models, options: { comesWithin: 5000 } })
  setTimeout(() => models.push(MINE), 300)
  await prompt()
  assert.equal(sessions.get("ses_1").model.id, MINE.id)
})

test("a prompt whose session does not get the model is not let through", async () => {
  const thrown = await begun({ config: MINE })
  thrown.host.session.switchModel = async () => { throw new Error("no") }
  await held(thrown, "failed")
  rmSync(word)
  const silent = await begun({ config: MINE })
  silent.host.session.switchModel = async () => {}
  await held(silent, "failed")
})

test("with nothing configured it goes by the model last picked in OpenCode's window, and by no older one", async () => {
  recent(OTHER, MINE)
  const used = await begun()
  await used.prompt()
  assert.deepEqual(used.switched, to(OTHER))
  rmSync(word)
  recent({ providerID: "gone", id: "x" }, OTHER)
  await held(await begun(), "missing", "gone/x")
})

test("where nothing was ever chosen, OpenCode's own default is what the user goes by", async () => {
  // No file, and one that names none, as one with favourites alone does.
  for (const file of [undefined, "{}", '{"recent":[],"favorite":[]}']) {
    rmSync(word, { force: true })
    if (file) modelFile(file)
    const stays = await begun()
    await stays.prompt()
    assert.deepEqual(stays.switched, [])
    assert.deepEqual(said(), { sent: true })
  }
  // The window took one from a list that was not whole yet.
  rmSync(word)
  const early = await begun({ now: OTHER })
  await early.prompt()
  assert.deepEqual(early.switched, to(FREE))
  rmSync(word)
  await held(await begun({ models: [] }), "none")
})

test("a file of last picked models that cannot be read is no sign that none was picked", async () => {
  for (const text of ["{ not JSON", '{"recent":"x"}', '{"recent":[{"providerID":"mine"}]}']) {
    rmSync(word, { force: true })
    modelFile(text)
    await held(await begun(), "recent")
  }
  rmSync(word)
  rmSync(join(state, "opencode", "model.json"))
  mkdirSync(join(state, "opencode", "model.json"))
  await held(await begun(), "recent")
})

test("an agent OpenCode does not tell of holds it, and a session without one gets the first that can lead", async () => {
  const lost = await begun({ config: MINE })
  lost.host.agent.get = async () => { throw new Error("Agent not found") }
  await held(lost, "agent")
  rmSync(word)
  const agents = [{ id: "sub", mode: "subagent" }, { id: "title", mode: "primary", hidden: true }, { id: "own", mode: "primary", model: OTHER }]
  const none = await begun({ agentName: null, agents, config: MINE })
  await none.prompt()
  assert.equal(none.sessions.get("ses_1").agent, "own")
  assert.deepEqual(none.switched, to(OTHER))
})

test("only the launch's own first prompt is looked at", async () => {
  const { prompt, switched, sessions } = await begun({ config: MINE })
  sessions.set("ses_other", { model: FREE, agent: "build" })
  await prompt("ses_other")
  await prompt("ses_1", "What the user wrote.")
  assert.deepEqual([switched, said()], [[], undefined])
  await prompt()
  sessions.get("ses_1").model = OTHER
  await prompt()
  assert.deepEqual(switched, to(MINE))
})

test("once SicTerm has given the start up, the prompt is not let through", async () => {
  const it = await begun({ config: MINE })
  const list = it.host.model.list
  it.host.model.list = async () => { writeFileSync(word, '{"held":"late"}'); return list() }
  await assert.rejects(it.prompt())
  assert.deepEqual(said(), { held: "late" })
})

test("a start given up before its prompt is submitted sends it to no model, and what the user writes there goes on", async () => {
  // SicTerm's word is there, or it has put the sub-agent's folder away.
  const ways = [() => writeFileSync(word, '{"held":"late"}'), () => rmSync(state, { recursive: true })]
  for (const giveUp of ways) for (const early of [true, false]) {
    mkdirSync(state, { recursive: true })
    rmSync(word, { force: true })
    const it = await start({ config: MINE })
    // Before OpenCode sets the plugin up, or loads it anew, and after.
    if (early) giveUp()
    await it.setup()
    if (!early) giveUp()
    await assert.rejects(it.prompt())
    // Known by its id where another plugin changed its text, and by its text where OpenCode gives it another id.
    await assert.rejects(it.prompt("ses_1", "Read the brief. And more.", "msg_sicstart1"))
    await assert.rejects(it.prompt("ses_1", PROMPT, "msg_2"))
    await it.prompt("ses_1", "What the user wrote.")
    assert.deepEqual(it.switched, [])
    assert.notDeepEqual(said(), { sent: true })
  }
})

test("the prompt whose text another plugin changed gets the model that is meant", async () => {
  const it = await begun({ config: MINE })
  await it.prompt("ses_1", "Changed.", "msg_sicstart1")
  assert.deepEqual(it.switched, to(MINE))
  // The user may send the very same text later, also once the sub-agent's folder is gone.
  rmSync(state, { recursive: true })
  await it.prompt("ses_1", PROMPT, "msg_2")
})

for (const without of [["model", "transform"], ["model", "list"], ["session", "hook"], ["session", "switchModel"], ["agent", "list"]])
  test("an OpenCode without " + without.join(".") + " fails the plugin, whose window's part is then not loaded, and says so", async () => {
    const it = await start({ without })
    await assert.rejects(it.setup())
    assert.equal(it.hooked(), false)
    assert.deepEqual(said(), { held: "calls" })
  })

test("a start that is no sub-agent's first, or was made already, is left alone", async () => {
  for (const options of [{ session: undefined }, { prompt: undefined }, { word: undefined }, { sicterm: "lead" }])
    assert.equal((await begun({ options })).hooked(), false)
  writeFileSync(word, '{"sent":true}')
  assert.equal((await begun()).hooked(), false)
})

// ---- The window's part ----

/** OpenCode's window in a folder of its own. Every configuration file there is in it, but for those it left out. */
function opened({ options = {}, layer, left = [], picked, prompt, info } = {}) {
  const folder = join(state, "work"), own = join(state, "config")
  mkdirSync(folder, { recursive: true })
  mkdirSync(own, { recursive: true })
  process.env.OPENCODE_CONFIG_DIR = own
  process.env.OPENCODE_CONFIG_CONTENT = layer ?? JSON.stringify({ plugins: ["theirs", { package: "x", options: { sicterm: "start", session: "ses_1", prompt: PROMPT, word, ...options } }] })
  const done = [], read = [join(own, "opencode.json"), join(folder, "opencode.jsonc")].filter((file) => !left.includes(file))
  const context = {
    location: { directory: folder },
    data: { location: { default: () => ({ directory: folder }) } },
    ui: { model: { current: () => picked }, router: { navigate: (to) => done.push(["shown", to]) } },
    client: {
      location: { get: async () => ({ directory: folder, project: { id: "global" } }) },
      config: { get: async () => [{ type: "directory", path: own }, { type: "document" }, ...read.filter(existsSync).map((path) => ({ type: "document", path, info }))] },
      session: {
        create: async (input) => void done.push(["created", input]),
        prompt: async (input) => { done.push(["sent", input]); await prompt?.() },
      },
    },
  }
  return { context, done, folder, own }
}
const settled = () => new Promise((resolve) => setTimeout(resolve, 60))

test("the window opens the session with the model it shows, and sends the prompt there once", async () => {
  const { context, done, folder } = opened({ picked: { providerID: "mine", modelID: "good", variant: "high" } })
  window.setup(context)
  window.setup(context)
  await settled()
  assert.deepEqual(done, [
    ["created", { id: "ses_1", location: { directory: folder }, model: { providerID: "mine", id: "good", variant: "high" } }],
    ["shown", { type: "session", sessionID: "ses_1" }],
    ["sent", { sessionID: "ses_1", id: "msg_sicstart1", text: PROMPT }],
  ])
  assert.equal(said(), undefined)
})

test("a start given up while the window makes ready is not submitted", async () => {
  for (const at of ["config", "session"]) {
    rmSync(word, { force: true })
    delete globalThis[Symbol.for("sicterm.start")]
    const { context, done } = opened()
    const [part, call] = at === "config" ? [context.client.config, "get"] : [context.client.session, "create"], then = part[call]
    part[call] = async (input) => { const answer = await then(input); writeFileSync(word, '{"held":"late"}'); return answer }
    window.setup(context)
    await settled()
    assert.deepEqual(done.map(([what]) => what), at === "config" ? [] : ["created"])
    assert.deepEqual(said(), { held: "late" })
  }
})

test("a configuration file OpenCode left out holds the prompt, unless SicTerm names the model", async () => {
  const name = (window) => join(window.own, "opencode.json")
  const { own } = opened()
  writeFileSync(join(own, "opencode.json"), "{ broken")
  const it = opened({ left: [join(own, "opencode.json")] })
  window.setup(it.context)
  await settled()
  assert.deepEqual([it.done, said()], [[], { held: "config", about: name(it) }])
  rmSync(word)
  delete globalThis[Symbol.for("sicterm.start")]
  const sure = opened({ left: [name(it)], options: { model: MINE } })
  window.setup(sure.context)
  await settled()
  assert.equal(sure.done.length, 3)
  delete globalThis[Symbol.for("sicterm.start")]
  writeFileSync(join(own, "opencode.json"), "{}")
  const whole = opened()
  window.setup(whole.context)
  await settled()
  assert.equal(whole.done.length, 3)
})

for (const [name, text, held] of [
  ["a number", '{ "model": 5 }', true],
  ["null", '{ "model": null }', true],
  ["a name without its provider", '{ "model": "good" }', true],
  ["an object without the model", '{ "model": { "providerID": "mine" } }', true],
  ["an agent's list", '{ "agents": { "build": { "model": ["mine/good"] } } }', true],
  ["an agent's as OpenCode 1 wrote it", '{ "agent": { "build": { "model": 1 } } }', true],
  ["a number among comments", '\uFEFF{ // "model": "mine/good"\n "x": "// {env:A}", /* , } */ "n": {env:N}, "model": 5, }', true],
  ["a name", '{ "model": "mine/good#high", "agents": { "build": { "model": { "providerID": "mine", "model": "good" } } } }', false],
  ["none", '{ "username": "model", "agents": { "build": {} }, "providers": { "a": { "models": { "b": { "model": 5 } } } }, }', false],
])
  test("a configuration OpenCode took, whose model is " + name + ", " + (held ? "holds the prompt" : "holds nothing"), async () => {
    const it = opened(), file = join(it.own, "opencode.json")
    writeFileSync(file, text)
    window.setup(it.context)
    await settled()
    assert.deepEqual([it.done.length, said()], held ? [0, { held: "value", about: file }] : [3, undefined])
    if (!held) return
    // Not where SicTerm names the model.
    rmSync(word)
    delete globalThis[Symbol.for("sicterm.start")]
    const sure = opened({ options: { model: MINE } })
    window.setup(sure.context)
    await settled()
    assert.equal(sure.done.length, 3)
  })

test("a model OpenCode filled in from the environment holds nothing", async () => {
  const it = opened({ info: { model: MINE, agents: { build: { model: MINE } } } })
  writeFileSync(join(it.own, "opencode.json"), '{ "model": "{env:MODEL}", "agent": { "build": { "model": "{env:MODEL}" } } }')
  window.setup(it.context)
  await settled()
  assert.deepEqual([it.done.length, said()], [3, undefined])
})

test("a model of the wrong type in the launch's own configuration holds the prompt too", async () => {
  const it = opened({ layer: JSON.stringify({ model: 5, plugins: [{ package: "x", options: { sicterm: "start", session: "ses_1", prompt: PROMPT, word } }] }) })
  window.setup(it.context)
  await settled()
  assert.deepEqual([it.done, said()], [[], { held: "value", about: "OPENCODE_CONFIG_CONTENT" }])
})

test("while the prompt waits the window says so, and no longer once it is sent or held", async () => {
  for (const outcome of ["sent", "held"]) {
    let settle
    const { context } = opened({ options: { noticeEvery: 20 }, prompt: () => new Promise((resolve, reject) => (settle = outcome === "sent" ? resolve : () => reject(new Error("held")))) })
    const shown = []
    context.ui.toast = { show: (notice) => void shown.push(notice) }
    window.setup(context)
    await settled()
    assert.ok(shown.length > 0)
    assert.match(shown[0].message, /first message once/)
    assert.ok(shown[0].duration > 20)
    settle()
    await new Promise((resolve) => setTimeout(resolve, 10))
    const before = shown.length
    await settled()
    assert.equal(shown.length, before)
    delete globalThis[Symbol.for("sicterm.start")]
    rmSync(word, { force: true })
  }
  // One that is sent at once shows nothing.
  const quick = opened()
  quick.context.ui.toast = { show: () => quick.done.push(["notice"]) }
  window.setup(quick.context)
  await settled()
  assert.deepEqual(quick.done.map(([what]) => what), ["created", "shown", "sent"])
})

test("what goes wrong in the window is said, and the server's own word stays", async () => {
  const failed = opened()
  failed.context.client.session.create = async () => { throw new Error("no") }
  window.setup(failed.context)
  await settled()
  assert.deepEqual([failed.done, said()], [[], { held: "failed" }])
  rmSync(word)
  delete globalThis[Symbol.for("sicterm.start")]
  const stopped = opened({ prompt: async () => { writeFileSync(word, '{"held":"none"}'); throw new Error("held") } })
  window.setup(stopped.context)
  await settled()
  assert.deepEqual(said(), { held: "none" })
})

test("an OpenCode started otherwise, or by a command of the sub-agent, sends nothing", async () => {
  for (const setting of [{ layer: "" }, { layer: "not JSON" }, { layer: "{}" }, { options: { sicterm: "lead" } }, { options: { word: join(root, "gone", "word.json") } }]) {
    const { context, done } = opened(setting)
    window.setup(context)
    await settled()
    assert.deepEqual(done, [])
  }
  writeFileSync(word, '{"sent":true}')
  const { context, done } = opened()
  window.setup(context)
  await settled()
  assert.deepEqual(done, [])
})
