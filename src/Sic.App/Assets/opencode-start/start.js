// What both parts of SicTerm's plugin for an OpenCode sub-agent share: what the launch gave it, and the word it leaves SicTerm.
import { existsSync, readFileSync, writeFileSync } from "node:fs"
import { dirname } from "node:path"

/** Why a prompt is not sent, and what the reason is about; Sic.Core's OpenCodeStart has the sentences. */
export class Held extends Error {
  constructor(held, about) {
    super("SicTerm: the first prompt is not sent (" + held + ")")
    this.word = about === undefined ? { held } : { held, about }
  }
}

/** Whether these are the options of a start with a first prompt. */
export const isStart = (options) => options?.sicterm === "start" && [options.session, options.prompt, options.word].every((value) => typeof value === "string" && value.length > 0)

/** Whether this start is still to be made: there is no word of it yet. An OpenCode that a command of the sub-agent starts has the same options, and finds the word there. */
export const isOpen = (options) => existsSync(dirname(options.word)) && !existsSync(options.word)

/** Whether the prompt went out: the word says so. No word, or none that can be read, is no sign of it. */
export function wasSent(options) {
  try { return JSON.parse(readFileSync(options.word, "utf8")).sent === true } catch { return false }
}

/** The id the first prompt goes by in OpenCode: its text may have been changed by another plugin before this one sees it. */
export const messageOf = (options) => "msg_sicstart" + options.session.replace(/^ses_/, "")

/** Leaves the start's one word. False when there is one, SicTerm's own among them: it writes one when it gives the start up. */
export function say(options, word) {
  try {
    writeFileSync(options.word, JSON.stringify(word), { flag: "wx" })
    return true
  } catch { return false }
}
