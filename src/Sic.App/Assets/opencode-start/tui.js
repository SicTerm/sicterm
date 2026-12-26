// The window's part of SicTerm's plugin for an OpenCode sub-agent (server.js). OpenCode loads it only while the server's part runs, which looks at
// the prompt sent here before it is accepted. It opens the session as well: OpenCode answers permission prompts by --auto only in the one it shows.
import { existsSync, readFileSync, realpathSync } from "node:fs"
import { homedir } from "node:os"
import { dirname, join, resolve } from "node:path"
import { Held, isOpen, isStart, messageOf, say } from "./start.js"

/** What the launch gave the plugin. OpenCode hands the options to the server's part alone. */
function given() {
  try {
    const entry = JSON.parse(process.env.OPENCODE_CONFIG_CONTENT ?? "").plugins.find((item) => isStart(item?.options))
    return entry?.options
  } catch { return undefined }
}

const real = (path) => {
  try { path = realpathSync.native(path) } catch {}
  return process.platform === "win32" ? path.toLowerCase() : path
}

/** Every configuration file OpenCode reads in a folder (2.6.3), there or not. */
function* files(folder, project) {
  const names = ["opencode.json", "opencode.jsonc"]
  const own = process.env.OPENCODE_CONFIG_DIR ?? join(process.env.XDG_CONFIG_HOME || join(homedir(), ".config"), "opencode")
  const system = process.platform === "win32" ? join(resolve(process.env.SystemRoot ?? "C:\\", "/"), "ProgramData", "opencode") : "/etc/opencode"
  const folders = [system, own]
  if (project) folders.push(join(own, "project", project))
  for (let at = resolve(folder); ; at = dirname(at)) {
    folders.push(at, join(at, ".opencode"))
    if (dirname(at) === at) break
  }
  for (const at of folders) for (const name of names) yield join(at, name)
  if (process.env.OPENCODE_CONFIG) yield resolve(process.env.OPENCODE_CONFIG)
}

/** A configuration file that is there and that OpenCode left out, as it does without a word in its window when it cannot read one: it may name the model. */
async function leftOut(client, directory) {
  const location = { directory }
  const read = new Set((await client.config.get({ location })).filter((entry) => entry.type === "document" && entry.path).map((entry) => real(entry.path)))
  const project = (await client.location.get({ location })).project?.id
  for (const file of files(directory, project)) if (existsSync(file) && !read.has(real(file))) return file
}

/** A configuration's text as OpenCode takes it: with comments, trailing commas, and its {env:...} and {file:...} outside a string too. Throws where it is none. */
function parsed(text) {
  const outside = (pattern, by) => (text = text.replace(new RegExp(/("(?:\\.|[^"\\])*")/.source + "|" + pattern.source, "g"), (all, string) => string ?? by))
  text = text.replace(/^\uFEFF/, "")
  outside(/\/\/[^\n]*|\/\*[^]*?\*\//, " ")
  outside(/\{(?:env|file):[^}]*\}/, "null")
  outside(/,(?=\s*[}\]])/, "")
  return JSON.parse(text)
}

/** What OpenCode takes for a model (2.6.3). It leaves out any other value without a word in its window, and goes on as if none were named. */
const isModel = (value) =>
  typeof value === "string" ? /^[^/#]+\/[^#]+(?:#[^#]+)?$/u.test(value) : [value?.providerID, value?.model].every((part) => typeof part === "string" && part.length > 0)

/** Whether a configuration names a model, for all sessions or for an agent, by a value that is none, and that OpenCode has none for either: it fills in an {env:...} first. */
const misnamed = (config, taken) =>
  [[config, taken], ...["agents", "agent", "mode"].flatMap((key) => Object.entries(config?.[key] ?? {}).map(([name, agent]) => [agent, taken?.agents?.[name]]))]
    .some(([item, its]) => item && typeof item === "object" && Object.hasOwn(item, "model") && !isModel(item.model) && !its?.model)

/** A configuration whose model OpenCode left out; the variable the launch gives one in is looked at as well. */
async function misled(client, directory) {
  const read = (await client.config.get({ location: { directory } })).filter((entry) => entry.type === "document" && entry.path && existsSync(entry.path))
  for (const [name, taken, text] of [...read.map((entry) => [entry.path, entry.info, () => readFileSync(entry.path, "utf8")]), ["OPENCODE_CONFIG_CONTENT", undefined, () => process.env.OPENCODE_CONFIG_CONTENT]])
    try { if (misnamed(parsed(text()), taken)) return name } catch { return name }
}

async function send(context, options) {
  const { directory } = context.location ?? context.data.location.default()
  const { client } = context
  // What SicTerm names ranks above every file.
  const file = options.model ? undefined : await leftOut(client, directory)
  if (file) throw new Held("config", file)
  const wrong = options.model ? undefined : await misled(client, directory)
  if (wrong) throw new Held("value", wrong)
  // SicTerm may give the start up at any time, while the session is being created too.
  const open = () => { if (!isOpen(options)) throw new Held("late") }
  const current = context.ui.model.current()
  open()
  await client.session.create({
    id: options.session, location: { directory },
    ...(current ? { model: { providerID: current.providerID, id: current.modelID, variant: current.variant } } : {}),
  })
  open()
  context.ui.router.navigate({ type: "session", sessionID: options.session })
  await client.session.prompt({ sessionID: options.session, id: messageOf(options), text: options.prompt })
}

/** How often the notice is given anew while the prompt waits. It shows a little longer, so it stays until then and is gone soon after: OpenCode lets a plugin give a notice, not take one back. */
const NOTICE_EVERY = 1_500

/** Until the prompt is sent, OpenCode's window looks as if nothing were to come. */
function waiting(context, every = NOTICE_EVERY) {
  const show = () => {
    try { context.ui.toast.show({ message: "SicTerm sends the first message once OpenCode has loaded its model.", duration: every + 500 }) } catch {}
  }
  const timer = setInterval(show, every)
  timer.unref?.()
  return () => clearInterval(timer)
}

const BEGUN = Symbol.for("sicterm.start")

export default {
  id: "sicterm.start",
  setup: (context) => {
    const options = given()
    // Set up again when OpenCode loads its plugins anew.
    if (!options || globalThis[BEGUN] || !isOpen(options)) return
    globalThis[BEGUN] = true
    const over = waiting(context, options.noticeEvery)
    // Nothing waits for it: OpenCode's window goes on loading.
    void send(context, options).catch((error) => say(options, error instanceof Held ? error.word : { held: "failed" })).finally(over)
  },
}
