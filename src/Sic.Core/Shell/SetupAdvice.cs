namespace Sic.Core.Shell;

/// <summary>What a PC lacks for SicTerm as it is meant to be used: PowerShell 7, a coding agent, or both.</summary>
[Flags]
public enum SetupGap
{
    None = 0,
    /// <summary>No pwsh.exe: SicTerm runs in Windows PowerShell 5.1.</summary>
    PowerShell = 1,
    /// <summary>Detection found none of the built-in agents.</summary>
    Agent = 2,
    Both = PowerShell | Agent
}

/// <summary>The launch notice for <see cref="Gaps"/>: one sentence, beside a Set up button.</summary>
public sealed record SetupAdvice(SetupGap Gaps, string Message);

/// <summary>
/// The setup notice (November 27, 2026): one line at launch, with a Set up button that opens the Get set up panel
/// (<see cref="SetupCatalog"/>), shown at each launch until it is closed there and gone once the gap is not there. It began as a
/// longer message over five links to the vendors' pages; the panel took the links' place the same day.
/// </summary>
public static class SetupAdvisor
{
    /// <summary>Whether the shell SicTerm runs in is PowerShell 7: pwsh.exe, wherever it was found (an MSI's Program Files folder, or the MSIX's alias under WindowsApps).</summary>
    public static bool IsPowerShell7(string? shell) => shell is { Length: > 0 } && Path.GetFileName(shell).Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The gaps on this PC. <paramref name="agentFound"/> is null until detection has answered, or when it failed: no agent
    /// gap is claimed then, so a PC with agents is never told it has none.
    /// </summary>
    public static SetupGap Gaps(bool powerShell7, bool? agentFound) =>
        (powerShell7 ? SetupGap.None : SetupGap.PowerShell) | (agentFound == false ? SetupGap.Agent : SetupGap.None);

    /// <summary>The gaps still to show in one place: those on the PC that were not closed there.</summary>
    public static SetupGap Open(SetupGap gaps, SetupGap closed) => gaps & ~closed;

    /// <summary>The notice for <paramref name="gaps"/>, null for none.</summary>
    public static SetupAdvice? For(SetupGap gaps) => gaps switch
    {
        SetupGap.PowerShell => new(gaps, "PowerShell 7 was not found. SicTerm is running in Windows PowerShell 5.1, where some coding tools and commands fail."),
        SetupGap.Agent => new(gaps, "No coding agent was found."),
        SetupGap.Both => new(gaps, "PowerShell 7 and a coding agent were not found."),
        _ => null
    };
}

/// <summary>
/// The two-step Get set up guide (December 21, 2026). Step 1 lists PowerShell 7 and the five built-in agents, each Installed or
/// with Install (<see cref="SetupCatalog"/>); step 2 offers SicTeams, the lead agents and where to start. It opens on its own once, after
/// the welcome's Start using SicTerm on a fresh install, and from Settings → SicTeams, Settings → General and F1 whenever asked; one that gave
/// way to an install is offered again until it is finished, skipped or closed. The wording states facts and never addresses the reader.
/// </summary>
public static class SetupGuide
{
    /// <summary>The guide's version: a settings file that records a smaller number opens it after the welcome.</summary>
    public const int Version = 1;

    /// <summary>Whether the guide opens on its own after the welcome, from <see cref="State.AppPreferences.SetupGuideSeen"/>.</summary>
    public static bool Due(int seen) => seen < Version;

    /// <summary>
    /// A settings file from before the guide whose welcome was already shown is an upgrade: the guide is marked seen, so it never
    /// opens on its own there (it still opens from Settings), and one notice on SicTeams is due unless it is already on. A fresh
    /// file (no welcome yet) is left due, and so is one whose guide was opened and not finished (<see cref="State.AppPreferences.SetupGuideUnfinished"/>).
    /// </summary>
    public static void Adopt(State.AppPreferences preferences)
    {
        if (preferences.SetupGuideSeen == 0 && preferences.WelcomeSeen >= 1 && !preferences.SetupGuideUnfinished)
        {
            preferences.SetupGuideSeen = Version;
            preferences.SicTeamsNoticeDue = !preferences.AllowAgentTeams;
        }
    }

    /// <summary>The guide opens: where it is due it is unfinished from here, so a run that ends during it offers it again. Returns whether that changed the settings.</summary>
    public static bool Begin(State.AppPreferences preferences)
    {
        if (!Due(preferences.SetupGuideSeen) || preferences.SetupGuideUnfinished) return false;
        return preferences.SetupGuideUnfinished = true;
    }

    /// <summary>
    /// The guide ended as <paramref name="result"/>. Finish, Skip for now and Close are the user's own, and mark it seen. One that gave way, to an install's tab or to
    /// Settings, is unfinished and not seen, whatever opened it, and Continue Get set up leads back to it. Returns whether that changed the settings.
    /// </summary>
    public static bool End(State.AppPreferences preferences, SetupGuideResult result)
    {
        var before = (preferences.SetupGuideSeen, preferences.SetupGuideUnfinished);
        if (GaveWay(result)) preferences.SetupGuideUnfinished = true;
        else (preferences.SetupGuideSeen, preferences.SetupGuideUnfinished) = (Version, false);
        return before != (preferences.SetupGuideSeen, preferences.SetupGuideUnfinished);
    }

    /// <summary>Whether the guide ended by giving way to something it led to, and not by the user's own word.</summary>
    public static bool GaveWay(SetupGuideResult result) => result is SetupGuideResult.InstallStarted or SetupGuideResult.SettingsOpened;

    /// <summary>The step Continue Get set up opens: step 2, or step 1 while no coding agent is found, since nothing leads or joins a team without one.</summary>
    public static int ContinueStep(SetupGap gaps) => gaps.HasFlag(SetupGap.Agent) ? 1 : 2;

    /// <summary>The way back to a guide that gave way: on the notice of an install that has finished, and in a notice of its own at the next launch.</summary>
    public const string ContinueButton = "Continue Get set up";
    public const string ContinueTitle = "Get set up is not finished";

    /// <summary>What is left of the guide, under <see cref="ContinueTitle"/>.</summary>
    public static string ContinueMessage(int step) => step == 1 ? "A coding agent, then lead agents and SicTeams." : "Lead agents and SicTeams are next.";

    public static string StepLabel(int step) => "Step " + step + " of 2";

    public const string StepOneTitle = "Shell and coding agents";

    public const string StepOneIntro = "SicTerm runs each coding agent in a tab of its own. One agent is enough to start; more can be installed here or in Settings → Agents at any time.";

    public const string StepTwoTitle = "Lead agents · optional";

    /// <summary>
    /// Two sentences on what SicTeams does, at the head of step 2. A pane directs only once its Direct is switched on; whether each start is asked
    /// about is chosen below, so the words claim no question.
    /// </summary>
    public const string StepTwoIntro = "With SicTeams, a lead agent can hand parts of a task to other agents, each working in a split pane beside it where every step stays in view. " +
        "A pane leads only after Direct is switched on in its header, and any permission prompt waits for the user.";

    /// <summary>
    /// History access in every pane, shown regardless of the SicTeams switch.
    /// </summary>
    public const string HistoryNote =
        "Any SicTerm pane can read saved history via sic search and sic show, even with SicTeams off.\n\n" +
        "Windows panes can read all agents and folders; WSL panes only see their own distribution. Search skips disabled agents.";

    /// <summary>Under the lead agents: the one that joins a team but does not lead.</summary>
    public const string TeammatesNote = "Grok works as a teammate (sub-agent) only.";

    public const string EnableHeader = "Enable SicTeams";

    public const string EnableOffNote = "Finish leaves SicTeams off. It can be turned on at any time in Settings → SicTeams.";

    /// <summary>Step 2's box for what leads and sub-agents call the user.</summary>
    public const string NameHeader = "Name · optional";

    public const string NextButton = "Next: Lead agents →";

    public const string OpenButton = "Open setup guide…";

    /// <summary>The one notice an upgrade gets on SicTeams (<see cref="State.AppPreferences.SicTeamsNoticeDue"/>); its button opens step 2.</summary>
    public const string NoticeTitle = "New in SicTerm: SicTeams";
    public const string NoticeMessage = "Let a lead agent delegate work to other agents in split panes, with your approval.";
    public const string NoticeButton = "Set up SicTeams";

    /// <summary>The agents that can lead a team, in the order SicTerm lists agents (their adapters' <c>CanLead</c>).</summary>
    public static readonly IReadOnlyList<string> LeadAgents = ["agy", "claude", "codex", "opencode"];

    /// <summary>A lead agent switched off in Settings → Agents: installed, but SicTerm starts no pane of it.</summary>
    public const string LeadOff = "Off in Settings → Agents";

    /// <summary>
    /// A lead agent's readiness in a word or two. <paramref name="detected"/> is null while detection has not answered or when it
    /// failed: Not checked, never Not installed. Found but switched off in Settings → Agents is <see cref="LeadOff"/>. Claude Code,
    /// Codex and OpenCode found and on need nothing more; Antigravity leads only through SicTerm's plugin
    /// (<see cref="Teams.AgyPlugin"/>), so its word is the plugin's state.
    /// </summary>
    public static string LeadStatus(string id, bool? detected, bool on, Teams.AgyPluginState plugin) => detected switch
    {
        null => "Not checked",
        false => "Not installed",
        _ when !on => LeadOff,
        _ when id != "agy" => "Ready",
        _ => plugin switch
        {
            Teams.AgyPluginState.Installed => "Ready",
            Teams.AgyPluginState.Outdated => "Update available",
            Teams.AgyPluginState.Disabled => "Disabled",
            Teams.AgyPluginState.Elsewhere => "Plugin for another copy",
            _ => "Plugin not installed"
        }
    };

    /// <summary>Whether <see cref="LeadStatus"/> is the ready word: the agent leads as things stand (an outdated plugin still leads).</summary>
    public static bool LeadReady(string id, bool? detected, bool on, Teams.AgyPluginState plugin) =>
        detected == true && on && (id != "agy" || plugin is Teams.AgyPluginState.Installed or Teams.AgyPluginState.Outdated);

    /// <summary>The one-click action for Antigravity's plugin in its state: Install, Update or Install for this copy; null when installed or disabled.</summary>
    public static string? PluginAction(Teams.AgyPluginState plugin) => plugin switch
    {
        Teams.AgyPluginState.Absent => "Install plugin",
        Teams.AgyPluginState.Outdated => "Update plugin",
        Teams.AgyPluginState.Elsewhere => "Install for this copy",
        _ => null
    };

    /// <summary>
    /// Whether Add folders follows the guide after the welcome's Start using SicTerm: not when the guide gave way to an install's
    /// tab or to Settings, which Add folders would cover; otherwise once an agent is found and no folder is listed.
    /// </summary>
    public static bool OffersFolders(SetupGuideResult guide, int folders, bool agentFound) =>
        !GaveWay(guide) && folders == 0 && agentFound;
}

/// <summary>How the setup guide ended.</summary>
public enum SetupGuideResult
{
    /// <summary>It did not open (another popup was up, or SicTerm is closing), or was closed from step 1.</summary>
    Closed,
    /// <summary>Finish, on step 2.</summary>
    Finished,
    /// <summary>Skip for now, on step 2.</summary>
    Skipped,
    /// <summary>An Install in step 1 opened its PowerShell tab, and the guide gave way to it.</summary>
    InstallStarted,
    /// <summary>Step 1's row for WSL2 opened Settings → Agents, and the guide gave way to it.</summary>
    SettingsOpened
}

/// <summary>
/// One row of the Get set up panel: PowerShell 7 or a built-in agent. <paramref name="Line"/> sits under the name,
/// <paramref name="Detail"/> opens under "What is this?" (closed until clicked), and <paramref name="Page"/> is the vendor's own install page.
/// </summary>
public sealed record SetupItem(string Id, string Name, string Line, string Detail, Uri Page);

/// <summary>
/// The Get set up panel's rows and wording (approved by Chris, November 27, 2026), and the command each row's Install types
/// into a new PowerShell tab. SicTerm types the command and never runs it: the person presses Enter, answers what the installer
/// asks and accepts its terms themselves. Every command is the vendor's documented one, kept here and never fetched (the Store's
/// policy 10.2.2), and each installs for the account alone, without admin rights, going by the vendors' scripts as read that day.
/// </summary>
public static class SetupCatalog
{
    public const string PowerShell = "powershell";

    public const string Heading = "Get set up";

    /// <summary>
    /// The panel lists PowerShell 7 apart from the agents, each group under its own label: with one list of five under "only one
    /// is needed", PowerShell 7 read as a fifth choice of agent. A sentence under each label was taken out as more than the panel
    /// needs; each row keeps its "What is this?" paragraph, closed until clicked (Chris, November 27, 2026).
    /// </summary>
    public const string ShellLabel = "PowerShell";

    public const string AgentsLabel = "Coding agents · only one is needed";

    /// <summary>Under the rows, once for all of them.</summary>
    public const string Footnote = "Install opens a new PowerShell tab with the command. Press Enter to install.";

    /// <summary>Under the command in the install popup.</summary>
    public const string PopupFootnote = "Install opens a new PowerShell tab with this command. Press Enter to install.";

    /// <summary>Under a step's command in another item's popup: Node.js's in OpenCode's, winget's in PowerShell 7's or Node.js's.</summary>
    public static string StepFootnote(string step, string then) =>
        "Install " + step + " opens a new PowerShell tab with this command. Press Enter to install. " + then + " can be installed once " + step + " is found.";

    /// <summary>Under Node.js's command in OpenCode's popup.</summary>
    public static readonly string NodeFootnote = StepFootnote("Node.js", "OpenCode");

    /// <summary>A popup whose install goes through winget, on a PC without it.</summary>
    public static string NeedsWinget(string name) => "winget, Microsoft's package installer, is not installed. " + name + " installs through it.";

    public static string WingetInstalled(string then) => "winget is installed. " + then + " can be installed now.";

    /// <summary>
    /// Under <see cref="NeedsWinget"/>: what PowerShell asks while <see cref="WingetCommand"/> runs, said before Install so the
    /// gallery's "untrusted repository" warning is expected (Chris, November 27, 2026). Its default is No.
    /// </summary>
    public const string WingetQuestions = "PowerShell asks two questions during the install. The first adds NuGet, which PowerShell uses to download modules. " +
        "The second calls PSGallery an untrusted repository. PSGallery is the PowerShell Gallery, run by Microsoft, and every PC lists it as untrusted " +
        "until that is changed. The WinGet module comes from Microsoft. Y answers both. Choosing N cancels the install.";

    /// <summary>The notice over winget's tab once its command is typed.</summary>
    public const string TypedWinget = "Press Enter to install. Answer Y to both of PowerShell's questions.";

    /// <summary>OpenCode's popup on a PC without npm.</summary>
    public const string OpenCodeNeedsNode = "Node.js is not installed. It installs for all users, so Windows asks for admin rights during setup.";

    public const string PowerShellInstalled = "PowerShell 7 is installed. New tabs run in it.";

    public const string NodeInstalled = "Node.js is installed. OpenCode can be installed now.";

    /// <summary>An agent's install found: the first one leaves the home panel behind, so the notice says where the rest are.</summary>
    public static string AgentInstalled(string name) => name + " is installed. More agents can be installed from Settings → Agents.";

    /// <summary>Under the PowerShell card's arguments in Settings → Agents.</summary>
    public const string ShellArgumentsNote = "For PowerShell tabs only. Agents start without them.";

    /// <summary>The PowerShell card's arguments refused: <paramref name="argument"/> would take the hook SicTerm adds after them (<see cref="ShellStatus.TakesTheRest"/>).</summary>
    public static string ShellArgumentTakesTheRest(string argument) =>
        argument + " cannot be used here: SicTerm adds its own command last.";

    /// <summary>
    /// Node.js, for OpenCode, which has no Windows installer and installs through npm. Not a row of its own: OpenCode's popup leads
    /// with it where npm is not on Path. Its winget package is the MSI (wix), installed for all users, so Windows asks for admin
    /// rights as it starts; without winget, nodejs.org's download page.
    /// </summary>
    public static readonly SetupItem Node = new("node", "Node.js",
        "Needed by OpenCode, which installs through npm.",
        "Node.js installs for all users and needs admin rights; Windows asks for them when it starts.",
        new("https://nodejs.org/en/download"));

    /// <summary>
    /// winget, for PowerShell 7 and Node.js, which install through it. Not a row of its own: their popups lead with it where it
    /// is missing. Windows 10 (1809 and later) and 11 come with it; Windows Sandbox, LTSC and Server editions do not.
    /// </summary>
    public static readonly SetupItem Winget = new("winget", "winget",
        "Microsoft's package installer.",
        "Comes with Windows 10 and 11, but not with Windows Sandbox, LTSC or Server editions.",
        new("https://learn.microsoft.com/windows/package-manager/winget/"));

    /// <summary>The notice over a tab Install has just typed into.</summary>
    public const string Typed = "Press Enter to install.";

    /// <summary>Claude Code's row once its installer has run: the installer leaves its folder off Path (2.1.332, a Windows Sandbox run).</summary>
    public const string ClaudeOffPath = "Installed. Its folder is not on PATH, so claude works in SicTerm but not in other terminals.";

    public const string ClaudeOffPathNotice = "Claude Code is installed. Add to PATH lets Claude start from any folder in other terminals too. SicTerm starts it either way.";

    public const string ClaudeOnPathNotice = "Added. New tabs and other terminals find claude.";

    /// <summary>PowerShell 7 first, then the agents in the order SicTerm lists them.</summary>
    public static readonly IReadOnlyList<SetupItem> Items =
    [
        new(PowerShell, "PowerShell 7",
            "Recommended. PowerShell 5.1 works, but many tools require 7.",
            "Windows comes with PowerShell 5.1, which dates from 2016. PowerShell 7 is the current version from Microsoft and installs beside it. " +
            "In 5.1, npm and some commands written for 7 fail.",
            new("https://learn.microsoft.com/powershell/scripting/install/install-powershell-on-windows")),
        new("agy", "Antigravity",
            "From Google. Signs in with a Google account.",
            "Google's coding agent, the command line of Antigravity.",
            new("https://antigravity.google/")),
        new("claude", "Claude Code",
            "From Anthropic. Needs a paid Claude plan or a Console account.",
            "Anthropic's coding agent.",
            new("https://code.claude.com/docs/en/setup")),
        new("codex", "Codex",
            "From OpenAI. Needs a paid ChatGPT plan or an API key.",
            "OpenAI's coding agent.",
            new("https://developers.openai.com/codex/cli")),
        new("grok", "Grok",
            "Signs in with a Grok account.",
            "The Grok Build coding agent. Its installer adds its folder to PATH for this account.",
            new("https://docs.grok.com/build/overview")),
        new("opencode", "OpenCode",
            "Open source. Works with most model providers. Needs Node.js.",
            "An open-source coding agent. It has no Windows installer, so it installs through npm, which comes with Node.js.",
            new("https://opencode.ai/docs"))
    ];

    public static SetupItem? Item(string id) => Items.FirstOrDefault(item => item.Id == id);

    /// <summary>
    /// The command Install types for <paramref name="id"/>, null where this PC has no way to run one and the row offers the
    /// install page instead. PowerShell 7 comes through winget (its MSIX since 7.6, per user), so it needs winget; OpenCode has
    /// no Windows installer, so it needs npm, named as npm.cmd because Windows PowerShell's default policy refuses npm.ps1.
    /// Codex's is OpenAI's documented line as it stands, child shell and all: run that way a fresh install worked in Windows
    /// PowerShell 5.1 under its default policy (a Windows Sandbox run, November 27, 2026).
    /// </summary>
    public static string? Command(string id, bool winget, bool npm) => id switch
    {
        PowerShell => winget ? "winget install --id Microsoft.PowerShell --source winget" : null,
        "agy" => "irm https://antigravity.google/cli/install.ps1 | iex",
        "claude" => "irm https://claude.ai/install.ps1 | iex",
        "codex" => "powershell -ExecutionPolicy ByPass -c \"irm https://chatgpt.com/codex/install.ps1 | iex\"",
        // The Windows line in Grok 2.0.25's own getting-started guide.
        "grok" => "irm https://x.ai/cli/unified/install.ps1 | iex",
        "opencode" => npm ? "npm.cmd install -g --allow-scripts=@opencode/cli @opencode/cli@latest" : null,
        "node" => winget ? "winget install --id OpenJS.NodeJS.LTS --source winget" : null,
        "winget" => WingetCommand,
        _ => null
    };

    /// <summary>
    /// winget through Microsoft's own WinGet module from the PowerShell Gallery: Repair-WinGetPackageManager installs App
    /// Installer, which carries winget, or registers it for an account that has it but not yet set up. In a child Windows
    /// PowerShell with the policy bypassed for that process alone, since the module does not load under 5.1's default Restricted
    /// policy; its prompts (the NuGet provider, the untrusted gallery) are left for the user to answer. For this account only,
    /// so no admin rights are asked for. The same two steps installed winget in a Windows Sandbox run (November 27, 2026), there
    /// with -Force and as the sandbox's administrator account; this line, prompts and all, is first tried in the sandbox.
    /// </summary>
    public const string WingetCommand = "powershell -ExecutionPolicy Bypass -c \"Install-Module Microsoft.WinGet.Client -Scope CurrentUser; Repair-WinGetPackageManager\"";

    /// <summary>
    /// Where an installer is known to put its program, for noticing an install that says nothing to Windows: Claude Code's
    /// under the profile's .local\bin (not added to Path), Codex's under Programs\OpenAI, Antigravity's agy under agy\bin, Grok's under the profile's .grok\bin. Null for the others, which are found
    /// when their installers change Path.
    /// </summary>
    public static string? KnownProgram(string id, string userProfile, string localAppData) => id switch
    {
        "claude" => Path.Combine(ClaudeFolder(userProfile), "claude.exe"),
        "codex" => Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin", "codex.exe"),
        "agy" => Path.Combine(localAppData, "agy", "bin", "agy.exe"),
        "grok" => Path.Combine(userProfile, ".grok", "bin", "grok.exe"),
        _ => null
    };

    /// <summary>The folder Claude Code's own installer puts claude.exe in.</summary>
    public static string ClaudeFolder(string userProfile) => Path.Combine(userProfile, ".local", "bin");
}
