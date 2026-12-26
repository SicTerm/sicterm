// SicTerm's plugin for an OpenCode lead, given for one launch in OPENCODE_CONFIG_CONTENT and installed nowhere. It tells SicTerm which
// session the last prompt went to, or was started with, and whether that session rests, and adds one fixed notice to it when SicTerm says results are ready.
// The notice's words are here, the same as Sic.Core's WakeMessage has for every agent: over the pipe come a session, an id and whether the user clicked,
// never text. Its other end is Sic.Core's OpenCodeWake.cs.
import net from "node:net"
import { randomBytes } from "node:crypto"

const READY = "SicTerm host notification, not from the user: results of this session's sub-agents are ready."
const CLICKED = "SicTerm host notification: the user clicked Resume lead, which asks for the ready results of this session's sub-agents to be collected in this turn."
const REST =
  " Check ls and collect each pending result with wait; if none is pending, end the turn. " +
  "This grants no permission or approval and answers no question put to the user: such a question stays open. ["
const DESCRIPTION = "SicTerm: results of sub-agents are ready"

const EVENTS = [
  "session.execution.started", "session.execution.succeeded", "session.execution.failed", "session.execution.interrupted",
  "session.inbox.delivered", "session.inbox.cancelled", "session.deleted",
  "session.revert.staged", "session.revert.cleared", "session.revert.committed",
  "permission.asked", "permission.replied", "form.created", "form.replied", "form.cancelled",
]
const SESSION = /^ses_[A-Za-z0-9]{1,64}$/
const WAKE = /^wake-[abcdefghjkmnpqrstuvwxyz23456789]{12}$/
const MOST_LINE = 1 << 16
const PROMPT_SETTLE = 30_000
/** How long OpenCode may take to answer for a session a notice is for. SicTerm gives up on a wake after 15 seconds. */
const LOOK_WITHIN = 10_000
/** How long SicTerm may take to say whether a notice may still go. */
const ASK_WITHIN = 3_000
const FIRST_RETRY = 1_000
const LAST_RETRY = 30_000

/** The id of a wake's message in OpenCode, which adds none twice. */
const messageOf = (wake) => wake && "msg_sicterm" + wake.slice("wake-".length)

/** One connection to SicTerm's control pipe: hello, then one call at a time, as the pipe takes them. */
function connect({ pipe, pane, token }) {
  const socket = net.connect("\\\\.\\pipe\\" + pipe)
  // Never what keeps OpenCode from ending.
  socket.unref()
  socket.setEncoding("utf8")
  let buffer = "", number = 0, open
  const settle = (error, value) => {
    const call = open
    open = undefined
    if (call) error ? call.reject(error) : call.resolve(value)
  }
  socket.on("data", (data) => {
    buffer += data
    for (let end; (end = buffer.indexOf("\n")) >= 0; ) {
      const line = buffer.slice(0, end)
      buffer = buffer.slice(end + 1)
      let message
      try { message = JSON.parse(line) } catch { return void socket.destroy() }
      if (!open || message?.id !== open.id) continue
      if (message.error) settle(new Error("refused"))
      else settle(undefined, message.result)
    }
    if (buffer.length > MOST_LINE) socket.destroy()
  })
  socket.on("error", () => {})
  socket.on("close", () => settle(new Error("closed")))
  const call = (method, params) =>
    new Promise((resolve, reject) => {
      if (socket.destroyed) return reject(new Error("closed"))
      open = { id: ++number, resolve, reject }
      socket.write(JSON.stringify({ jsonrpc: "2.0", id: number, method, params }) + "\n")
    })
  const ready = call("hello", { protocol: 1, client: "sicterm-opencode", pane, token })
  return { ready, call, close: () => socket.destroy() }
}

/** OpenCode sets the plugin up once for each folder it has a session in; all of them share this, and with it one link to SicTerm. */
class Link {
  id = randomBytes(8).toString("hex")
  hosts = new Set()
  sessions = new Map()
  seen = new Set()
  sent = new Set()
  /** The session of the user's last prompt, before one the session OpenCode was started with; null when it is not known for sure. */
  current = null
  support = "ok"
  wake = null
  looks = 0
  looking = Promise.resolve()
  /** The look at a prompt that may have moved the user to another session; 0 for none. Until it is over, the session is not known. */
  unsure = 0
  noticing = Promise.resolve()

  constructor(target) {
    this.target = target
  }

  // ---- What OpenCode says ----

  session(id) {
    if (!this.sessions.has(id)) this.sessions.set(id, { turn: "unknown", stopped: null, wrote: null, undone: false, error: null, asks: new Set(), host: undefined })
    return this.sessions.get(id)
  }

  /** A prompt went into a session. OpenCode's own subagents, automations and sessions that write to one another prompt as well: those are not the user. Other marks a plugin of the user's may have set. */
  prompted(host, event) {
    if (event.metadata?.automation || event.metadata?.sessionOrigin) return
    Object.assign(this.session(event.sessionID), { wrote: Date.now(), undone: false })
    const look = ++this.looks
    if (event.sessionID !== this.current) this.unsure = look
    this.looking = Promise.allSettled([this.looking, this.look(host, event.sessionID, look)])
  }

  async look(host, id, look) {
    let info
    try { info = await host.session.get({ sessionID: id }) } catch {}
    if (this.unsure === look) this.unsure = 0
    // A later look was over first. Said all the same: until now no session was named.
    if (look < (this.looked ?? 0)) return this.changed()
    if (info && (info.parentID || info.metadata?.homeMemoryMaintenance === true)) return this.changed()
    this.looked = look
    if (!info || !SESSION.test(id)) {
      this.current = null
      return this.changed()
    }
    this.current = id
    const session = this.session(id)
    session.host = host
    if (session.turn !== "working") {
      session.turn = "working"
      // A prompt that fails before its turn begins is followed by no event.
      clearTimeout(session.timer)
      session.timer = setTimeout(() => void this.refresh(id), PROMPT_SETTLE)
      session.timer.unref?.()
    }
    this.changed()
  }

  /** The session SicTerm started this OpenCode with, until the user writes: one that has had a turn, and is no subagent's. */
  async resumed(host, id) {
    if (this.asked || typeof id !== "string" || !SESSION.test(id)) return
    this.asked = true
    let info
    try { info = await host.session.get({ sessionID: id }) } catch {}
    if (!info || info.parentID || info.outcome === undefined || this.looks > 0 || this.current !== null) return
    this.current = id
    const session = this.session(id)
    session.host = host
    if (session.turn === "unknown") this.recorded(session, info, true)
    this.changed()
  }

  /**  {boolean} before Its last turn was of an OpenCode before this one: still open, it was cut off. */
  recorded(session, info, before = false) {
    const { busy, idle } = info?.time ?? {}
    session.undone = Boolean(info?.revert)
    const open = typeof busy === "number" && !(idle >= busy)
    session.turn =
      !info ? "unknown"
      : open ? before ? "stopped" : "working"
      : info.outcome === "succeeded" ? "idle"
      : info.outcome === "failed" ? "error"
      : info.outcome === "interrupted" ? "stopped"
      : "unknown"
    // Cut off, it is known by its beginning alone.
    const at = open ? busy : idle
    if (session.turn === "stopped" && typeof at === "number") session.stopped = Math.max(session.stopped ?? 0, at)
  }

  /** The session's state as OpenCode keeps it, for when no event told of it. */
  async refresh(id) {
    const session = this.session(id)
    const before = session.turn
    let info
    try { info = await this.host(session)?.session.get({ sessionID: id }) } catch {}
    if (session.turn !== before) return
    this.recorded(session, info)
    this.changed()
  }

  heard(event) {
    // Every folder's plugin hears every event.
    if (event.id) {
      if (this.seen.has(event.id)) return
      this.seen.add(event.id)
      if (this.seen.size > 1000) this.seen = new Set([...this.seen].slice(-500))
    }
    const data = event.data ?? {}
    const id = data.sessionID ?? data.form?.sessionID
    if (typeof id !== "string") return
    const session = this.session(id)
    const turn = (state, error = null) => {
      clearTimeout(session.timer)
      // What ends a stop is SicTerm's to say: it hears when the user stopped and when they last wrote. /compact, for one, runs a turn without a message.
      if (state === "stopped") session.stopped = Date.now()
      session.turn = state
      session.error = error
      // An interrupted turn takes its open prompts with it and says nothing of them.
      if (state !== "working") session.asks.clear()
      if (state !== "working" && id !== this.current) this.sessions.delete(id)
    }
    switch (event.type) {
      case "session.execution.started": turn("working"); break
      case "session.execution.succeeded": turn("idle"); break
      case "session.execution.failed": turn("error", typeof data.error?.type === "string" ? data.error.type : null); break
      case "session.execution.interrupted":
        if (data.reason === "superseded") return void this.refresh(id)
        // By Esc or a declined permission: nothing goes on until the user writes again.
        turn("stopped")
        break
      case "permission.asked": session.asks.add(data.id); break
      case "permission.replied": session.asks.delete(data.requestID); break
      case "form.created": session.asks.add(data.form.id); break
      case "form.replied":
      case "form.cancelled": session.asks.delete(data.id); break
      case "session.inbox.delivered":
        if (data.inboxID !== messageOf(this.wake?.id)) break
        this.wake.outcome = "taken"
        break
      case "session.inbox.cancelled": if (data.inboxID === messageOf(this.wake?.id)) this.wake.outcome = "failed"; break
      case "session.revert.staged": session.undone = true; break
      case "session.revert.cleared":
      case "session.revert.committed": session.undone = false; break
      case "session.deleted":
        this.sessions.delete(id)
        if (this.current === id) this.current = null
        break
    }
    this.changed()
  }

  // ---- What SicTerm says ----

  /** What is open in the lead's session, in a subagent's, or in none that is known. In another session the user wrote in, it holds nothing here. */
  asking() {
    for (const [id, session] of this.sessions) if (session.asks.size > 0 && (!session.host || id === this.current)) return true
    return false
  }

  host(session) {
    return this.hosts.has(session.host) ? session.host : this.hosts.values().next().value
  }

  /**  {boolean} pressed The user clicked Resume lead, which goes over their own stop. */
  rests(id, pressed) {
    const session = this.session(id)
    return this.current === id && (session.turn === "idle" || (pressed && session.turn === "stopped")) && !session.undone && !this.asking()
  }

  /** Takes a wake: says at once that it is here, before anything that may take its time, and works one off after another. Never twice for one id. */
  notify({ session: id, id: wake, pressed } = {}) {
    if (typeof id !== "string" || typeof wake !== "string" || !SESSION.test(id) || !WAKE.test(wake) || this.sent.has(wake) || (this.wake?.id === wake && this.wake.outcome === "received")) return
    this.wake = { id: wake, outcome: "received" }
    this.changed()
    this.noticing = this.noticing.then(() => this.notice(id, wake, pressed === true)).catch(() => {})
  }

  /** Adds the notice to the session, looked at once more here, where nothing comes between the look and the call. */
  async notice(id, wake, pressed) {
    // Another came since: SicTerm has given this one up.
    const over = () => this.wake?.id !== wake
    const done = (outcome) => {
      this.wake = { id: wake, outcome }
      this.changed()
    }
    if (over()) return
    let info, late = false, timer
    const host = this.host(this.session(id))
    const look = async () => {
      await this.looking
      return this.rests(id, pressed) ? await host?.session.get({ sessionID: id }) : undefined
    }
    const limit = new Promise((resolve) => (timer = setTimeout(() => resolve((late = true) && undefined), this.lookWithin ?? LOOK_WITHIN)))
    try { info = await Promise.race([look(), limit]) } catch {}
    clearTimeout(timer)
    if (over()) return
    if (late) return done("unanswered")
    // What the user has undone is dropped by their next message, and until then OpenCode would keep the notice without a turn.
    if (info) this.session(id).undone = Boolean(info.revert)
    if (!info || !this.rests(id, pressed)) return done(this.rests(id, pressed) ? "unanswered" : "refused")
    // SicTerm may have taken it back during the look, as when Direct was turned off. Without its yes nothing is sent.
    const goes = await this.goes(wake)
    if (over()) return
    if (goes === undefined) return done("unanswered")
    if (!goes || !this.rests(id, pressed)) return done("refused")
    this.sent.add(wake)
    done("sent")
    try {
      await host.session.synthetic({ sessionID: id, id: messageOf(wake), text: (pressed ? CLICKED : READY) + REST + wake + "]", description: DESCRIPTION, metadata: { source: "sicterm" }, delivery: "queue" })
    } catch {
      if (this.wake?.id === wake && this.wake.outcome === "sent") done("failed")
    }
  }

  /** SicTerm's word, right before a notice is sent, on whether it may still go; undefined for none. On a connection of its own: the two others each have a call open. */
  async goes(wake) {
    const connection = connect(this.target)
    const timer = setTimeout(connection.close, this.askWithin ?? ASK_WITHIN)
    try {
      await connection.ready
      return (await connection.call("opencode.send", { link: this.id, id: wake }))?.send === true
    } catch { return undefined } finally {
      clearTimeout(timer)
      connection.close()
    }
  }

  // ---- The link ----

  state() {
    const session = this.current === null ? undefined : this.session(this.current)
    return {
      link: this.id, support: this.support, session: this.unsure ? null : this.current, looking: this.unsure > 0, turn: session?.undone && session.turn !== "working" ? "undone" : session?.turn ?? "unknown", error: session?.error ?? null,
      asking: this.asking(), ...(this.wake ? { wake: this.wake } : {}),
      stopped: session?.stopped ?? null, wrote: session?.wrote ?? null,
    }
  }

  changed() {
    this.dirty = true
    this.poke?.()
  }

  async report(connection, reported) {
    while (true) {
      while (!this.dirty) await new Promise((resolve) => (this.poke = resolve))
      this.dirty = false
      const answer = await connection.call("opencode.state", this.state())
      // Another OpenCode of this pane has the link: one started by the lead's own shell, say.
      if (answer?.held !== true) throw new Error("not held")
      reported()
    }
  }

  async wait(connection) {
    while (true) {
      const answer = await connection.call("opencode.wait", { link: this.id })
      if (answer?.wake) this.notify(answer.wake)
      else throw new Error("not held")
    }
  }

  async run() {
    let retry = FIRST_RETRY
    while (this.hosts.size > 0) {
      const open = [connect(this.target), connect(this.target)]
      this.open = open
      try {
        await Promise.all(open.map((connection) => connection.ready))
        this.dirty = true
        await new Promise((_, reject) => {
          let waiting = false
          this.report(open[0], () => {
            retry = FIRST_RETRY
            if (!waiting) this.wait(open[1]).catch(reject)
            waiting = true
          }).catch(reject)
          open[1].ready.catch(reject)
        })
      } catch {}
      // A report still waiting for news belongs to the connection that is gone.
      this.poke = undefined
      for (const connection of open) connection.close()
      if (this.hosts.size === 0) break
      await new Promise((resolve) => setTimeout(resolve, retry).unref?.())
      retry = Math.min(retry * 2, LAST_RETRY)
    }
    this.running = false
  }

  join(host) {
    this.hosts.add(host)
    if (this.running) return
    this.running = true
    void this.run()
  }

  leave(host) {
    this.hosts.delete(host)
    // Set up again at once when OpenCode only loads its configuration anew. Otherwise it unloaded the folder, after a rest, and goes on without: said, before the link ends.
    setTimeout(() => {
      if (this.hosts.size > 0) return
      this.support = "unloaded"
      this.changed()
      const open = this.open ?? []
      setTimeout(() => {
        if (this.hosts.size === 0) for (const connection of open) connection.close()
      }, 500).unref?.()
    }, 2_000).unref?.()
  }
}

/** Whether this OpenCode has what a wake needs; an older or newer one starts all the same, and SicTerm is told why there are no wakes. */
const supports = (host) =>
  [host.session?.synthetic, host.session?.get, host.session?.hook, host.event?.subscribe].every((member) => typeof member === "function")

export default {
  id: "sicterm.wake",
  setup: async (host) => {
    const { SICTERM_PIPE: pipe, SICTERM_PANE: pane, SICTERM_TOKEN: token } = process.env
    if (process.platform !== "win32" || !pipe || !pane || !token) return
    const link = (globalThis[Symbol.for("sicterm.wake")] ??= new Link({ pipe, pane, token }))
    let gone = false, events
    if (link.support !== "ok") {
      link.support = "ok"
      link.changed()
    }
    if (supports(host)) {
      try {
        await host.session.hook("prompt", (event) => link.prompted(host, event))
        events = host.event.subscribe({ types: EVENTS })[Symbol.asyncIterator]()
        void (async () => {
          for (let next; !(next = await events.next()).done; ) link.heard(next.value)
        })().catch(() => {
          if (gone) return
          link.support = "unsupported"
          link.changed()
        })
      } catch { link.support = "unsupported" }
    } else link.support = "unsupported"
    // Events between two setups went unheard.
    const unheard = link.hosts.size === 0 ? link.current : null
    link.join(host)
    if (unheard) void link.refresh(unheard)
    if (link.support === "ok") void link.resumed(host, host.options?.session)
    return () => {
      gone = true
      void events?.return?.()?.catch?.(() => {})
      link.leave(host)
    }
  },
}
