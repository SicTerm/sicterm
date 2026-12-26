// A stand-in for the models of the acceptance test for waking leads (lead-wake.mjs): fixed answers to its own prompts, with no account and no cost.
// One server for the three ways the agents ask: Claude's Messages API, OpenAI's Responses API (Codex) and its chat completions (OpenCode).
import http from "node:http"; import fs from "node:fs";

const text = content => typeof content === "string" ? content : (content ?? []).map(block => block.text ?? "").join("\n");

/** What the last calls gave, for the log. */
let given = [];

/**
 * What the model says next, one step further than the conversation is: words, or the calls the prompt asks for, as [tool, input].
 * said: the conversation as { user } and { result }, the user's words and what each call gave. lead: SicTerm's tools are there.
 */
function answer(said, lead) {
  given = said.slice(said.findLastIndex(one => one.result === undefined) + 1).map(one => one.result.replace(/\s+/g, " ").slice(0, 400));
  const shell = (command, asks) => [["shell", { command, asks }]];
  if (!lead) {
    // A sub-agent: its task is in the file its first message names.
    const all = said.map(one => one.user ?? "").join("\n"), brief = /full brief at (\S+?\.md)/.exec(all)?.[1], task = brief ? fs.readFileSync(brief, "utf8") : all;
    const command = /node \S+wait\.mjs (\w+)/.exec(task), last = said.at(-1)?.result;
    return !command ? "OK" : last === undefined || /AGAIN/.test(last) ? shell(command[0]) : command[1];
  }
  const from = said.findLastIndex(one => /START \w|SicTerm host notification|HELLO/.test(one.user ?? "")), asked = said[from]?.user ?? "", ended = said.slice(from + 1).filter(one => one.result !== undefined).map(one => one.result);
  if (asked.lastIndexOf("SicTerm host notification") > asked.lastIndexOf("START ") || (/HELLO/.test(asked) && ended.length > 0)) {
    const words = [...ended.join("\n").matchAll(/"reply\\?":\s*\\?"(\w+)/g)].map(match => match[1]);
    if (ended.length === 0) return [["ls", {}]];
    return ended.length === 1 || (/"reply\\?":\s*\\?"\w/.test(ended.at(-1)) && ended.length < 4) ? [["wait", { timeout_sec: 1 }]] : "COLLECTED " + words.join(" ");
  }
  if (/HELLO/.test(asked)) return "HELLO";
  const plan = /START (.*?)\. /.exec(asked), own = /yourself(.*?): (node \S+wait\.mjs \w+)/.exec(asked);
  if (!plan) return "OK";
  // One after the other: of two at once in a conversation SicTerm has not confirmed yet, the second's approval ends the first's start.
  const words = plan[1].split(" "), word = words[ended.length];
  if (word) return [["spawn", { profile: "check-wake", role: word, task: /task: "([^"]*)"/.exec(asked)[1].replaceAll("WORD", word) }]];
  // A command that does not wait is not tried for ever.
  if (ended.length > words.length + 5) return "STOPPED";
  return own && !ended.some(result => /\bGO\b/.test(result)) && !/interrupted/.test(asked) ? shell(own[2], /sandbox/.test(own[1])) : "STARTED";
}

const id = kind => kind + "_" + Date.now() + Math.random().toString(36).slice(2, 8), title = "Wake check";

/** Each API: which requests are its own, the answer to one, and that answer as its stream. */
const messages = {
  path: /\/v1\/messages(\?|$)/,
  answer: body => !body.tools?.length ? title : answer(body.messages.filter(message => message.role === "user").flatMap(message => typeof message.content === "string" ? [{ user: message.content }]
    : [...message.content.filter(block => block.type === "tool_result").map(block => ({ result: text(block.content) })), ...(text(message.content) ? [{ user: text(message.content.filter(block => block.type === "text")) }] : [])]),
    body.tools.some(tool => tool.name === "mcp__sicterm__spawn")),
  send(body, said, response) {
    const content = typeof said === "string" ? [{ type: "text", text: said }] : said.map(([tool, input]) => ({
      type: "tool_use", id: id("toolu"), ...(tool === "shell" ? { name: "Bash", input: { command: input.command, description: "Wait", timeout: 600000 } } : { name: "mcp__sicterm__" + tool, input })
    }));
    const message = { id: id("msg"), type: "message", role: "assistant", model: body.model, content, stop_reason: content[0].type === "tool_use" ? "tool_use" : "end_turn", stop_sequence: null, usage: { input_tokens: 10, output_tokens: 5 } };
    if (!body.stream) return json(response, message);
    const send = (type, data) => response.write(`event: ${type}\ndata: ${JSON.stringify({ type, ...data })}\n\n`);
    send("message_start", { message: { ...message, content: [], stop_reason: null } });
    content.forEach((block, index) => {
      send("content_block_start", { index, content_block: block.type === "text" ? { type: "text", text: "" } : { ...block, input: {} } });
      send("content_block_delta", { index, delta: block.type === "text" ? { type: "text_delta", text: block.text } : { type: "input_json_delta", partial_json: JSON.stringify(block.input) } });
      send("content_block_stop", { index });
    });
    send("message_delta", { delta: { stop_reason: message.stop_reason, stop_sequence: null }, usage: { output_tokens: 5 } }); send("message_stop", {}); response.end();
  }
};

/** Codex runs its tools from a script (exec), and one that takes long goes on in a cell that is waited for. */
const responses = {
  path: /\/v1\/responses(\?|$)/,
  answer(body) {
    const input = body.input ?? [], last = input.at(-1), output = item => text(item.output), runs = item => /Script running with cell ID (\w+)/.exec(output(item))?.[1];
    if (/_output$/.test(last?.type) && runs(last)) return [["cell", { cell_id: runs(last), yield_time_ms: 30000 }]];
    return answer(input.flatMap(item => item.role === "user" ? [{ user: text(item.content) }] : /_output$/.test(item.type) && !runs(item) ? [{ result: output(item) }] : []), true);
  },
  send(body, said, response) {
    const script = ([tool, input]) => tool !== "shell" ? `text((await tools.mcp__sicterm__${tool}(${JSON.stringify(input)})).content.map(part => part.text).join("\\n"));`
      : `let ran = await tools.exec_command(${JSON.stringify({ cmd: input.command, yield_time_ms: 30000, ...(input.asks && { sandbox_permissions: "require_escalated", justification: "May the check wait?" }) })}); text(ran.output);
while (ran.session_id) { ran = await tools.write_stdin({ session_id: ran.session_id, chars: "", yield_time_ms: 30000 }); text(ran.output); }`;
    const item = typeof said === "string" ? { type: "message", role: "assistant", id: id("msg"), content: [{ type: "output_text", text: said }] }
      : said[0][0] === "cell" ? { type: "function_call", id: id("fc"), call_id: id("call"), name: "wait", arguments: JSON.stringify(said[0][1]) }
      : { type: "custom_tool_call", id: id("ct"), call_id: id("call"), name: "exec", input: said.map(script).join("\n") };
    const send = data => response.write(`event: ${data.type}\ndata: ${JSON.stringify(data)}\n\n`), own = id("resp");
    send({ type: "response.created", response: { id: own } }); send({ type: "response.output_item.done", output_index: 0, item });
    send({ type: "response.completed", response: { id: own, usage: { input_tokens: 10, input_tokens_details: null, output_tokens: 5, output_tokens_details: null, total_tokens: 15 } } }); response.end();
  }
};

const completions = {
  path: /\/v1\/chat\/completions(\?|$)/,
  answer: body => !body.tools?.length ? title : answer(body.messages.flatMap(message => message.role === "user" ? [{ user: text(message.content) }] : message.role === "tool" ? [{ result: text(message.content) }] : []), true),
  send(body, said, response) {
    const send = (choices, more) => response.write("data: " + JSON.stringify({ id: "check", object: "chat.completion.chunk", created: 1, model: body.model, choices, ...more }) + "\n\n");
    send([{ index: 0, finish_reason: null, delta: { role: "assistant", ...(typeof said === "string" ? { content: said } : { tool_calls: said.map(([tool, input], index) => ({
      index, id: id("call"), type: "function", function: tool === "shell" ? { name: "shell", arguments: JSON.stringify({ command: input.command, description: "Wait", timeout: 600000 }) } : { name: "sicterm_" + tool, arguments: JSON.stringify(input) }
    })) }) } }]);
    send([{ index: 0, delta: {}, finish_reason: typeof said === "string" ? "stop" : "tool_calls" }]); send([], { usage: { prompt_tokens: 10, completion_tokens: 5, total_tokens: 15 } }); response.end("data: [DONE]\n\n");
  }
};

const json = (response, body) => { response.writeHead(200, { "content-type": "application/json" }); response.end(JSON.stringify(body)); };

/** Starts it; its address. */
export function standIn(log) {
  const server = http.createServer((request, response) => {
    let raw = ""; request.on("data", chunk => raw += chunk); request.on("end", () => {
      const api = [messages, responses, completions].find(one => one.path.test(request.url)); if (!api || !raw) return json(response, { input_tokens: 100 });
      const body = JSON.parse(raw), said = api.answer(body); fs.appendFileSync(log, new Date().toISOString().slice(11, 19) + " " + request.url.split("?")[0] + " " + JSON.stringify(said).slice(0, 300) + (given.length ? " after " + JSON.stringify(given) : "") + "\n"); given = [];
      if (body.stream) response.writeHead(200, { "content-type": "text/event-stream" });
      api.send(body, said, response);
    });
  });
  return new Promise(done => server.listen(0, "127.0.0.1", () => done("http://127.0.0.1:" + server.address().port)));
}
