// What differs from agent to agent in the acceptance test for waking leads (lead-wake.mjs). The steps and what they measure are the same for all.
import fs from "node:fs"; import path from "node:path"; import { DatabaseSync } from "node:sqlite";

const user = process.env.USERPROFILE;
const found = new Map();
/** The .jsonl under a folder whose name holds the session's id, as text. */
function find(folder, session) {
  if (!session || !fs.existsSync(folder)) return "";
  if (!found.has(session)) { const file = fs.readdirSync(folder, { recursive: true }).find(name => name.includes(session) && name.endsWith(".jsonl")); if (!file) return ""; found.set(session, path.join(folder, file)); }
  return fs.readFileSync(found.get(session), "utf8");
}

/** Codex: what SicTerm's tools do unasked, whatever its own option for all of them says. */
const codexTools = ["spawn", "send", "close", "interrupt"].flatMap(tool => ["-c", `mcp_servers.sicterm.tools.${tool}.approval_mode="approve"`]);

/**
 * model: the cheapest one the agent has. arguments: a lead's options, under which SicTerm's tools and `node` run without a question; asking: the same, with
 * a question before `node`, and asks: the words that have the lead ask it, where its options alone do not. allow: the keys that answer it with yes.
 * stop: the keys that stop a turn, each by itself. fresh: the command that begins another conversation. env: variables for the SicTerm that starts it.
 * afterEsc: the reason kept in place of Resume lead after Esc, for an agent that then takes no wake. transcript: a conversation's record as text, to look for a draft in.
 * standIn: the agent with the stand-in for its model at an address, and with a home of its own in a folder: the variables, and the model's name where it needs another.
 */
export const agents = {
  claude: {
    model: "haiku", arguments: model => ["--model", model, "--permission-mode", "acceptEdits", "--allowedTools", "mcp__sicterm,Bash(node *)"],
    asking: model => ["--model", model, "--permission-mode", "default", "--allowedTools", "mcp__sicterm", "--disallowedTools", "PowerShell"],
    allow: "1", stop: ["\u001b"], fresh: "/clear", transcript: session => find(path.join(user, ".claude", "projects"), session), standIn: { env: () => ({}) }
  },
  codex: {
    model: "gpt-6-luna", arguments: model => ["-m", model, "-c", "model_reasoning_effort=\"low\"", "-s", "read-only", "-a", "never", "-c", "windows.sandbox=\"unelevated\"", ...codexTools],
    asking: model => ["-m", model, "-c", "model_reasoning_effort=\"low\"", "-s", "read-only", "-a", "on-request", ...codexTools], asks: ", outside the sandbox, which I am to be asked for",
    allow: "y", stop: ["\u001b"], fresh: "/new", afterEsc: /takes no wake until a message is typed/,
    transcript: (session, home) => find(path.join(home ?? path.join(user, ".codex"), "sessions"), session),
    standIn: {
      model: "gpt-6.3-astra",
      env(home, address, folder) {
        fs.writeFileSync(path.join(home, "config.toml"), `model_provider = "check"\ncheck_for_update_on_startup = false\n[model_providers.check]\nname = "check"\nbase_url = "${address}/v1"\nwire_api = "responses"\n`
          + `[projects.'${folder.toLowerCase()}']\ntrust_level = "trusted"\n[tui]\nscreen_reader_detection_done = true\n`);
        return { CODEX_HOME: home };
      }
    }
  },
  opencode: {
    model: "opencode/big-pickle", arguments: () => [], asking: () => [],
    // Its model and what it may run come from its settings alone: a layer of them for the SicTerm that starts it, and so for every OpenCode pane there.
    env: (model, ask) => ({ OPENCODE_CONFIG_CONTENT: JSON.stringify({ model, permissions: [{ action: "shell", resource: "*", effect: ask ? "ask" : "allow" }] }) }),
    allow: "\r", stop: ["\u001b", "\u001b"], fresh: "/new",
    transcript: (session, home) => {
      const file = path.join(home ? path.join(home, "data") : path.join(user, ".local", "share"), "opencode", "opencode.db"); if (!session || !fs.existsSync(file)) return "";
      const db = new DatabaseSync(file, { readOnly: true });
      try { return db.prepare("select data from session_message where session_id = ?").all(session).map(row => row.data).join("\n"); } finally { db.close(); }
    },
    standIn: {
      model: "check/check",
      env(home, address) {
        fs.mkdirSync(path.join(home, "config", "opencode"), { recursive: true });
        fs.writeFileSync(path.join(home, "config", "opencode", "opencode.json"), JSON.stringify({ providers: { check: { name: "Check", package: "@ai-sdk/openai-compatible", settings: { baseURL: address + "/v1", apiKey: "none" }, models: { check: { name: "Check" } } } } }));
        return { XDG_DATA_HOME: path.join(home, "data"), XDG_STATE_HOME: path.join(home, "state"), XDG_CONFIG_HOME: path.join(home, "config"), XDG_CACHE_HOME: path.join(home, "cache"),
          OPENCODE_DISABLE_CLAUDE_CODE: "1", OPENCODE_DISABLE_AUTOUPDATE: "1", OPENCODE_DISABLE_MODELS_FETCH: "1" };
      }
    }
  },
  agy: {
    model: "gemini-3.8-flash", arguments: model => ["--model", model, "--mode", "auto"],
    asking: model => ["--model", model, "--mode", "accept-edits"], allow: "\r", stop: ["\u001b"], fresh: "/clear", afterEsc: /stopped before its end/,
    transcript: session => find(path.join(user, ".gemini", "antigravity-cli", "brain", session ?? "-"), "transcript_full")
  }
};
