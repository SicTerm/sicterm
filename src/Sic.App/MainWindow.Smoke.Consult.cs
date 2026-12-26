using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Consult;
using Sic.Core.Hosts;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>The smoke test's checks of second opinions: the header's button and badges, the picker's content and an answer's row. No agent is started.</summary>
internal sealed partial class MainWindow
{
    /// <summary>A clock whose waits never end, so that how fast this PC is decides nothing.</summary>
    private sealed class NoDeadline : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private async Task CheckConsultLooksAsync(SessionPane pane, Action<string, bool> check)
    {
        check($"the consult button of a pane that runs {pane.Descriptor.AgentId}: {pane.ConsultHeader}", pane.ConsultHeader.Button == pane.CanConsult);
        var header = pane.Header;
        const string other = "smoke-consult";
        var effort = _preferences.ConsultEffort;
        // Kept open while it is checked: a click elsewhere, or another window coming to the front, would shut it.
        var (flyout, keep) = (new Flyout(), true);
        flyout.Closing += (_, args) => args.Cancel = keep;
        try
        {
            pane.ShowConsultButton(true);
            pane.ShowConsult(new("Read-only", "Tip", "Consulting on Claude Code · Harbor", "Go to Claude Code's pane", Copy: null));
            check($"a consulted agent's header: {pane.ConsultHeader}", pane.ConsultHeader is { Button: true, Role: "Consult", Mode: "Read-only" });
            check($"a consulted agent's row: {pane.ConsultRow}", pane.ConsultRow is { Text: "Consulting on Claude Code · Harbor", GoTo: true, Copy: false, Insert: false });
            foreach (var width in new[] { 160d, 240, 360, 520 })
            {
                header.Width = width;
                header.HorizontalAlignment = HorizontalAlignment.Left;
                await Task.Delay(60);
                check($"a consulted agent's header {width} wide does not fit: {pane.HeaderShows}", pane.HeaderFits());
                check($"the consult button's place in a header {width} wide", pane.HeaderToolsShown.Buttons != pane.HeaderToolsShown.Menu && (width > 200 || pane.HeaderToolsShown.Menu));
            }
            pane.ShowConsult(new("Read-only", "Tip", "Consulting on Claude Code · Harbor", null, Copy: "Copy answer"));
            check($"a consulted agent's row once the other pane closed: {pane.ConsultRow}", pane.ConsultRow is { GoTo: false, Copy: true });
            pane.ShowConsult(new("Can edit", "Tip", "The question is not in the prompt yet", "Go to Claude Code's pane", Copy: "Copy question", Insert: true));
            check($"a consulted agent's row with a question to put in: {pane.ConsultRow}", pane.ConsultRow is { Insert: true, Copy: true, GoTo: true });
            pane.ShowConsult(null);
            check($"a pane kept as normal still says it was consulted: {pane.ConsultHeader}, {pane.ConsultRow}", pane.ConsultHeader is { Role: "", Mode: "" } && pane.ConsultRow is null);

            pane.ShowAnswer(other, "Codex", null, null);
            check($"an answer's row: {string.Join("; ", pane.AnswerRows)}", pane.AnswerRows is [{ From: other, Text: "Codex answered", Insert: true, View: true }]);
            pane.ShowAnswer(other, "Codex", "Off", "Closed");
            check($"an answer's row with nothing to insert into: {string.Join("; ", pane.AnswerRows)}", pane.AnswerRows is [{ Insert: false, View: false }]);
            // Nothing is known of this one, so a click only takes the row away.
            pane.ClickAnswer(other, SessionPane.AnswerAction.Dismiss);
            check("a dismissed answer stays", pane.AnswerRows.Count == 0);

            // The picker's content, built as it opens but not opened.
            List<Button> RowsOf(ConsultPickerParts picker) => [.. picker.Rows.Children.OfType<Button>()];
            // Agents of its own: a PC with none installed would show no row to check. The last is in a distribution that is not there, and nothing may look for it.
            AgentDefinition[] agents = [new("smoke-codex", "Codex", "codex", [], "") { Tool = "codex" }, new("smoke-claude", "Claude Code", "claude", [], "") { Tool = "claude" },
                new("smoke-opencode", "OpenCode", "opencode", ["--model", "smoke/pinned"], "/home/smoke/.local/share/opencode") { Tool = "opencode", Host = HostTarget.Parse("wsl:Smoke") }];
            var closed = 0;
            var started = new List<(string Agent, string Question, string? Effort, string? Model)>();
            // Codex's models are found only once the gate is open: by then the picker shows another agent's.
            using var gate = new ManualResetEventSlim();
            var looked = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var models = new ConsultModels((agent, _) =>
            {
                looked.Enqueue(agent.Id);
                if (agent.ToolId != "codex") return [new("smoke-claude-model", "Smoke Claude")];
                gate.Wait(TimeSpan.FromSeconds(10));
                return [new("smoke-codex-model", "Smoke Codex")];
            }, new NoDeadline());
            ConsultPickerParts Picker(params TranscriptMessage[] messages) => ConsultPicker(pane, () => closed++, _ => Task.FromResult(new ConsultSnapshot("Claude Code", pane.Descriptor.WorkingDirectory, messages)), agents, models,
                (agent, _, typed, level, named) => { started.Add((agent.Id, typed, level, named)); return Task.CompletedTask; });
            var (talk, empty, full) = (Picker(new TranscriptMessage("user", "Go", null, null)), Picker(), Picker(new TranscriptMessage("user", new string('x', 2 * ConsultPacket.Budget), null, null)));
            // The packet is composed off this thread.
            await Task.Delay(300);
            var (open, shut) = (RowsOf(talk), RowsOf(empty));
            check("the picker shows " + open.Count + " and " + shut.Count + " agents, not 3", open.Count == 3 && shut.Count == 3);
            check("the picker's agents cannot be chosen with a conversation to share", open.All(row => row.IsEnabled));
            check("the picker's agents can be chosen with neither a conversation nor a question", shut.All(row => !row.IsEnabled));
            check("the picker's line of a short conversation: " + talk.Summary.Text, talk.Summary.Text == "Sharing last message · Same folder");
            check("the picker's line of a conversation that is cut: " + full.Summary.Text, full.Summary.Text == "Sharing last message · 1 shortened");
            check("the picker looked for models with its options shut", looked.IsEmpty);

            // The options: shut at first with what is chosen on their button, and never open beside the preview.
            _preferences.ConsultEffort = "high";
            var chosen = Picker(new TranscriptMessage("user", "Go", null, null));
            // Opened, as this one is typed in: a box that is in no window does not say that its text changed.
            flyout.Content = chosen.Page;
            flyout.ShowAt(header);
            check("the picker did not open", await EventuallyAsync(() => flyout.IsOpen && chosen.Page.IsLoaded));
            await Task.Delay(300);
            var (model, question, go, rows) = (chosen.Model, chosen.Question, chosen.Go, RowsOf(chosen));
            var (codex, claude, openCode) = (rows[0], rows[1], rows[2]);
            string Foot() => chosen.Options.Content + ", " + chosen.Preview.Content;
            void Click(Button button) => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
            async Task ClickAsync(Button button) { Click(button); await Task.Delay(100); }
            // The box says that its text changed a moment after it was set, and what follows comes after that, as it does by hand.
            async Task TypeInAsync(TextBox box, string words)
            {
                var heard = false;
                void Hear(object sender, TextChangedEventArgs args) => heard |= box.Text == words;
                box.TextChanged += Hear;
                box.Text = words;
                check("the picker's box did not say that it changed to " + words, await EventuallyAsync(() => heard));
                box.TextChanged -= Hear;
            }
            Task TypeAsync(string words) => TypeInAsync(model, words);
            static bool ListedIn(ConsultPickerParts picker) => picker.List.Visibility == Visibility.Visible;
            static string OfferedIn(ConsultPickerParts picker) => string.Join(",", picker.Choices.Children.OfType<Button>().Select(choice => (choice.Tag as ConsultModel)?.Id ?? "default"));
            static bool Holds(Control? control) => control is { FocusState: not FocusState.Unfocused };
            bool Opened() => chosen.Shelf.Visibility == Visibility.Visible;
            bool Previewed() => chosen.Packet.Visibility == Visibility.Visible;
            bool Listed() => ListedIn(chosen);
            string Offered() => OfferedIn(chosen);
            Button Choice(string? id) => chosen.Choices.Children.OfType<Button>().First(choice => (choice.Tag as ConsultModel)?.Id == id);
            string Selected() => string.Join(",", rows.Where(row => Microsoft.UI.Xaml.Automation.AutomationProperties.GetItemStatus(row) == "Selected").Select(row => agents[rows.IndexOf(row)].ToolId));
            string Said() => chosen.Trouble.Visibility == Visibility.Visible ? chosen.Trouble.Text : "";
            string Started() => started.Count + " started, the last " + (started.Count > 0 ? started[^1] : default) + ", closed " + closed + " times";
            bool Last(int count, string agent, string? named) => started.Count == count && closed == count && started[^1] == (agent, question.Text, "high", named);

            check("the picker's options: " + chosen.Effort.Items.Count, chosen.Effort.Items.Count == 6 && chosen.Effort.SelectedItem is ComboBoxItem { Tag: "high" });
            check("the picker's options shut: " + Foot(), !Opened() && !Previewed() && Selected() == "" && Foot() == "Options (High) ▸, Preview ▸");
            await ClickAsync(claude);
            check("a click on an agent with the options shut: " + Started(), Last(1, "smoke-claude", null));

            // Open, a click on an agent selects it. The first is selected by itself.
            await ClickAsync(chosen.Options);
            check($"the picker's options open: {Foot()}, {Selected()}, {go.Content}", Opened() && !Previewed() && Selected() == "codex" && go.Content as string == "Consult Codex" && Foot() == "Options ▾, Preview ▸");
            await ClickAsync(chosen.Drop);
            check("the models before any was found: " + Offered(), Listed() && Offered() == "default");
            await ClickAsync(claude);
            check($"a click on an agent with the options open: {Started()}, {Selected()}, {go.Content}", started.Count == 1 && Selected() == "claude" && go.Content as string == "Consult Claude Code" && !Listed());
            await ClickAsync(chosen.Drop);
            const string claudes = "default,opus,sonnet,haiku,smoke-claude-model";
            check("Claude Code's models: " + Offered(), await EventuallyAsync(() => Offered() == claudes));
            // What was looked for first comes now, and is not this agent's.
            gate.Set();
            await Task.Delay(200);
            check("Claude Code's models once Codex's were found: " + Offered(), Listed() && Offered() == claudes);

            // A line of the list is its id in the box, and the agent's default none.
            await ClickAsync(Choice("smoke-claude-model"));
            check($"a model that was picked: {model.Text}, {Offered()}", model.Text == "smoke-claude-model" && !Listed() && started.Count == 1);
            check("picking a model shut the picker", flyout.IsOpen);
            await ClickAsync(chosen.Drop);
            check("the models with one in the box: " + Offered(), Offered() == claudes);
            await ClickAsync(Choice(null));
            check($"the agent's default that was picked: {model.Text}, {Offered()}", model.Text == "" && !Listed());
            await TypeAsync("smoke");
            check("the models while one is typed: " + Offered(), Listed() && Offered() == "smoke-claude-model");
            await TypeAsync(" smoke-day-1 ");
            check("the models once what is typed is none of them: " + Offered(), !Listed());

            // Each agent has its own.
            await ClickAsync(codex);
            check($"Codex with Claude Code's model: {model.Text}", model.Text == "" && Selected() == "codex");
            await ClickAsync(chosen.Drop);
            check("Codex's models: " + Offered(), await EventuallyAsync(() => Offered() == "default,smoke-codex-model"));
            question.Text = "Smoke question";
            // A model that is none is said in the picker, which stays as it was typed in and starts nothing.
            await TypeAsync("--smoke");
            await ClickAsync(go);
            check($"the picker with a model that is none: {Said()}, {Started()}, {question.Text}, {model.Text}",
                Opened() && started.Count == 1 && closed == 1 && Said().StartsWith("The model is not a model ID", StringComparison.Ordinal) && question.Text == "Smoke question" && model.Text == "--smoke");
            await TypeAsync("smoke-codex-1");
            check("the picker still refuses a model that was changed", Said() == "");
            await TypeAsync("--smoke");
            await ClickAsync(go);
            await ClickAsync(claude);
            check($"the refusal of Codex's model beside Claude Code: {Said()}, {model.Text}", Said() == "" && model.Text == " smoke-day-1 ");
            await ClickAsync(go);
            check("a model no list has, typed and not accepted with Enter: " + Started(), Last(2, "smoke-claude", "smoke-day-1"));

            // With the options shut a model that is none opens them for its agent.
            await ClickAsync(chosen.Options);
            await ClickAsync(codex);
            await Task.Delay(100);
            check($"a refusal with the options shut: {Said()}, {Selected()}, {Started()}", Opened() && Selected() == "codex" && Said().Length > 0 && model.Text == "--smoke" && started.Count == 2);
            await TypeAsync("smoke-codex-1");

            // OpenCode in a distribution is given no model, whatever Settings has.
            await ClickAsync(openCode);
            check($"OpenCode in a distribution: {chosen.Note.Text}, {model.Text}", !model.IsEnabled && !chosen.Drop.IsEnabled && model.Text == "" && chosen.Note.Visibility == Visibility.Visible && chosen.Note.Text.Contains("Smoke", StringComparison.Ordinal));
            await ClickAsync(go);
            check("OpenCode in a distribution started: " + Started(), Last(3, "smoke-opencode", null));

            await ClickAsync(chosen.Preview);
            check("the picker's options beside the preview: " + Foot(), !Opened() && Previewed() && Selected() == "" && Foot() == "Options (High + 2 models) ▸, Preview ▾");
            await ClickAsync(chosen.Options);
            check($"the picker's preview beside the options: {Foot()}, {Selected()}", Opened() && !Previewed() && Selected() == "opencode" && Foot() == "Options ▾, Preview ▸");
            await ClickAsync(claude);
            check($"Claude Code's model after the preview: {model.Text}, {chosen.Note.Visibility}", model is { IsEnabled: true, Text: " smoke-day-1 " } && chosen.Note.Visibility == Visibility.Collapsed);
            await ClickAsync(chosen.Options);
            check("the picker's options stay open: " + Foot(), !Opened() && !Previewed() && Foot() == "Options (High + 2 models) ▸, Preview ▸");
            // Shut, each agent still starts with its own model alone.
            await ClickAsync(codex);
            check("Codex started with the options shut again: " + Started(), Last(4, "smoke-codex", "smoke-codex-1"));
            await ClickAsync(openCode);
            check("OpenCode started with the options shut again: " + Started(), Last(5, "smoke-opencode", null));
            check("a distribution's models were looked for: " + string.Join(",", looked), !looked.Contains("smoke-opencode"));
            check("the picker closed while it was checked", flyout.IsOpen);

            // The next one has the effort of this one, and nothing else of it.
            var next = Picker(new TranscriptMessage("user", "Go", null, null));
            flyout.Content = next.Page;
            check("the next picker is not shown", await EventuallyAsync(() => next.Page.IsLoaded));
            await ClickAsync(next.Options);
            await ClickAsync(RowsOf(next)[1]);
            check($"the next picker has the model of the one before: {next.Model.Text}", next is { Model.Text: "", Effort.SelectedItem: ComboBoxItem { Tag: "high" } });

            // One whose conversation and models are still being read when its options are opened.
            var read = new TaskCompletionSource<ConsultSnapshot>();
            using var ofCodex = new ManualResetEventSlim();
            using var ofClaude = new ManualResetEventSlim();
            var slow = new ConsultModels((agent, _) =>
            {
                (agent.ToolId == "codex" ? ofCodex : ofClaude).Wait(TimeSpan.FromSeconds(10));
                return [new("smoke-late-model", "Smoke Late"), new("smoke-other")];
            }, new NoDeadline());
            var late = ConsultPicker(pane, () => closed++, _ => read.Task, agents, slow, (agent, _, typed, level, named) => { started.Add((agent.Id, typed, level, named)); return Task.CompletedTask; });
            var before = started.Count;
            try
            {
                flyout.Content = late.Page;
                check("the late picker is not shown", await EventuallyAsync(() => late.Page.IsLoaded));
                await ClickAsync(late.Options);
                check("the late picker's button before the conversation was read", !late.Go.IsEnabled && RowsOf(late).All(row => row.IsEnabled));

                // Typed before the models were found: they come once they are, narrowed to what is typed.
                await TypeInAsync(late.Model, "late");
                check("the models before any that is typed was found: " + OfferedIn(late), !ListedIn(late));
                ofCodex.Set();
                check("the models that were found after they were typed: " + OfferedIn(late), await EventuallyAsync(() => ListedIn(late) && OfferedIn(late) == "smoke-late-model"));

                // The line with the keyboard keeps it while the list is made anew around it.
                await ClickAsync(RowsOf(late)[1]);
                check("the late picker has Codex's model for Claude Code: " + late.Model.Text, late.Model.Text == "" && !ListedIn(late));
                check("Down does not go into the list", late.ModelPressed(Windows.System.VirtualKey.Down) && ListedIn(late) && await EventuallyAsync(() => Holds(late.Choices.Children.OfType<Button>().FirstOrDefault())));
                var opus = late.Choices.Children.OfType<Button>().First(choice => (choice.Tag as ConsultModel)?.Id == "opus");
                opus.Focus(FocusState.Keyboard);
                check("a model's line does not take the keyboard", await EventuallyAsync(() => Holds(opus)));
                ofClaude.Set();
                check("the models found while one has the keyboard: " + OfferedIn(late), await EventuallyAsync(() => OfferedIn(late) == "default,opus,sonnet,haiku,smoke-late-model,smoke-other"));
                check("the line with the keyboard lost it", await EventuallyAsync(() => late.Choices.Children.OfType<Button>().Any(choice => Holds(choice) && (choice.Tag as ConsultModel)?.Id == "opus")));

                // Escape, from the button that opened the list too, shuts the list alone. Only what the key does is checked: no key is pressed.
                late.Drop.Focus(FocusState.Keyboard);
                check("the button of the list does not take the keyboard", await EventuallyAsync(() => Holds(late.Drop)));
                check("Escape does not shut the list", ListedIn(late) && late.Pressed(Windows.System.VirtualKey.Escape) && !ListedIn(late));
                check("Escape leaves the keyboard elsewhere, or shut the picker", await EventuallyAsync(() => Holds(late.Model)) && flyout.IsOpen);
                check("Escape is kept from the picker with no list open", !late.Pressed(Windows.System.VirtualKey.Escape));
                await TypeInAsync(late.Model, "smoke");
                check("Enter does not take what is typed", ListedIn(late) && late.ModelPressed(Windows.System.VirtualKey.Enter) && !ListedIn(late) && late.Model.Text == "smoke" && started.Count == before);

                // Nothing to share, so a question is needed; the button waits for it, and the agents can be selected all the same.
                read.SetResult(new("Claude Code", pane.Descriptor.WorkingDirectory, []));
                check("the late picker's preview after the conversation was read", await EventuallyAsync(() => late.Preview.IsEnabled));
                check("the late picker's button with neither a conversation nor a question", !late.Go.IsEnabled && RowsOf(late).All(row => row.IsEnabled));
                await TypeInAsync(late.Question, "Smoke late");
                check("the late picker's button with a question", late.Go.IsEnabled);
                await TypeInAsync(late.Question, " ");
                check("the late picker's button with a blank question", !late.Go.IsEnabled);
                await TypeInAsync(late.Question, "Smoke late");

                // The agent's default, picked over a model, and the start at once, before the box says that it changed.
                await ClickAsync(late.Drop);
                Click(late.Choices.Children.OfType<Button>().First());
                Click(late.Go);
                await Task.Delay(100);
                check("the agent's default started at once: " + Started(), started.Count == before + 1 && started[^1] == ("smoke-claude", "Smoke late", "high", null));
                check("the late picker closed while it was checked", flyout.IsOpen);
            }
            finally { ofCodex.Set(); ofClaude.Set(); }
        }
        finally
        {
            keep = false;
            flyout.Hide();
            await EventuallyAsync(() => !flyout.IsOpen);
            _preferences.ConsultEffort = effort;
            pane.HideAnswer(other);
            pane.ShowConsultButton(pane.CanConsult);
            ShowConsultOf(pane);
            header.Width = double.NaN;
            header.HorizontalAlignment = HorizontalAlignment.Stretch;
            await Task.Delay(60);
        }
    }
}
