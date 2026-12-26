using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sic.Core.Agents;
using Sic.Core.Consult;
using Sic.Core.Teams;

namespace Sic.App;

/// <summary>The smoke test's checks of second opinions: the header's button and badges, the picker's content and an answer's row. No agent is started.</summary>
internal sealed partial class MainWindow
{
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
            IEnumerable<Button> RowsOf(StackPanel page) => page.Children.OfType<StackPanel>().SelectMany(part => part.Children.OfType<Button>());
            // Agents of its own: a PC with none installed would show no row to check.
            AgentDefinition[] agents = [new("smoke-codex", "Codex", "codex", [], "") { Tool = "codex" }, new("smoke-claude", "Claude Code", "claude", [], "") { Tool = "claude" }];
            var closed = 0;
            StackPanel Picker(params TranscriptMessage[] messages) => ConsultPicker(pane, () => closed++, _ => Task.FromResult(new ConsultSnapshot("Claude Code", pane.Descriptor.WorkingDirectory, messages)), agents);
            string FootOf(StackPanel page) => page.Children.OfType<Grid>().SelectMany(part => part.Children.OfType<TextBlock>()).FirstOrDefault()?.Text ?? "";
            var (talk, empty, full) = (Picker(new TranscriptMessage("user", "Go", null, null)), Picker(), Picker(new TranscriptMessage("user", new string('x', 2 * ConsultPacket.Budget), null, null)));
            // The packet is composed off this thread.
            await Task.Delay(300);
            var (open, shut) = (RowsOf(talk).ToList(), RowsOf(empty).ToList());
            check("the picker shows " + open.Count + " and " + shut.Count + " agents, not 2", open.Count == 2 && shut.Count == 2);
            check("the picker's agents cannot be chosen with a conversation to share", open.All(row => row.IsEnabled));
            check("the picker's agents can be chosen with neither a conversation nor a question", shut.All(row => !row.IsEnabled));
            check("the picker's line of a short conversation: " + FootOf(talk), FootOf(talk) == "Sharing last message · Same folder");
            check("the picker's line of a conversation that is cut: " + FootOf(full), FootOf(full) == "Sharing last message · 1 shortened");

            // The options: shut at first with what is chosen on their button, and never open beside the preview.
            _preferences.ConsultEffort = "high";
            var chosen = Picker(new TranscriptMessage("user", "Go", null, null));
            // Opened, as this one is typed in: a box that is in no window does not say that its text changed.
            flyout.Content = chosen;
            flyout.ShowAt(header);
            check("the picker did not open", await EventuallyAsync(() => flyout.IsOpen && chosen.IsLoaded));
            await Task.Delay(300);
            var foot = chosen.Children.OfType<Grid>().SelectMany(part => part.Children.OfType<StackPanel>()).SelectMany(part => part.Children.OfType<Button>()).ToList();
            (StackPanel Part, ComboBox? Effort, TextBox? Model) FieldsOf(StackPanel page) => page.Children.OfType<StackPanel>().SelectMany(part => part.Children.OfType<Grid>().Select(grid => (Part: part, Effort: grid.Children.OfType<ComboBox>().FirstOrDefault(), Model: grid.Children.OfType<TextBox>().FirstOrDefault()))).FirstOrDefault(found => found.Effort is not null);
            var fields = FieldsOf(chosen);
            // The one part with a scrolled text.
            var preview = chosen.Children.OfType<StackPanel>().FirstOrDefault(part => part.Children.OfType<ScrollViewer>().Any());
            var question = chosen.Children.OfType<TextBox>().FirstOrDefault();
            string Foot() => string.Join(", ", foot.Select(button => button.Content));
            check("the picker's options are not there", foot.Count == 2 && fields is { Effort.Items.Count: 6, Model: not null } && preview is not null && question is not null);
            if (foot.Count == 2 && fields is { Effort: { } picked, Model: { } model } && preview is not null && question is not null)
            {
                async Task ClickAsync(Button button) { new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke(); await Task.Delay(100); }
                bool Opened() => fields.Part.Visibility == Visibility.Visible;
                bool Previewed() => preview.Visibility == Visibility.Visible;
                check("the picker's options shut: " + Foot(), !Opened() && !Previewed() && Foot() == "Options (High) ▸, Preview ▸" && picked.SelectedItem is ComboBoxItem { Tag: "high" });
                await ClickAsync(foot[0]);
                check("the picker's options open: " + Foot(), Opened() && !Previewed() && Foot() == "Options ▾, Preview ▸");
                model.Text = " smoke-model ";
                await ClickAsync(foot[1]);
                check("the picker's options beside the preview: " + Foot(), !Opened() && Previewed() && Foot() == "Options (High + model) ▸, Preview ▾");
                await ClickAsync(foot[0]);
                check("the picker's preview beside the options: " + Foot(), Opened() && !Previewed() && Foot() == "Options ▾, Preview ▸");
                await ClickAsync(foot[0]);
                check("the picker's options stay open: " + Foot(), !Opened() && !Previewed() && Foot() == "Options (High + model) ▸, Preview ▸");

                // A model that is none is said in the picker, which stays as it was typed in and starts nothing.
                // The box says so a moment after its text is set, and the click comes after that, as it does by hand.
                var heard = "";
                model.TextChanged += (_, _) => heard = model.Text;
                (question.Text, model.Text) = ("Smoke question", "--smoke");
                check("the picker's model box did not say that it changed", await EventuallyAsync(() => heard == "--smoke"));
                await ClickAsync(RowsOf(chosen).First());
                var said = fields.Part.Children.OfType<TextBlock>().FirstOrDefault(words => words.Visibility == Visibility.Visible)?.Text ?? "";
                check($"the picker with a model that is none: {said}, closed {closed} times, {question.Text}, {model.Text}", Opened() && closed == 0 && said.StartsWith("The model is not a model ID", StringComparison.Ordinal) && question.Text == "Smoke question" && model.Text == "--smoke");
                model.Text = "smoke-model";
                check("the picker still refuses a model that was changed", await EventuallyAsync(() => heard == "smoke-model" && fields.Part.Children.OfType<TextBlock>().All(words => words.Visibility == Visibility.Collapsed)));
                check("the picker closed while it was checked", flyout.IsOpen);
                check("the next picker has the model of the one before", FieldsOf(Picker()) is { Model.Text: "", Effort.SelectedItem: ComboBoxItem { Tag: "high" } });
            }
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
