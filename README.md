<p align="center">
  <img src="docs/brand/github/mark-onlight.svg#gh-light-mode-only" alt="SicTerm" width="112" height="112">
  <img src="docs/brand/github/mark-ondark.svg#gh-dark-mode-only" alt="SicTerm" width="112" height="112">
</p>

# SicTerm

**Super-Intelligent-Chat Terminal.** Run and resume Antigravity, Claude Code, Codex, Grok and OpenCode terminal sessions side by side in one Windows app, and search every conversation they have saved.

SicTerm runs the coding agents already installed on the PC, signed in with their own accounts, in tabs and split panes next to PowerShell. Conversations come from each agent's own saved history, which SicTerm reads but never changes, and resume through the agent itself in the folder they belong to. A local search index of that history, rebuilt from it at any time, makes every agent's conversations searchable in one place. SicTerm calls no model or AI service itself. Its only network request of its own is to GitHub, to check for updates.

**Status:** preview (0.9.x) for Windows 11 on x64. ARM64 PCs run it under emulation.

More about SicTerm is at [sicterm.app](https://sicterm.app).

## 🧩 One window for every agent

- **Agents side by side.** Up to 16 panes per tab, split right or down. Drag a tab or a pane to rearrange it, or gather every tab that shares a folder into one (F6).
- **Every conversation in one list.** The Sessions panel lists each agent's saved conversations, searchable by title, folder and content, and grouped by folder, day or agent. Any of them can be pinned or renamed. Resume opens the exact conversation in a tab or a split. A complete scan normally drops conversations removed in their agent. A conversation pinned individually or held in a pinned tab stays searchable and marked as removed, with Resume off. Unpinning the last pin on a removed conversation asks before deleting SicTerm’s copy. Sessions offers Keep or Remove all when an agent’s history is empty or the first complete scan after upgrading from 0.9.66 or earlier finds missing conversations. The same safeguard applies when at least five conversations disappear in one scan and they account for more than half the agent’s live unpinned history. Keep leaves those copies searchable until individually removed. Remove all asks for confirmation and skips pinned copies.
- **Quit and pick up where it left off.** Quitting asks each agent to save its session first. The next launch restores every tab without starting anything, and Resume all (F5) brings them back. Continue recent work on Home lists up to three recent sessions that are available to reopen.
- **A clear signal when an agent needs attention.** A ring spins on a tab while its agent works, the dot turns yellow when a turn ends out of view, and a sound plays. Another sound plays when an agent needs input. Both are on by default, and each can be changed or turned off in Settings → Alerts. Claude Code, Codex, OpenCode and Antigravity also report when they are waiting on a permission, a question or a sign-in: the dot turns red and the status bar counts them. Pane headers show the model and how full its context window is for every agent but Grok, and the status bar shows the 5-hour and weekly limits of Claude, ChatGPT and Gemini plans, plus Grok's weekly usage and a pay-as-you-go notice when applicable.
- **Folders decide the workspaces.** Each folder in the Folders list is a workspace with its own tab strip, holding the sessions in that folder or below it. Nothing is created or moved by hand, and a session outside every listed folder goes to Scratch. Switch workspaces from the name at the head of the tab strip, with Ctrl+Shift+A, or with Ctrl+Alt+1 to 9. While the workspace list is out of sight, that name shows a ring when another workspace has an agent working and a dot when one needs attention. Each folder can carry an emoji, a color and a sound, and the first run lists the folders used most in the history.
- **Built for Windows.** Open in SicTerm on File Explorer's right-click menu, a tray icon, full screen (F11), the side panel on either side, tabs at the top or bottom, and every shortcut in one reference (F1).
- **Themes and sounds are plain files.** Built-in themes include SicTerm, Lagoon, Windows, Harbor, Garnet and High Contrast in dark and light, Aurora, Outrun and Paper, and the popular palettes: Catppuccin, Nord, Dracula, Solarized, Gruvbox, Tokyo Night, Rosé Pine and One Half. Any theme can be copied to a file as a starting point (Settings → Appearance → Theme files & export → Export). The sidebar, panel and bars can be frosted or clear, and under either, terminals can be see-through with their text solid (Settings → Appearance).
- **Light, dark and larger text.** Also in Settings → Appearance: Match Windows follows Windows between light and dark within the current theme's family when a matching variant exists; Interface text size sets the size of the window's own text; and Terminal background starts new and resumed sessions in dark or light terminals. An agent that cannot be told to use its light theme stays in a dark one.
- **Agents in WSL2.** Settings → Agents → WSL2 → Enable puts a small helper in a distribution's home folder. New session then offers that distribution's shell and any of the five agents installed there. Their conversations are listed, searched and resumed with the others, marked with the distribution's name. This needs WSL 2 and an x86-64 distribution with glibc, such as Ubuntu. An agent in WSL cannot lead a team, and only Claude Code and Codex can be sub-agents there, in folders added to SicTerm for that distribution.

## 🤝 Agent teams (SicTeams)

SicTeams is optional orchestration. Its switch is in Settings → SicTeams and in Get set up: on in a new install, and as it was after an update. A pane started or resumed while it is on can lead if it runs Claude Code, Codex, OpenCode, or Antigravity with SicTerm's Antigravity plugin installed. Direct, in a pane's header, is off in every pane until it is switched on there. Once it is on, the lead starts sub-agents in visible split panes beside it (or in a tab of their own when the lead's tab has no room), sends them work, waits for their replies and closes them. Sub-agents can be any of the five built-in agents, Grok included, started from profiles that Settings → SicTeams lets agents start or keeps manual only. By default, leads can ask for every built-in profile whose agent is on, and the permission ceiling allowed in the conversation decides which of them start. Leads reach SicTerm through `sic.exe`, a CLI and an MCP server, over a control pipe only the current Windows account can open.

- **Four access levels.** Read-only, Ask, Auto-edit and Auto, by the same names in Settings → SicTeams → Mode, in Get set up, in the question before a sub-agent starts and in each profile's name. The mode is the default ceiling, Ask in a new install. A fifth, YOLO, is there only while YOLO mode is on (below).
- **Consent first.** The first sub-agent in a conversation asks for a ceiling and lists, agent by agent, the profiles that start under it. Save as default there makes that ceiling the mode. Windows and each WSL distribution have their own approval. Settings → SicTeams → Ask before each sub-agent starts has three choices:
  - **Every time** (the default) asks about each later start too, and when SicTerm can confirm the lead's conversation the question also offers Allow for the rest of this conversation.
  - **Once per conversation** lets later starts that approval covers go ahead without another question.
  - **Never (while Direct is on)** asks nothing for built-in profiles that are on. Switching Direct on in a pane is what allows them, on Windows and in every WSL distribution that is on. They start at or below the mode; a higher request is lowered to it, or refused where nothing fits. Custom profiles and changed built-ins are still asked about, each time one starts, and folders, limits and budgets apply as always.
- **When the question always comes, and two profiles to know.** With Every time and Once per conversation, while SicTerm cannot confirm the conversation, as with OpenCode leads and Claude Code leads without SicTerm's status line, every start is asked about. Codex · Read-only, the only built-in profile a Read-only ceiling allows, runs in a sandbox that refuses every write to the workspace; Antigravity · Plan (Auto) starts Antigravity in its planning mode, and only under an Auto ceiling.
- **Per sub-agent.** A lead can ask for a reasoning effort and a model for each sub-agent, and an isolated git worktree so sub-agents editing one folder in parallel do not collide.
- **Limits and oversight.** Take over in a sub-agent's pane header stops its lead sending to it until Hand back. Each lead has caps on sub-agents running at once and on sub-agent requests and messages per hour, and Team Comms logs what passes between leads and sub-agents. An optional budget for a plan (Claude, ChatGPT, Antigravity, Grok; off by default) refuses new spawns and sends once a fresh reading shows usage at or above it. These budgets apply only to sub-agents on Windows.
- **After a restart.** Once a lead and its sub-agent are both resumed, the sub-agent joins its lead again when SicTerm can confirm that both are in the conversations they were in and finds the lead's last request in the sub-agent's transcript. The lead can then collect replies that were still waiting. Direct is off after a restart until it is turned on again. The header of a sub-agent that is not joined says so, and its tooltip explains why.
- **Host Auto-Wake** (on by default, Settings → SicTeams → Wake leads when teammates finish). When sub-agent results are ready and their lead is at rest, SicTerm wakes the lead to collect them, whichever of the four lead agents it runs. Nothing is typed into its pane, and a draft in its input box stays. Results wake only the conversation that started the sub-agent. Automatic wakes are limited to 120 an hour per lead unless set otherwise, pause while the lead's plan is at its budget or a budget that is set cannot be checked, and stop after Esc until the next message to the lead. Results not collected for a minute show in the lead's pane and in Team Comms, with Auto-Wake on or off. Where a click can wake the lead, the button is **Resume lead**: it wakes the lead manually, even over those limits, after Esc or with Auto-Wake off. Where it cannot, the lead's pane has no button, only a note that says to send the lead a message to continue or what holds it, and Team Comms offers **Show lead**. A lead that cannot be woken waits for its sub-agents within its turn.

### YOLO mode

**Allow YOLO (unrestricted) mode** is in Settings → SicTeams and Settings → Agents. It is off by default, and turning it on takes a confirmation, because a YOLO agent runs any command, and modifies or deletes any file the account can reach, without asking and without a sandbox. While it is on:

- **Sub-agents.** YOLO is a fifth level above Auto in Mode, in Get set up and in the question before a sub-agent starts, with a profile each for Claude Code, Codex, Antigravity and Grok that can be switched off like any other. One of these that was changed in the settings file and still turns prompts or the sandbox off neither starts nor resumes. OpenCode has nothing wider than its Auto, which starts under the YOLO ceiling too. Codex · YOLO in WSL2 also runs without the sandbox that keeps other sub-agents' briefs from it; every other Codex profile keeps that sandbox. With the mode at YOLO and Ask before each sub-agent starts at Never, a lead with Direct on starts YOLO sub-agents with no question.
- **New sessions.** New session has a **YOLO (skip permissions)** box, unticked each time. It starts the agent with its own switch, in place of any permission or sandbox option set for it in Settings → Agents.
- **A YOLO badge** in the warning color marks the header of every YOLO pane, and the question before a YOLO sub-agent starts.

| Agent | Started with |
| --- | --- |
| Claude Code | `--permission-mode bypassPermissions` |
| Codex | `--dangerously-bypass-approvals-and-sandbox` |
| Antigravity | `--dangerously-skip-permissions` |
| Grok | `--permission-mode bypassPermissions` |
| OpenCode | `--auto` |

An agent can still ask something of its own at its first YOLO start, or be held to a policy an organization sets for it. Turning YOLO mode off moves a YOLO mode back to Ask and calls off any YOLO start that is still being prepared. Agents already running keep their permissions until they are closed. A YOLO session is not resumed while it is off: its pane says so and offers Start new session here, which begins an ordinary one. A session opened again from Sessions is started without the YOLO switch. Codex, though, resumes a conversation with the sandbox and approval last used in it, so one from a YOLO session goes on without either, and without the badge, unless both `--sandbox` and `--ask-for-approval` are set for Codex in Settings → Agents.

Any pane started inside SicTerm, including regular tabs and sub-agents, can run `sic search` and `sic show`, whether SicTeams is on or off. On Windows they cover saved conversations from all agents and folders. In a WSL pane they reach only that distribution's conversations, none of Windows'. Search skips disabled agents. Show can still read a saved conversation by key. On Windows, both commands read SicTerm's local catalog directly. In JSON output, `sic search` returns a `note` and a `results` array.

## ⬇️ Install from the latest release

1. Download `SicTerm-win-Setup.exe` from the [latest release](https://github.com/SicTerm/sicterm/releases/latest) and run it. It installs for the current Windows account only, without admin rights, into `%LOCALAPPDATA%\SicTerm`, with shortcuts in Start and on the desktop.
2. Releases are signed by Christopher Luton through Microsoft's Artifact Signing. SmartScreen builds reputation for a new publisher over its first downloads, so an early download may still show a warning (More info → Run anyway).
3. SicTerm updates itself. It checks every six hours and installs a new version on quit.

On a new PC, Get set up opens after the welcome: step 1 installs PowerShell 7 and the coding agents, step 2 is lead agents and SicTeams. When an install interrupts it, **Continue Get set up** on that install's notice, or at the next launch, opens it where it left off. It is done once it is finished, skipped or closed.

Settings, layout and the search index are kept in `%LOCALAPPDATA%\SuperIntelligentChat` and survive an uninstall.

## 🛠️ Build from source

Building needs Windows 11 with these installed:

```powershell
winget install Microsoft.DotNet.SDK.10
winget install OpenJS.NodeJS.LTS
winget install Microsoft.PowerShell --source winget
```

The .NET SDK version is pinned in [`global.json`](global.json). PowerShell 7 can come from winget, the Microsoft Store, the MSI or a ZIP: the terminal tests find it as SicTerm does, under Program Files or on PATH. `COMMAND_CENTRAL_PWSH` points them at another shell instead, such as Windows PowerShell 5.1. Visual Studio is not needed. From the repository root, in PowerShell 7:

```powershell
npm ci --prefix .\src\terminal
npm run build --prefix .\src\terminal
dotnet test .\SuperIntelligentChat.slnx
pwsh -NoProfile -File .\scripts\Publish-App.ps1 -Smoke -SkipIdentity
```

The app is published to `artifacts\SicTerm\SicTerm.exe`. `-SkipIdentity` leaves out the package that adds Open in SicTerm to Windows 11's own right-click menu, which needs the Visual Studio Build Tools' C++ workload and the owner's Artifact Signing sign-in. Without it, the entry is under Show more options. The smoke test runs the published app against a scratch data folder and test history, so it never touches real data and makes no model requests.

## 📁 How the repository is laid out

| Path | What's there |
| --- | --- |
| `src/Sic.App` | The WinUI 3 app: window, panels, tabs and panes, settings. |
| `src/Sic.Core` | Everything that isn't UI: agents, history readers and the search index, themes, sounds, settings. |
| `src/terminal` | The terminal page (xterm.js) each pane hosts in WebView2, over ConPTY. |
| `src/Sic.Cli` | The CLI and MCP bridge (`sic.exe`) behind optional SicTeams orchestration, also built for Linux as the WSL2 helper. |
| `src/Sic.StatusLine` | The status-line helper Claude Code and Antigravity run in SicTerm's panes, which reads their usage limits and context windows. |
| `src/Sic.ExplorerCommand` | The C++ command behind Open in SicTerm on Windows 11's menu. |
| `tests/Sic.Core.Tests` | Unit tests for `Sic.Core`. |
| `tests/Sic.RigDriver` | A test-only driver that runs a test-rig build of SicTerm in a scratch folder. |
| `scripts` | Publish, smoke test, release, and the icon and graphics builds. |
| `docs` | Brand graphics. |

Contributions are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) covers the workflow and conventions.

## 📦 Third-party parts and their licenses

SicTerm ships the Sora and Azeret Mono fonts (SIL Open Font License), Microsoft's console host (`Microsoft.Windows.Console.ConPTY`, MIT) and xterm.js (MIT). It ships none of the agents' code. Each agent's tile is the tool's own icon, read from its install, or a letter; OpenCode's and Grok's published logos are the two exceptions. The full list, with each part's license, is in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## ⚖️ MIT licensed

SicTerm is open source under the [MIT License](LICENSE). Use it, change it and share it freely.
