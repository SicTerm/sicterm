// SicTerm's plugin for an OpenCode sub-agent, given for one launch in OPENCODE_CONFIG_CONTENT and installed nowhere. The sub-agent's first prompt is in
// the plugin's options and nowhere else, so an OpenCode that does not load the plugin has nothing to send. Its window's part (tui.js) sends the prompt;
// this part looks at it before OpenCode accepts it, gives the session the model that is meant, and stops the prompt where that model is not
// certain or not there. OpenCode's window by itself takes another model without a word then, its own free ones first (seen with 2.6.3).
//
// The model that is meant is the first that is named by: SicTerm, the session's agent, OpenCode's configuration, the model last picked in OpenCode's
// window. Only that one: no lower one takes its place. Where all four are known to name none, OpenCode's own default is what the user goes by:
// the first of its list, once the list is whole.
import { readFile } from "node:fs/promises"
import { homedir } from "node:os"
import { join } from "node:path"
import { Held, isOpen, isStart, messageOf, say, wasSent } from "./start.js"

/** How long a model that is meant and not in the list may take to come: some providers look for theirs only after the start. */
const COMES_WITHIN = 10_000

const named = (model) => (model?.providerID && (model.id ?? model.modelID ?? model.model) ? { providerID: model.providerID, id: model.id ?? model.modelID ?? model.model, variant: model.variant } : null)
const same = (one, other) => one.providerID === other?.providerID && one.id === other?.id
const variant = (model) => (model?.variant && model.variant !== "default" ? model.variant : undefined)
const list = (answer) => (Array.isArray(answer) ? answer : answer?.data ?? [])

/** The model last picked in OpenCode's window; null when none ever was. Using the default leaves none there. */
async function picked() {
  let text
  try {
    text = await readFile(join(process.env.XDG_STATE_HOME || join(homedir(), ".local", "state"), "opencode", "model.json"), "utf8")
  } catch (error) {
    if (error?.code === "ENOENT") return null
    throw new Held("recent")
  }
  let recent
  try { recent = JSON.parse(text)?.recent ?? [] } catch { throw new Held("recent") }
  if (!Array.isArray(recent) || (recent.length > 0 && !named(recent[0]))) throw new Held("recent")
  return named(recent[0])
}

/** The model the configuration names, whether OpenCode has it or not. It is seen only by a part of the model list added after the configuration's own, so not at the start. */
async function configured(host) {
  let model, seen = false
  const added = await host.model.transform((models) => {
    model = models.default.get()
    seen = true
  })
  await host.model.list()
  await added?.dispose?.()
  if (!seen || (model && !named(model))) throw new Held("failed")
  return named(model)
}

/** The session's agent, which the session is given when it has none: the one OpenCode would begin with. */
async function agentOf(host, session) {
  let agent
  try {
    if (session.agent) {
      const answer = await host.agent.get({ agentID: session.agent })
      agent = answer?.data ?? answer
    } else {
      agent = list(await host.agent.list()).find((item) => item.mode !== "subagent" && !item.hidden)
      if (agent?.id) await host.session.switchAgent({ sessionID: session.id, agent: agent.id })
    }
  } catch {}
  if (!agent?.id) throw new Held("agent")
  return agent
}

/** Gives the session the model that is meant, or throws. */
async function settle(host, options, sessionID, comesWithin) {
  const session = await host.session.get({ sessionID })
  if (!session) throw new Held("failed")
  const agent = await agentOf(host, { ...session, id: sessionID })
  const meant = named(options.model) ?? named(agent.model) ?? (await configured(host)) ?? (await picked())
  const models = async () => list(await host.model.list()).map(named).filter(Boolean)
  let right = meant ?? (await models())[0]
  if (!right) throw new Held("none")
  for (const until = Date.now() + comesWithin; !(await models()).some((model) => same(model, right)); ) {
    if (Date.now() >= until) throw new Held("missing", right.providerID + "/" + right.id)
    await new Promise((resolve) => setTimeout(resolve, 250))
  }
  const now = named(session.model)
  if (!same(right, now) || (variant(right) && variant(right) !== variant(now)))
    await host.session.switchModel({ sessionID, model: { providerID: right.providerID, id: right.id, variant: variant(right) } })
  if (!same(right, named((await host.session.get({ sessionID }))?.model))) throw new Held("failed")
}

export default {
  id: "sicterm.start",
  setup: async (host) => {
    const options = host.options
    // One that was given up, before this part was even set up, may still be sent by the window's part: that prompt is refused here all the same.
    if (!isStart(options) || wasSent(options)) return
    const calls = [host.session?.hook, host.session?.get, host.session?.switchModel, host.session?.switchAgent, host.agent?.get, host.agent?.list, host.model?.list, host.model?.transform]
    if (!calls.every((member) => typeof member === "function")) {
      const held = new Held("calls")
      say(options, held.word)
      // A plugin that failed has no part in the window either, so nothing is sent.
      throw held
    }
    let sent = false
    await host.session.hook("prompt", async (event) => {
      // What the user writes there is theirs, whatever became of the start.
      if (event.sessionID !== options.session || (event.messageID !== messageOf(options) && event.prompt?.text !== options.prompt) || sent || wasSent(options)) return
      try {
        if (!isOpen(options)) throw new Held("late")
        await settle(host, options, event.sessionID, options.comesWithin ?? COMES_WITHIN)
      }
      catch (error) {
        const held = error instanceof Held ? error : new Held("failed")
        say(options, held.word)
        throw held
      }
      // The one word decides: where SicTerm's is there first, the start was given up.
      if (!say(options, { sent: true })) throw new Held("late")
      sent = true
    })
  },
}
