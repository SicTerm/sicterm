using System.Diagnostics;
using System.Text.Json;
using Sic.Core.Appearance;
using Sic.Core.Sessions.Runtime;
using Sic.Core.Shell;
using Sic.Core.State;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Sic.App;

/// <summary>
/// A right-click: whether the user has a terminal selection (find's own is none), whether the program has mouse reporting on, whether it copied
/// (OSC 52) since the last click, and the selection as the click found it, or, when it is too long to come with the request, the number the page keeps it
/// under (<see cref="TerminalView.TakeSnapshotAsync"/>).
/// </summary>
internal sealed record TerminalContextMenuRequest(double X, double Y, bool HasSelection, bool MouseReporting = false, bool ProgramCopied = false, string? Selection = null, int? Snapshot = null);

/// <summary>What came of text to be put in a prompt as it is (<see cref="TerminalView.InsertExactAsync"/>).</summary>
internal enum ExactInsert
{
    /// <summary>All of it was written to the program.</summary>
    Inserted,
    /// <summary>A probe: it would go in.</summary>
    Ready,
    /// <summary>The program shows no screen of its own.</summary>
    NoScreen,
    /// <summary>The program takes no bracketed pastes.</summary>
    NoPaste,
    /// <summary>How the program takes pastes, or its screen, may have changed since the page looked, so nothing was written.</summary>
    Changed,
    /// <summary>The program's newest report of itself is that it waits for the user, which the window may not have heard yet, so nothing was written.</summary>
    Waits,
    /// <summary>The caller no longer allowed it as it was to be written.</summary>
    Refused,
    /// <summary>Nothing was written: the program has stopped, or the page did not answer in time.</summary>
    NotWritten,
    /// <summary>The write broke off: how much the program has is not known.</summary>
    Unconfirmed
}

/// <summary>One xterm.js renderer in a WebView2 bound to one run of a program (<see cref="ConPtyBackend"/>). The host draws every piece of chrome; the page draws only cells.</summary>
internal sealed class TerminalView : Grid, IPaneLayer, IAsyncDisposable
{
    private const string Host = "appassets.sic.local";
    private const string PageBase = "https://appassets.sic.local/terminal.html";
    /// <summary>The page's colors (<see cref="RendererTheme"/>), made once: neither palette ever changes.</summary>
    private static readonly object DarkPage = RendererTheme(ThemeCatalog.Terminal), LightPage = LightRendererTheme();
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly WebView2 _webView = new() { Opacity = 0 };
    private string? _page;
    private readonly string _browserDirectory;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Set when the view first joins the window, cancelled if it is disposed before then; see WaitForPageAsync.
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ConPtyBackend? _run;
    private Task? _initialization;
    private int _columns = 120, _rows = 30;
    private bool _disposed;
    private Task? _disposal;
    // Set while the console host starts off the UI thread (StartAsync), when there is no session yet to say the pane is taken.
    private bool _starting;
    private PaneNeighbors _neighbors;
    private bool _dropOutlined;

    internal Task Ready => _ready.Task;
    /// <summary>How long the terminal page may take to load once the view is in the window. Verification shortens it.</summary>
    internal static TimeSpan LoadBudget { get; set; } = TimeSpan.FromSeconds(25);
    internal bool IsRunning => _run is { IsRunning: true };
    /// <summary>The run the terminal shows, or showed last; null until it has started.</summary>
    internal ConPtyBackend? Run => _run;
    /// <summary>The process the terminal runs and when it started; null until it has started.</summary>
    internal int? ProcessId => _run?.ProcessId;
    internal DateTimeOffset? ProcessStartedAt => _run?.Identity.Process.StartedAt;
    internal event Action<Exception>? Failed;
    internal event Action<int>? Exited;
    /// <summary>The terminal showed output, the latest that long ago: the page posts at most one report a burst, at its start and once at its end;
    /// and whether that was only what had been kept for it before it loaded (<see cref="AttachHeadless"/>),
    /// and how long ago the last output before each send of that burst was, which a redraw at its end would hide.</summary>
    internal event Action<TimeSpan, bool, IReadOnlyList<TimeSpan>>? Activity;
    /// <summary>The program is about to be given another size, which makes it draw its screen again.</summary>
    internal event Action? Resizing;
    // The bell, the title and the program's own reports are read from the output here, as it leaves the pseudoconsole
    // (TerminalOscScanner), not by the page: a hidden tab's page runs late, and a program asking whether the terminal reads
    // OSC 7501 waits for the answer. Raised on the UI thread, once each, after the output that carried them is handed over.
    internal event Action? Bell;
    internal event Action<string>? TitleChanged;
    /// <summary>The program reported its state over OSC 7501 (docs/decisions/program-status.md): the report's body as sent, for <see cref="Sic.Core.Agents.ProgramStatus.Parse"/>.</summary>
    internal event Action<string>? StatusReported;
    /// <summary>Terminal input before the write. A completed mouse click reports no additional bytes.</summary>
    internal event Action<TerminalInput>? Input;
    /// <summary>The pane's count of its input, which text put in from another pane goes into as it is written, whatever holds up the window's thread (<see cref="WriteInsertAsync"/>).</summary>
    internal InputOwnership? InputCount { get; set; }
    internal Func<bool>? ConsumeFocusingClick { get; set; }
    /// <summary>The user pressed the mouse in the terminal of a running program.</summary>
    internal event Action? Pressed;
    private bool _focusOnlyPress;
    internal event Action<TerminalContextMenuRequest>? ContextMenuRequested;
    internal event Action<string, string?>? Shortcut;
    /// <summary>
    /// The program put text on the clipboard (OSC 52), this long after the user's last key, click or drag in the terminal (null
    /// when there was none); the page takes writes only, never a read.
    /// </summary>
    internal event Action<string, TimeSpan?>? ProgramCopied;
    /// <summary>
    /// Files, folders or text dropped on the terminal, as the text to paste: the paths quoted for PowerShell, or the text. The
    /// pane pastes it as it pastes the clipboard. With it comes what <see cref="DropMade"/> answered as the drop was made.
    /// </summary>
    internal event Action<string, long>? Dropped;
    /// <summary>Something was dropped on the terminal, and nothing of it is read yet, which can take a while. Answers how often something had been given the keyboard by then.</summary>
    internal Func<long>? DropMade { get; set; }
    /// <summary>The program asked to put this many characters on the clipboard, more than one message carries; nothing was copied.</summary>
    internal event Action<int>? ProgramCopyRefused;
    /// <summary>Text the user pasted, dropped or, when true, copied was more than one message carries: nothing was pasted or copied, and a selection stays.</summary>
    internal event Action<bool>? TextTooLarge;
    internal event Action<int, int>? SearchResults;
    /// <summary>Whether the alternate screen now shows, where a full-screen program draws every row and the terminal keeps no scrollback.</summary>
    internal event Action<bool>? ScreenChanged;
    /// <summary>The wheel went to the program, which drew other rows under the find bar's marks; the page cleared them (terminal.ts).</summary>
    internal event Action? FindPaused;
    /// <summary>Whether the alternate screen shows, as the page last said.</summary>
    internal bool AlternateScreen { get; private set; }
    /// <summary>
    /// The drag caption for files and folders. SIC only types their paths, but what the program does with them is its own
    /// affair: Claude Code attaches a dropped image, so an agent pane says Add to prompt where PowerShell says Paste path.
    /// </summary>
    internal string FileDropCaption { get; set; } = "Paste path";

    /// <summary>
    /// Whether the program in the view opens a link itself when it has the mouse, as Claude Code does in its fullscreen mode:
    /// the page then leaves Ctrl+click on a link to it, which would otherwise open the link a second time (terminal.ts, openLink).
    /// </summary>
    internal bool ProgramOpensLinks { get; set; }

    /// <summary>
    /// The font and size the page opens with (Settings → Terminal), carried in the page's address so the terminal is built in
    /// them: the grid the page reports ready with is then the pane's true grid, the pseudoconsole starts at it, and the
    /// appearance sent after the start changes nothing. They used to reach the page only then, so a font or size other than
    /// the page's own made every start resize the pseudoconsole and the agent repaint its first screen.
    /// </summary>
    internal string FontFamily { get; init; } = "Cascadia Mono, Consolas, monospace";
    internal int FontSize { get; init; } = 14;

    /// <summary>
    /// Settings → Terminal opacity, in percent (<see cref="TerminalOpacity"/>), as the view starts; carried in the page's address
    /// so the first paint has it. A change later comes with <see cref="ApplyBackgroundOpacityAsync"/> or the
    /// appearance (<see cref="ApplyAppearanceAsync"/>). Dark and light terminals take it alike.
    /// </summary>
    internal int BackgroundOpacity
    {
        get => _backgroundOpacity;
        init { _backgroundOpacity = TerminalOpacity.Clamp(value); PaintBacking(); }
    }

    /// <summary>
    /// Whether the terminal is light, from the view's making to its end (<see cref="TerminalBackground"/>): the page, the backing,
    /// find and, by the request it starts (<see cref="TerminalLaunchRequest.Light"/>), the answers to the program go by the one palette.
    /// </summary>
    internal bool Light { get; }
    /// <summary>
    /// The background the terminal shows, solid whatever Terminal opacity says: the palette's, or a program's own (OSC 11) for
    /// as long as it has one, as the page tells. What the zoom covers the pane with while it moves (SessionPane.Cover).
    /// </summary>
    internal SolidColorBrush SolidBackground { get; } = new(Microsoft.UI.Colors.Transparent);
    private TerminalPalette Palette => Light ? ThemeCatalog.LightTerminal : ThemeCatalog.Terminal;
    private string Accent => Css(Light ? ThemeCatalog.LightTerminalAccent : ThemeCatalog.TerminalAccent);

    /// <summary>
    /// The contrast the page brings a program's text to in a light terminal (xterm's minimumContrastRatio), since a program picks
    /// some of its colors for a dark one whatever it is told: 4.5:1, or a high contrast theme's 7:1. A dark terminal's colors
    /// are drawn as they come, and nothing of this reaches its page.
    /// </summary>
    internal double Contrast { get; set; } = ContrastNeeds.Usual.Text;

    /// <summary>The page's address, with the colors, the font, the size and the opacity it opens with; what every navigation and message is checked against.</summary>
    private string Page => _page ??= PageBase + "?bg=" + Palette.Background.ToLowerInvariant() + "&fg=" + Palette.Foreground.ToLowerInvariant()
        + "&font=" + Uri.EscapeDataString(FontFamily) + "&size=" + FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "&opacity=" + TerminalOpacity.Alpha(_backgroundOpacity).ToString(System.Globalization.CultureInfo.InvariantCulture)
        + (Light ? "&contrast=" + Contrast.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");

    /// <summary>
    /// The color WinUI's WebView2 fills its browser's backing layer with, where the page has painted nothing yet or paints
    /// see-through. WinUI takes it from a brush of this name in the control's own resources and makes one in the app theme's
    /// background (#202020 in the dark theme) only when none is there (microsoft-ui-xaml, controls/dev/WebView2/WebView2.cpp,
    /// GetThemeBackgroundColor), so the view puts its own there first: the terminal's background when solid, clear when the
    /// terminal is see-through, so the window's backdrop shows through the page (docs/decisions/window-transparency.md). Not a
    /// documented contract: the smoke fails if WinUI makes a brush of its own beside it (<see cref="BackingIsOurs"/>).
    /// </summary>
    internal static readonly string[] BackingKeys = ["BrushForThemeBackgroundColor", "BrushForThemeBackgroundColor_HC"];
    private readonly SolidColorBrush _backing = new(Microsoft.UI.Colors.Transparent);
    private int _backgroundOpacity = TerminalOpacity.Max;

    /// <summary>The backing and the view's own background (seen until the browser is up) for the opacity now set.</summary>
    private void PaintBacking()
    {
        var solid = Theme.Parse(Palette.Background);
        _backing.Color = TerminalOpacity.SeeThrough(_backgroundOpacity) ? Microsoft.UI.Colors.Transparent : solid;
        if (Background is SolidColorBrush own) own.Color = Theme.WithAlpha(solid, TerminalOpacity.Alpha(_backgroundOpacity));
    }

    /// <summary>
    /// Settings → Terminal opacity changed while the view is open, dark or light; a card stays solid (<see cref="Card"/>). WinUI reads the backing brush as the browser's visual is
    /// attached, on every Loaded, so a view on screen that crosses between solid and see-through has its browser taken out
    /// and put back to have it read again; a view not on screen reads it as its tab is next shown. Turning the control's
    /// theme over and back, the other time WinUI reads it, was tried first: after the view had been off screen once (a tab
    /// change), the control raised no theme change and the backing stayed as it was (December 3, 2026).
    /// </summary>
    private void SetBackgroundOpacity(int percent)
    {
        percent = Card ? TerminalOpacity.Max : TerminalOpacity.Clamp(percent);
        if (percent == _backgroundOpacity) return;
        var wasSeeThrough = TerminalOpacity.SeeThrough(_backgroundOpacity);
        _backgroundOpacity = percent;
        PaintBacking();
        if (wasSeeThrough == TerminalOpacity.SeeThrough(percent) || _webView.CoreWebView2 is null || !_webView.IsLoaded) return;
        // Until it has loaded again it takes no keyboard: one asked for meanwhile waits, as for any pane that loads, and so does the one it has now.
        _browserAway = true;
        void Back(object sender, RoutedEventArgs args) { _webView.Loaded -= Back; _browserAway = false; BrowserBack?.Invoke(this, args); }
        _webView.Loaded += Back;
        if (HasFocus) BrowserLeaving?.Invoke();
        var index = Children.IndexOf(_webView);
        Children.RemoveAt(index);
        Children.Insert(index, _webView);
    }

    // The browser was taken out and put back, and has yet to load (SetBackgroundOpacity).
    private bool _browserAway;

    /// <summary>Whether the view can be given the keyboard: it has loaded, and its browser with it.</summary>
    internal bool InputLoaded => IsLoaded && !_browserAway;

    /// <summary>The browser has the keyboard and is about to be taken out.</summary>
    internal event Action? BrowserLeaving;

    /// <summary>The browser that was taken out has loaded again.</summary>
    internal event RoutedEventHandler? BrowserBack;

    /// <summary>
    /// Whether the view is on the zoom's card (MainWindow.Zoom.cs). A card is solid whatever Terminal opacity says: the browser's
    /// picture takes the place of the XAML beneath it but not of the other terminals', so a see-through card showed their
    /// text through its own, and the desktop more clearly over its own empty place than over them (Chris, December 4, 2026).
    /// Taken up by the next <see cref="ApplyBackgroundOpacityAsync"/> or <see cref="ApplyAppearanceAsync"/>.
    /// </summary>
    internal bool Card { get; set; }

    /// <summary>
    /// The color find marks the match it is on with: the pane's border color (Settings → Highlight color), with the
    /// other matches in a paler shade of it; null for the terminal's own accent and selection color, as before December 4, 2026.
    /// </summary>
    internal Windows.UI.Color? FindColor { get; set; }

    /// <summary>The colors find marks with, for the page: the match it is on, and the others.</summary>
    private (string Active, string Others) FindColors()
    {
        static string Hex(Windows.UI.Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";
        return FindColor is { } color
            ? (Hex(color), Hex(Theme.Over(Theme.WithAlpha(color, 0.4), Theme.Parse(Palette.Background))))
            : (Accent, Css(Palette.Selection));
    }

    /// <summary>Settings → Highlight color changed, or the theme whose accent it is: find's two colors alone, to a page that is up, and a light one's contrast, which the theme sets too.</summary>
    internal async Task ApplyFindColorAsync()
    {
        if (!Ready.IsCompletedSuccessfully || _webView.CoreWebView2 is null) return;
        var (active, others) = FindColors();
        await _webView.CoreWebView2.ExecuteScriptAsync("window.sic.setAppearance(" + (Light ? JsonSerializer.Serialize(new { searchMatch = others, searchActive = active, minimumContrast = Contrast })
            : JsonSerializer.Serialize(new { searchMatch = others, searchActive = active })) + ")");
    }

    /// <summary>
    /// Settings → Terminal opacity, as the slider moves: the backing at once, and the page's background once the page is up
    /// (a page still loading takes it with the appearance its start applies).
    /// </summary>
    internal async Task ApplyBackgroundOpacityAsync(int percent)
    {
        SetBackgroundOpacity(percent);
        if (!Ready.IsCompletedSuccessfully || _webView.CoreWebView2 is null) return;
        var alpha = TerminalOpacity.Alpha(_backgroundOpacity).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _webView.CoreWebView2.ExecuteScriptAsync("window.sic.setAppearance({ backgroundOpacity: " + alpha + " })");
    }

    /// <summary>Verification: the backing brush is the view's own under each of WinUI's names, and WinUI has added no brush of its own beside them.</summary>
    internal bool BackingIsOurs =>
        _webView.Resources.Count == BackingKeys.Length
        && BackingKeys.All(key => _webView.Resources.TryGetValue(key, out var brush) && ReferenceEquals(brush, _backing));

    /// <summary>Verification: the backing's alpha, 0 when the window's backdrop shows through the browser.</summary>
    internal byte BackingAlpha => _backing.Color.A;

    /// <summary>
    /// The sides the page takes Alt+Arrow toward: those another pane of its tab lies on, never the tab strip's. The rest reach
    /// the terminal. The page decides as the key comes in, so the sides are sent whenever they
    /// change and again once the page is ready.
    /// </summary>
    internal PaneNeighbors Neighbors
    {
        get => _neighbors;
        set
        {
            if (_neighbors == value) return;
            _neighbors = value;
            SendNeighbors();
        }
    }

    /// <summary>The terminal's colors are <see cref="ThemeCatalog.Terminal"/>, or <see cref="ThemeCatalog.LightTerminal"/>, whatever the app theme; see the first for why.</summary>
    internal TerminalView(string browserDirectory, bool light = false)
    {
        Light = light;
        _browserDirectory = browserDirectory;
        // The page paints the terminal's background itself, at Settings → Terminal opacity; the browser's own default is clear
        // so nothing solid lies under a see-through page, and the backing under it is the view's (BackingKeys).
        foreach (var key in BackingKeys) _webView.Resources[key] = _backing;
        Background = new SolidColorBrush(Theme.Parse(Palette.Background));
        SolidBackground.Color = Theme.Parse(Palette.Background);
        PaintBacking();
        _webView.DefaultBackgroundColor = Microsoft.UI.Colors.Transparent;
        Children.Add(_webView);
        // Files, folders and text dragged from another app. Under WinUI the WebView2 does not hand such a drag to the page (seen
        // October 4, 2026: a not-allowed cursor), so the view takes it here and pastes as the page's own drop would.
        AllowDrop = true;
        DragOver += OnDragOver;
        DragLeave += (_, _) => OutlineDrop(false);
        Drop += OnDrop;
        Loaded += async (_, _) =>
        {
            if (_initialization is not null || _disposal is not null) return;
            _loaded.TrySetResult();
            _initialization = InitializeAsync();
            try { await _initialization; }
            catch (Exception exception) { LoseView(exception); }
        };
    }

    /// <summary>
    /// One browser environment per browser folder, shared by every terminal and made once: each view used to make its own,
    /// which found the runtime and opened the user data folder again for every pane. The first use also brings up the shared
    /// browser process, so <see cref="WarmUp"/> asks for it at launch, off the critical path, before any terminal needs it.
    /// Used on the UI thread only. A creation that fails is not kept: the next terminal, or Retry, makes it again rather than failing on
    /// the same error. A PC without the WebView2 Runtime fails with <see cref="WebViewRuntimeMissingException"/>.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<CoreWebView2Environment>> Environments = new(StringComparer.OrdinalIgnoreCase);

    internal static Task<CoreWebView2Environment> EnvironmentAsync(string browserDirectory) =>
        Made(browserDirectory) is { } made ? made
        : RuntimeMissing ? Task.FromException<CoreWebView2Environment>(new WebViewRuntimeMissingException())
        : Environments[browserDirectory] = CreateEnvironmentAsync(browserDirectory);

    /// <summary>The folder's environment, made or being made; null when there is none or its creation failed, at once or later.</summary>
    private static Task<CoreWebView2Environment>? Made(string browserDirectory) =>
        Environments.TryGetValue(browserDirectory, out var made) && !made.IsFaulted && !made.IsCanceled ? made : null;

    /// <summary>Lets go of an environment still being made after its time ran out, so the next caller makes another rather than waiting on it too.</summary>
    internal static void ForgetStalledEnvironment(string browserDirectory)
    {
        if (Made(browserDirectory) is { IsCompleted: false }) Environments.TryRemove(browserDirectory, out _);
    }

    /// <summary>Whether this PC has no WebView2 Runtime, as the loader finds it now.</summary>
    internal static bool RuntimeMissing => WebViewRuntime.IsMissing(CoreWebView2Environment.GetAvailableBrowserVersionString);

    // Looked up only until the folder's environment is made: one made, or being made, has found the runtime.
    private static bool LacksRuntime(string browserDirectory) => Made(browserDirectory) is null && RuntimeMissing;

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync(string browserDirectory) =>
        await CoreWebView2Environment.CreateWithOptionsAsync(null, browserDirectory, null);

    /// <summary>
    /// Starts the browser environment ahead of the first terminal; nothing waits for it, and a failure is the first terminal's to report.
    /// False when this PC has no WebView2 Runtime to start, which the window says at once (MainWindow.WebViewRuntime.cs).
    /// </summary>
    internal static bool WarmUp(string browserDirectory)
    {
        var environment = EnvironmentAsync(browserDirectory);
        _ = environment.ContinueWith(task => Diagnostics.Log("browser warm-up: " + task.Exception?.GetBaseException().Message),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return environment.Exception?.GetBaseException() is not WebViewRuntimeMissingException;
    }

    /// <summary>Why the terminal can be shown no more, whatever its program does: its page never loaded, or is gone with its browser. Null while it can, after an error the page goes on from too.</summary>
    internal Exception? ViewFailure { get; private set; }

    /// <summary>The page is lost for good (<see cref="ViewFailure"/>). One that goes as its terminal is closed is no failure.</summary>
    private void LoseView(Exception exception)
    {
        if (_disposal is not null) return;
        ViewFailure ??= exception;
        _ready.TrySetException(exception);
        Failed?.Invoke(exception);
    }

    private async Task InitializeAsync()
    {
        var environment = await EnvironmentAsync(_browserDirectory);
        await _webView.EnsureCoreWebView2Async(environment);
        var core = _webView.CoreWebView2 ?? throw new InvalidOperationException(WebViewRuntime.BrowserFailed);
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = true;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsPinchZoomEnabled = false;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsBuiltInErrorPageEnabled = false;
        core.SetVirtualHostNameToFolderMapping(Host, Path.Combine(AppContext.BaseDirectory, "Assets", "terminal"), CoreWebView2HostResourceAccessKind.DenyCors);
        core.NavigationStarting += (_, args) => { if (!string.Equals(args.Uri, Page, StringComparison.OrdinalIgnoreCase)) args.Cancel = true; };
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.NavigationCompleted += (_, args) =>
        {
            if (args.IsSuccess) return;
            LoseView(new InvalidOperationException("The terminal page failed to load: " + args.WebErrorStatus));
        };
        CoreWebView2ProcessFailedKind? failedLast = null;
        core.ProcessFailed += (_, args) =>
        {
            var kind = args.ProcessFailedKind;
            // A page that does not answer is reported every few seconds for as long as it does not.
            if (kind != failedLast) Diagnostics.Log($"terminal: a browser process failed ({kind}, process {ProcessId})");
            failedLast = kind;
            if (WebViewRuntime.EndsPage(kind.ToString())) LoseView(new InvalidOperationException(WebViewRuntime.PageGone));
        };
        core.WebMessageReceived += HandleMessage;
        core.Navigate(Page);
    }

    private async void HandleMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (!string.Equals(args.Source, Page, StringComparison.OrdinalIgnoreCase)) return;
            // Read once: each read marshals the text from the browser, and a keystroke and an output report come this way.
            var json = args.WebMessageAsJson;
            // Of the user's own text the page says so instead of sending it ("too-large").
            if (json.Length > ClipboardText.MessageLimit) return;
            using var document = JsonDocument.Parse(json);
            var message = document.RootElement;
            var type = message.GetProperty("type").GetString();
            // Under another view the user does nothing here: what they did as it was covered may come only now (CoveredInput).
            if (_covered && !CoveredInput.Counts(type, fromUser: !message.TryGetProperty("insert", out _) && FromUser(message))) return;
            switch (type)
            {
                case "ready":
                    _columns = message.GetProperty("columns").GetInt32();
                    _rows = message.GetProperty("rows").GetInt32();
                    _pageHidden = message.TryGetProperty("hidden", out var readyHidden) && readyHidden.ValueKind == JsonValueKind.True;
                    _credits.Reset();
                    // A terminal started before its page (StartAsync's headless start) hands its output over now.
                    if (_run is { } started && _headless is { } held) AttachHeadless(started, held);
                    _webView.Opacity = 1;
                    _ready.TrySetResult();
                    SendNeighbors();
                    break;
                case "renderer-error":
                    var rendererError = new InvalidOperationException("Terminal renderer: " + message.GetProperty("message").GetString());
                    // One before the page was ready keeps it from ever being so; after that the page goes on.
                    if (!Ready.IsCompletedSuccessfully) LoseView(rendererError);
                    else Failed?.Invoke(rendererError);
                    break;
                case "background":
                    if (ScreenBackground.Read(message, Palette.Background) is { } shown) SolidBackground.Color = Theme.Parse(shown);
                    break;
                case "renderer-warning":
                    Diagnostics.Log("Terminal renderer: " + message.GetProperty("message").GetString());
                    break;
                case "pointer-down" when IsRunning:
                    // Keep the press and its drag and release together, even if control changes mid-gesture.
                    _focusOnlyPress = message.GetProperty("focusing").GetBoolean() && ConsumeFocusingClick?.Invoke() == true;
                    Pressed?.Invoke();
                    break;
                case "focus-input" when IsRunning:
                    await FocusInputAsync();
                    break;
                case "program-click" when IsRunning && !_focusOnlyPress:
                    Input?.Invoke(TerminalInput.ProgramClick);
                    break;
                // Text put in by the host itself, as the program is to have it: whoever asked for it writes it, or drops it when it comes too late.
                case "input" when message.TryGetProperty("insert", out var insertId):
                    if (_inserts.GetValueOrDefault(insertId.GetString() ?? "") is { } made) made.Data += message.GetProperty("data").GetString();
                    else Diagnostics.Log("terminal: an insert that came too late was dropped");
                    break;
                case "insert-result":
                    // The text itself has come before this.
                    if (_inserts.GetValueOrDefault(message.GetProperty("id").GetString() ?? "") is { } judged)
                        judged.Done.TrySetResult(message.GetProperty("outcome").GetString() switch
                        {
                            "ready" => ExactInsert.Ready, "no-screen" => ExactInsert.NoScreen, "no-paste" => ExactInsert.NoPaste,
                            "inserted" when judged.Data is not null => ExactInsert.Inserted, _ => ExactInsert.NotWritten
                        });
                    break;
                case "input" when IsRunning:
                    var clicked = message.TryGetProperty("button", out var button) && button.ValueKind == JsonValueKind.True;
                    var input = new TerminalInput(message.GetProperty("data").GetString() ?? "",
                        FromUser(message),
                        message.TryGetProperty("wheel", out var wheel) && wheel.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("enter", out var enter) && enter.ValueKind == JsonValueKind.True,
                        clicked ? InputSource.Click : !message.TryGetProperty("source", out var source) ? InputSource.Typing : source.GetString() == "drop" ? InputSource.Drop : InputSource.Paste)
                    { FromKey = message.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.True };
                    if (_focusOnlyPress && input.FromUser && clicked) break;
                    Input?.Invoke(input);
                    await _run!.WriteAsync(input.Data);
                    break;
                case "output-ack":
                    _credits.Acknowledge();
                    break;
                case "visibility":
                    _pageHidden = message.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True;
                    // Shown again: whatever it had not acknowledged while hidden no longer holds its output back.
                    if (!_pageHidden) _credits.Reset();
                    break;
                case "resize":
                    _columns = message.GetProperty("columns").GetInt32();
                    _rows = message.GetProperty("rows").GetInt32();
                    if (IsRunning && _columns > 0 && _rows > 0) ResizePty(_run!, _columns, _rows);
                    _measured?.TrySetResult();
                    break;
                case "link" when !_focusOnlyPress:
                    // Web addresses only, and none longer than the page sends (terminal.ts, MAX_LINK).
                    if (message.GetProperty("uri").GetString() is { Length: <= 2048 } address && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    break;
                case "activity":
                    Activity?.Invoke(TimeSpan.FromMilliseconds(message.TryGetProperty("age", out var age) && age.TryGetDouble(out var ago) ? Math.Max(0, ago) : 0),
                        message.TryGetProperty("replay", out var replay) && replay.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("earlier", out var earlier) && earlier.ValueKind == JsonValueKind.Array ? [.. earlier.EnumerateArray().Select(each => TimeSpan.FromMilliseconds(Math.Max(0, each.GetDouble())))] : []);
                    break;
                case "contextmenu":
                    ContextMenuRequested?.Invoke(new TerminalContextMenuRequest(message.GetProperty("x").GetDouble(), message.GetProperty("y").GetDouble(),
                        message.TryGetProperty("hasSelection", out var selected) && selected.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("mouseReporting", out var reporting) && reporting.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("programCopied", out var programCopied) && programCopied.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("selection", out var selection) ? selection.GetString() : null,
                        message.TryGetProperty("snapshot", out var snapshot) ? snapshot.GetInt32() : null));
                    break;
                case "program-copy":
                    if (message.GetProperty("text").GetString() is { Length: > 0 } copied)
                        // Null when the user has not pressed a key or a button in the pane; TryGetDouble throws on anything but a number.
                        ProgramCopied?.Invoke(copied, message.TryGetProperty("sinceGesture", out var since) && since.ValueKind == JsonValueKind.Number
                            && since.TryGetDouble(out var milliseconds) && milliseconds >= 0 ? TimeSpan.FromMilliseconds(milliseconds) : null);
                    break;
                case "program-copy-refused":
                    ProgramCopyRefused?.Invoke(message.TryGetProperty("length", out var length) && length.TryGetInt32(out var characters) ? characters : 0);
                    break;
                case "too-large":
                    var copying = message.GetProperty("copy").GetBoolean();
                    if (copying || IsRunning) TextTooLarge?.Invoke(copying);
                    break;
                case "shortcut":
                    Shortcut?.Invoke(message.GetProperty("name").GetString() ?? "", message.TryGetProperty("text", out var text) ? text.GetString() : null);
                    break;
                case "search-results":
                    SearchResults?.Invoke(message.GetProperty("index").GetInt32(), message.GetProperty("count").GetInt32());
                    break;
                case "find-paused":
                    FindPaused?.Invoke();
                    break;
                case "screen":
                    AlternateScreen = message.GetProperty("alternate").GetBoolean();
                    ScreenChanged?.Invoke(AlternateScreen);
                    break;
                case "drop" when IsRunning:
                    // Files and folders from Explorer arrive as File objects whose full paths only the host can read; text arrives as text.
                    var asked = DropMade?.Invoke() ?? 0;
                    PasteDrop(args.AdditionalObjects is { Count: > 0 } files
                        ? PathPaste.Join(files.OfType<CoreWebView2File>().Select(file => file.Path))
                        : PathPaste.FromText(message.TryGetProperty("text", out var droppedText) ? droppedText.GetString() ?? "" : ""), asked);
                    break;
            }
        }
        catch (ObjectDisposedException) when (!IsRunning) { }
        catch (Exception exception) { Failed?.Invoke(exception); }
    }

    /// <summary>Whether the page says the user made an input message, and not the terminal: one that does not say counts as theirs.</summary>
    private static bool FromUser(JsonElement message) => !message.TryGetProperty("fromUser", out var user) || user.ValueKind != JsonValueKind.False;

    /// <summary>
    /// Tells the page a pane divider's drag or the window's sizing by an edge has begun or ended (PaneCanvas,
    /// MainWindow.SizeMove): it refits only at the end, so the agent repaints once and not mid-drag. A page not ready yet fits
    /// when it is.
    /// </summary>
    internal void HoldFit(bool held)
    {
        if (!Ready.IsCompletedSuccessfully || _disposal is not null) return;
        // None once the page is lost (TakeOutput): there is nothing to tell.
        try { _webView.CoreWebView2?.PostWebMessageAsJson(held ? """{"type":"zooming","on":true}""" : """{"type":"zooming","on":false}"""); }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or ObjectDisposedException) { }
    }

    /// <summary>
    /// Tells a ready page its sides; a page still loading hears them when it reports ready. A page whose browser has gone
    /// reports that through its own output and failure paths, and a split or close must not fail over it.
    /// </summary>
    private void SendNeighbors()
    {
        if (!Ready.IsCompletedSuccessfully || _disposal is not null) return;
        var message = JsonSerializer.Serialize(new { type = "neighbors", left = _neighbors.Left, right = _neighbors.Right, up = _neighbors.Up, down = _neighbors.Down });
        // None once the page is lost (TakeOutput): there is nothing to tell.
        try { _webView.CoreWebView2?.PostWebMessageAsJson(message); }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or ObjectDisposedException) { }
    }

    /// <summary>
    /// Waits for the terminal page, counting only the time since the view joined the window. A TabView holds only the
    /// selected tab's content, so a view made for a pane in another tab is not loaded and its page cannot start; the budget
    /// used to run from the moment the view was made, and a start whose tab was not showing then failed with "The operation
    /// has timed out." unless the tab was shown in time. It now waits for the tab, without a limit. Disposing the view ends
    /// the wait with a cancellation, whichever part of it is under way, and so does <paramref name="cancellationToken"/>.
    /// </summary>
    internal async Task WaitForPageAsync(CancellationToken cancellationToken = default)
    {
        await _loaded.Task.WaitAsync(cancellationToken);
        try { await Ready.WaitAsync(LoadBudget, cancellationToken); }
        catch (TimeoutException) { throw new TimeoutException("The terminal page did not load within " + StartConflict.Elapsed(LoadBudget) + "."); }
    }

    /// <summary>
    /// Starts <paramref name="request"/> once the page is ready. <paramref name="mayStart"/> is asked again at that moment,
    /// since the wait can be long: a close decided meanwhile (a tab, a pane, a Quit) has already asked the running agents to
    /// exit, and one started after that would be stopped by the teardown without being asked. <paramref name="cancellationToken"/>
    /// ends the wait for the page. <paramref name="refusal"/> is asked once, on the worker that makes the process, right before it is made:
    /// a reason not to start (a resume whose conversation was marked removed in its agent, or deleted from SicTerm, while the start
    /// waited) ends the start with that reason, and nothing is started. A terminal already running is never asked.
    /// Started, it takes no keyboard: its pane gives it that (SessionPane.StartAsync).
    /// </summary>
    internal async Task StartAsync(TerminalLaunchRequest request, Func<bool>? mayStart = null, (int Columns, int Rows)? headless = null, CancellationToken cancellationToken = default,
        Func<string?>? refusal = null)
    {
        if (request.Light != Light) throw new ArgumentException("The program would be told of another background than the terminal's.", nameof(request));
        // Before anything runs: a terminal started headless needs no page yet, and its program would run where no page can ever show it.
        if (LacksRuntime(_browserDirectory)) throw new WebViewRuntimeMissingException();
        if (headless is { } grid && !Ready.IsCompleted) { await StartHeadlessAsync(request, mayStart, grid, refusal); return; }
        // A page ready before its start was asked for was made elsewhere (TerminalViewPool's spare) and measured that place.
        var prewarmed = Ready.IsCompletedSuccessfully;
        await WaitForPageAsync(cancellationToken);
        if (prewarmed) await RemeasureAsync();
        // The page can report ready and the view be closed before this continuation runs; nothing may start in a closed view.
        if (_disposal is not null || mayStart?.Invoke() == false) throw new OperationCanceledException("The terminal was closed before it started.");
        if (IsRunning || _starting) throw new InvalidOperationException("This pane already owns a running terminal.");
        // Off the UI thread (December 13, 2026): the pipes, the console host and the process take tens of milliseconds, more
        // under an antivirus, which held every frame of the window while a Resume all started its panes. The terminal inherits
        // SicTerm's variables, brought in line first with any an installer changed (read once for a burst of starts).
        _starting = true;
        var (columns, rows) = (_columns, _rows);
        ConPtyBackend run;
        try { run = await Task.Run(() => { EnvironmentRefresh.ApplyIfStale(); Authorize(refusal); return ConPtyBackend.Start(request with { Columns = columns, Rows = rows }, new PageOutput(this)); }); }
        finally { _starting = false; }
        await OpenAsync(run, () =>
        {
            // A close decided while it started ends it here, as one decided before would have kept it from starting.
            if (_disposal is not null || mayStart?.Invoke() == false || _webView.CoreWebView2 is null) throw new OperationCanceledException("The terminal was closed while it started.");
            _run = run;
            // The page can have changed size while the console host started: the pseudoconsole takes the page's size now, never the
            // one it was started with.
            if ((_columns, _rows) != (columns, rows) && _columns > 0 && _rows > 0) ResizePty(run, _columns, _rows);
            SendPty(run.Host);
        });
    }

    /// <summary>
    /// Has <paramref name="prepare"/> make <paramref name="run"/>, just started, the terminal's, and then lets its output come: what it wrote meanwhile first, and its
    /// exit after that should it have ended. Whatever goes wrong before that ends the run and leaves the terminal without one, so the start fails as one
    /// whose process was never made (SessionPane.StartAsync).
    /// </summary>
    private async Task OpenAsync(ConPtyBackend run, Action prepare)
    {
        _pasteModeChangesGiven = 0;
        try { await run.OpenAsync(prepare); }
        catch
        {
            if (ReferenceEquals(_run, run)) (_run, _headless) = (null, null);
            throw;
        }
    }

    /// <summary>
    /// Starts <paramref name="request"/> now, at <paramref name="grid"/>, without waiting for the page (December 13, 2026): a pane
    /// in a tab that is not showing has no page until the tab is shown (TabView holds the selected tab's content alone), and
    /// Resume all used to show every tab in turn to start its panes. The session answers the program's questions
    /// itself (OutputWatch), and the output pump runs at once, so its title, bell and status reach the tab, while its output is kept for the page
    /// (<see cref="HeadlessOutputBuffer"/>). When the page reports ready it is told the console host, given the output, and
    /// the pseudoconsole is resized once to the page's own measure, never to anything older (<see cref="AttachHeadless"/>).
    /// </summary>
    /// <summary>
    /// The start's last question (<see cref="StartAsync"/>'s refusal), asked on the worker that makes the process, after the
    /// variables are brought in line and immediately before the process is made, so nothing on the UI thread waits on it.
    /// </summary>
    private static void Authorize(Func<string?>? refusal)
    {
        if (refusal?.Invoke() is { } refused) throw new StartRefusedException(refused);
    }

    private async Task StartHeadlessAsync(TerminalLaunchRequest request, Func<bool>? mayStart, (int Columns, int Rows) grid, Func<string?>? refusal)
    {
        if (_disposal is not null || mayStart?.Invoke() == false) throw new OperationCanceledException("The terminal was closed before it started.");
        if (IsRunning || _starting) throw new InvalidOperationException("This pane already owns a running terminal.");
        _starting = true;
        ConPtyBackend run;
        try { run = await Task.Run(() => { EnvironmentRefresh.ApplyIfStale(); Authorize(refusal); return ConPtyBackend.Start(request with { Columns = grid.Columns, Rows = grid.Rows }, new PageOutput(this)); }); }
        finally { _starting = false; }
        await OpenAsync(run, () =>
        {
            if (_disposal is not null || mayStart?.Invoke() == false) throw new OperationCanceledException("The terminal was closed while it started.");
            _run = run;
            // The page may have loaded while the console host started (its tab shown meanwhile): it takes the output as a page would.
            if (Ready.IsCompletedSuccessfully && _webView.CoreWebView2 is not null) AttachHeadless(run, null);
            else _headless = new HeadlessOutputBuffer();
        });
    }

    /// <summary>
    /// The page of a terminal started headless is ready: the console host goes to it before any output, then the output kept
    /// meanwhile, then the pseudoconsole takes the page's grid if it was started at another. On the UI thread, as the pump's
    /// hand-overs are, so nothing kept arrives after newer output.
    /// </summary>
    private void AttachHeadless(ConPtyBackend run, HeadlessOutputBuffer? held)
    {
        var core = _webView.CoreWebView2;
        SendPty(run.Host);
        if (held is not null)
        {
            var (chunks, dropped) = held.Drain();
            foreach (var chunk in chunks) core.PostWebMessageAsJson(HeadlessOutputBuffer.AsReplay(chunk));
            if (dropped > 0) Diagnostics.Log($"terminal: {dropped} characters of output kept before the page loaded were let go (process {run.ProcessId})");
            HeadlessFlushed = chunks.Count;
        }
        _headless = null;
        if (run.IsRunning && _columns > 0 && _rows > 0 && (_columns, _rows) != run.PtySize) ResizePty(run, _columns, _rows);
    }

    // Set while a spare's start waits for its page to measure the pane it has joined (RemeasureAsync).
    private TaskCompletionSource? _measured;

    /// <summary>
    /// The grid of the pane a spare view has joined, before its program starts there: the page's own report once the pane's
    /// size reaches it, waited for briefly, then asked for. The pseudoconsole never starts at the collapsed corner's measure.
    /// </summary>
    private async Task RemeasureAsync()
    {
        var measured = _measured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (await Task.WhenAny(measured.Task, Task.Delay(TimeSpan.FromSeconds(1))) == measured.Task) return;
            measured = _measured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Browser.PostWebMessageAsJson("""{"type":"measure"}""");
            if (await Task.WhenAny(measured.Task, Task.Delay(TimeSpan.FromSeconds(1))) != measured.Task) Diagnostics.Log("terminal: a spare's page did not measure its pane; it starts at " + _columns + "x" + _rows);
        }
        finally { _measured = null; }
    }

    private void ResizePty(ConPtyBackend run, int columns, int rows)
    {
        if ((columns, rows) == run.PtySize) return;
        Resizing?.Invoke();
        run.Resize(columns, rows);
    }

    // Output kept for a page not loaded yet (StartHeadlessAsync); null once the page has it, and for a terminal started with its page.
    private volatile HeadlessOutputBuffer? _headless;
    /// <summary>What the program's output says as soon as it is read, before any page is given it; null before it starts.</summary>
    internal OutputWatch? Watch => _run?.Watch;

    /// <summary>Whether the terminal runs without its page yet: started headless, its tab not shown since.</summary>
    internal bool Headless => _headless is not null;
    /// <summary>Verification: characters of output kept for the page while it has not loaded.</summary>
    internal long HeadlessHeld => _headless?.Length ?? 0;
    /// <summary>The grid the pseudoconsole was last given, and the page's own; for verification.</summary>
    internal (int Columns, int Rows) PtySize => _run?.PtySize ?? default;
    internal (int Columns, int Rows) Grid => (_columns, _rows);
    /// <summary>Verification: how many kept messages the page was given when it loaded.</summary>
    internal int HeadlessFlushed { get; private set; }

    /// <summary>The console host the terminal's pseudoconsole runs in (<see cref="ConsoleHost"/>), null before it starts.</summary>
    internal string? PseudoconsoleHost => _run?.Host;

    /// <summary>
    /// Tells the page which console host it draws for, ahead of the host's first output (xterm's windowsPty; see terminal.ts).
    /// The packaged host reflows on any Windows, so it is never given a build below 21376, where xterm starts reflowing a ConPTY;
    /// Windows' own is given the Windows build it is.
    /// </summary>
    private void SendPty(string host)
    {
        var build = Environment.OSVersion.Version.Build;
        var buildNumber = host == ConsoleHost.Packaged ? Math.Max(build, 21376) : build;
        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "pty", buildNumber }));
        // The address gave the page its background and text alone; the rest of a light palette is there before the first output too,
        // which may ask for the cursor's color or one of the sixteen, and the page answers those.
        if (Light) _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "settings", theme = LightPage }));
    }

    /// <summary>
    /// The page of one run's output. It is given each hand-over on the window's thread, or that is kept for it while it has not loaded.
    /// A terminal under another view of its pane is given its output as ever.
    /// </summary>
    private sealed class PageOutput(TerminalView view) : ITerminalOutputSink
    {
        /// <summary>A shown page is kept a few messages ahead of xterm's parsing at most; a hidden one is never waited for, and output kept for one not loaded yet is not its to acknowledge.</summary>
        public Task ReadyAsync() => view._headless is not null ? Task.CompletedTask : view._credits.TakeAsync(() => !view._pageHidden && !view._disposed);

        public Task TakeAsync(OutputBatch batch)
        {
            // Made on the pump's thread; the bytes are the pump's again once this is done.
            var message = batch.Bytes.IsEmpty ? null : OutputMessage(batch.Bytes);
            return view.DispatchAsync(() => view.TakeOutput(message, batch));
        }

        public Task ExitedAsync(int exitCode) => view.DispatchAsync(() =>
        {
            if (view.LostOutputs > 1) Diagnostics.Log($"terminal: {view.LostOutputs} messages, {view.LostOutputBytes} bytes, were dropped for want of a browser");
            view.Exited?.Invoke(exitCode);
        });

        public Task FailedAsync(Exception exception)
        {
            Diagnostics.Log($"terminal: the output is shown no more (process {view.ProcessId}): {exception.Message}");
            return view._disposed ? Task.CompletedTask : view.DispatchAsync(() =>
            {
                view.OutputFailure = exception;
                view.Failed?.Invoke(exception);
            });
        }
    }

    private void TakeOutput(string? message, OutputBatch batch)
    {
        _pasteModeChangesGiven = batch.PasteModeChanges;
        // The control gives up its CoreWebView2 when it is closed, or unloaded from the tree, while output is still coming (seen
        // October 7, 2026, as a null reference from here); output with nowhere to go is dropped rather than failing the pane.
        if (message is null) { }
        else if (_headless is { } held)
        {
            held.Add(message);
            // The page reports output as activity once it writes it (activity.ts); with no page yet the
            // host does, so a tab not shown still says its agent works.
            if (!_disposed) Activity?.Invoke(TimeSpan.Zero, false, []);
        }
        else if (_webView.CoreWebView2 is { } core) core.PostWebMessageAsJson(message);
        else if (_disposal is null) LoseOutput(batch.Bytes.Length);
        if (_disposed) return;
        // An answer is recorded as sent, like xterm's own, so the redraw it brings is not taken for work.
        foreach (var answer in batch.Answers) Input?.Invoke(new(answer, FromUser: false));
        foreach (var item in batch.Events)
            switch (item.Kind)
            {
                case TerminalOscEventKind.Bell: Bell?.Invoke(); break;
                case TerminalOscEventKind.TitleChanged: TitleChanged?.Invoke(item.Value); break;
                case TerminalOscEventKind.ProgramStatusReport: StatusReported?.Invoke(item.Value); break;
            }
    }

    /// <summary>
    /// Output that a view not being closed had no browser for, in messages and bytes: lost rather than late. The first is logged as it happens, the count at
    /// the program's exit. A pane that shows another view must never bring this about (<see cref="Cover"/>).
    /// </summary>
    internal int LostOutputs { get; private set; }
    /// <summary>Why the page is given no more of the program's output, though that may run on; null while it is. Its exit is told all the same.</summary>
    internal Exception? OutputFailure { get; private set; }
    internal long LostOutputBytes { get; private set; }

    private void LoseOutput(int bytes)
    {
        LostOutputBytes += bytes;
        if (LostOutputs++ == 0) Diagnostics.Log("terminal: output dropped, the view has no browser (process " + ProcessId + ")");
    }

    // OutputWatch.PasteModeChanges of the output the page has been given. On the window's thread.
    private long _pasteModeChangesGiven;

    private const string OutputPrefix = "{\"type\":\"output\",\"data\":\"", OutputSuffix = "\"}";

    // How far ahead of xterm's parsing the page is given output.
    private readonly OutputCredits _credits = new();
    private volatile bool _pageHidden;
    /// <summary>Verification: acknowledgements received, and waits that ran out, since the view was made.</summary>
    internal int OutputAcks => _credits.Acknowledgements;
    internal int OutputCreditTimeouts => _credits.Timeouts;

    /// <summary>
    /// The page's output message, written by hand into one string of the exact length: base64 needs no escaping, the serializer's
    /// reflection is spared on the hottest path, and a batch near the limit no longer makes the base64 and then the message
    /// again, two large-object strings a hand-over while the page is behind.
    /// </summary>
    private static string OutputMessage(ReadOnlyMemory<byte> bytes) =>
        string.Create(OutputPrefix.Length + (bytes.Length + 2) / 3 * 4 + OutputSuffix.Length, bytes, static (span, state) =>
        {
            OutputPrefix.CopyTo(span);
            Convert.TryToBase64Chars(state.Span, span[OutputPrefix.Length..], out var written);
            OutputSuffix.CopyTo(span[(OutputPrefix.Length + written)..]);
        });

    private Task DispatchAsync(Action action)
    {
        if (DispatcherQueue.HasThreadAccess) { action(); return Task.CompletedTask; }
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try { action(); completed.TrySetResult(); }
            catch (Exception exception) { completed.TrySetException(exception); }
        })) completed.TrySetException(new ObjectDisposedException(nameof(TerminalView)));
        return completed.Task;
    }

    /// <summary>Asks something on the window's thread that may itself have to wait there.</summary>
    private Task<T?> DispatchAsync<T>(Func<Task<T?>> ask)
    {
        var answered = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try { answered.TrySetResult(await ask()); }
            catch (Exception exception) { answered.TrySetException(exception); }
        })) answered.TrySetResult(default);
        return answered.Task;
    }

    private static string Css(string hex) => "#" + hex.ToLowerInvariant();

    /// <summary>The light palette's, and the letter under a block cursor in its background: xterm's black does not read on the cursor's color.</summary>
    private static System.Text.Json.Nodes.JsonObject LightRendererTheme()
    {
        var theme = JsonSerializer.SerializeToNode(RendererTheme(ThemeCatalog.LightTerminal))!.AsObject();
        theme["cursorAccent"] = Css(ThemeCatalog.LightTerminal.Background);
        return theme;
    }

    private static object RendererTheme(TerminalPalette palette) => new
    {
        background = Css(palette.Background), foreground = Css(palette.Foreground), cursor = Css(palette.Cursor), selectionBackground = Css(palette.Selection),
        black = Css(palette.Black), red = Css(palette.Red), green = Css(palette.Green), yellow = Css(palette.Yellow),
        blue = Css(palette.Blue), magenta = Css(palette.Magenta), cyan = Css(palette.Cyan), white = Css(palette.White),
        brightBlack = Css(palette.BrightBlack), brightRed = Css(palette.BrightRed), brightGreen = Css(palette.BrightGreen), brightYellow = Css(palette.BrightYellow),
        brightBlue = Css(palette.BrightBlue), brightMagenta = Css(palette.BrightMagenta), brightCyan = Css(palette.BrightCyan), brightWhite = Css(palette.BrightWhite)
    };

    /// <summary>
    /// The font and the terminal options from Settings, with the view's own palette. The app theme plays no part.
    /// </summary>
    internal async Task ApplyAppearanceAsync(AppPreferences preferences)
    {
        await WaitForPageAsync();
        var (searchActive, searchMatch) = FindColors();
        SetBackgroundOpacity(TerminalOpacity.Effective(preferences.Chrome, preferences.TerminalOpacity));
        var settings = new
        {
            theme = Light ? LightPage : DarkPage, preferences.FontFamily, preferences.FontSize, searchMatch, searchActive, accent = Accent,
            cursorStyle = TerminalOptions.NormalizeCursorStyle(preferences.CursorStyle), preferences.CursorBlink,
            scrollback = TerminalOptions.ClampScrollback(preferences.Scrollback), preferences.CopyOnSelect,
            programOpensLinks = ProgramOpensLinks,
            backgroundOpacity = TerminalOpacity.Alpha(_backgroundOpacity)
        };
        await ExecuteAsync("window.sic.setAppearance(" + JsonSerializer.Serialize(settings, CamelCase) + ")"
            + (Light ? ";window.sic.setAppearance({ minimumContrast: " + Contrast.ToString(System.Globalization.CultureInfo.InvariantCulture) + " })" : ""));
    }

    private async Task<string> ScriptAsync(string expression)
    {
        await WaitForPageAsync();
        return await ExecuteAsync(expression);
    }

    /// <summary>
    /// The page's browser, for what asks something of a page that was ready. A closed terminal has none, and is <see cref="Ready"/> all the same: that is a
    /// cancellation, as a wait for the page is that a close ends.
    /// </summary>
    private CoreWebView2 Browser => _webView.CoreWebView2
        ?? throw (_disposal is not null ? new OperationCanceledException("The terminal was closed.") : new InvalidOperationException("The terminal page is not available."));

    /// <summary>Runs a script in a page that was ready. One that the terminal is closed under is a cancellation too, whatever the browser makes of it.</summary>
    private async Task<string> ExecuteAsync(string script)
    {
        try { return await Browser.ExecuteScriptAsync(script); }
        catch (Exception exception) when (_disposal is not null && exception is not (OperationCanceledException or OutOfMemoryException)) { throw new OperationCanceledException("The terminal was closed.", exception); }
    }

    /// <summary>
    /// Verification: the alpha the page was asked for; the alpha and color ("r,g,b") the page is painted in; and the most alpha
    /// any layer over it has, the body, xterm's viewport and its screen (0 while see-through, 1 while solid).
    /// </summary>
    internal async Task<(double Wanted, double Page, string PageColor, double Layers)> ReadBackgroundAlphasAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.backgroundAlphas()"));
        var alphas = json.RootElement;
        return (alphas.GetProperty("wanted").GetDouble(), alphas.GetProperty("page").GetDouble(), alphas.GetProperty("pageColor").GetString() ?? "",
            alphas.GetProperty("layers").GetDouble());
    }

    internal async Task<(string Background, string Foreground)> ReadAppearanceAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.appearance()"));
        return (json.RootElement.GetProperty("background").GetString() ?? "", json.RootElement.GetProperty("foreground").GetString() ?? "");
    }
    /// <summary>The cursor and scrollback options the renderer is actually using, for verification.</summary>
    internal async Task<(string CursorStyle, string CursorInactiveStyle, bool CursorBlink, int Scrollback, bool CopyOnSelect)> ReadOptionsAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.options()"));
        var options = json.RootElement;
        return (options.GetProperty("cursorStyle").GetString() ?? "", options.GetProperty("cursorInactiveStyle").GetString() ?? "",
            options.GetProperty("cursorBlink").GetBoolean(), options.GetProperty("scrollback").GetInt32(), options.GetProperty("copyOnSelect").GetBoolean());
    }
    /// <summary>
    /// The cursor as the renderer draws it, for verification: whether the terminal holds focus, the cursor cell's classes, and
    /// the CSS animation left on it (none unless it blinks).
    /// </summary>
    internal async Task<(bool Focused, string Classes, string Animation, bool ReducedMotion)> ReadCursorAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.cursor()"));
        var cursor = json.RootElement;
        return (cursor.GetProperty("focused").GetBoolean(), cursor.GetProperty("classes").GetString() ?? "", cursor.GetProperty("animation").GetString() ?? "",
            cursor.GetProperty("reducedMotion").GetBoolean());
    }
    /// <summary>
    /// Verification: tells the page that Windows asks for reduced motion (true) or does not (false), or hands the answer back
    /// to Windows (null), so the reduced-motion rules can be checked on a machine whatever its own animation setting.
    /// </summary>
    internal async Task EmulateReducedMotionAsync(bool? reduce)
    {
        await WaitForPageAsync();
        var features = reduce is { } on ? JsonSerializer.Serialize(new[] { new { name = "prefers-reduced-motion", value = on ? "reduce" : "no-preference" } }) : "[]";
        await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", "{\"features\":" + features + "}");
    }
    /// <summary>Verification: renders text as if the program had printed it, for control sequences the fixture cannot send.</summary>
    internal async Task RenderAsync(string text) => await ScriptAsync("window.sic.render(" + JsonSerializer.Serialize(text) + ")");
    /// <summary>Verification: renders text as <see cref="RenderAsync"/> does, and returns once the page has read it to its end.</summary>
    internal async Task RenderToEndAsync(string text)
    {
        await RenderAsync(text);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (await ScriptAsync("window.sic.rendered()") != "true") await Task.Delay(10, timeout.Token);
    }
    /// <summary>
    /// Verification: selects the last screen line containing <paramref name="text"/> and releases the mouse over the terminal,
    /// the way a drag ends. Returns the text the page sent to be copied, empty when it sent nothing. The selection goes again unless
    /// <paramref name="keep"/> is set.
    /// </summary>
    internal async Task<string> SelectAndReleaseAsync(string text, bool keep = false) =>
        JsonSerializer.Deserialize<string>(await ScriptAsync("window.sic.selectAndRelease(" + JsonSerializer.Serialize(text) + (keep ? ", true)" : ")"))) ?? "";
    /// <summary>Verification: the terminal without a selection.</summary>
    internal async Task ClearSelectionAsync() => await ScriptAsync("window.sic.clearSelection()");
    /// <summary>Verification: whether the program has copied (OSC 52) since the last press of the left button, which is what lets the menu's Copy take it.</summary>
    internal async Task<bool> ProgramCopiedAsync() => JsonSerializer.Deserialize<bool>(await ScriptAsync("window.sic.programCopied()"));
    /// <summary>Verification: a press of the left button sent to the page's window, where its own listeners hear it and xterm's do not.</summary>
    internal async Task PressLeftAsync() => await ScriptAsync("window.dispatchEvent(new MouseEvent('mousedown', { button: 0 }))");
    internal async Task PointerAsync(string action) => await ScriptAsync("window.sic.pointer(" + JsonSerializer.Serialize(action) + ")");
    /// <summary>Verification: a wheel notch over the terminal with Ctrl held, and Shift if asked; true when the page took it (Ctrl+wheel, Ctrl+Shift+wheel).</summary>
    internal async Task<bool> WheelAsync(int deltaY, bool shift) => JsonSerializer.Deserialize<bool>(await ScriptAsync($"!(document.querySelector('.xterm-screen') ?? document.body).dispatchEvent(new WheelEvent('wheel', {{ deltaY: {deltaY}, ctrlKey: true, shiftKey: {(shift ? "true" : "false")}, bubbles: true, cancelable: true }}))"));
    /// <summary>Verification: the page forgets the user's last key or click, so a program's copy that follows is one nobody asked for.</summary>
    internal async Task ForgetGestureAsync() => await ScriptAsync("window.sic.forgetGesture()");
    /// <summary>
    /// Verification: a paste event carrying <paramref name="text"/> on xterm's textarea, as the browser fires one for a paste it
    /// makes itself. True when the page stopped it before xterm pasted the text; the host then pastes the clipboard.
    /// </summary>
    internal async Task<bool> PasteEventAsync(string text) => JsonSerializer.Deserialize<bool>(await ScriptAsync("window.sic.pasteEvent(" + JsonSerializer.Serialize(text) + ")"));
    internal async Task<double> ReadLineHeightAsync() => JsonSerializer.Deserialize<double>(await ScriptAsync("window.sic.lineHeight()"));

    /// <summary>The font the terminal draws with, whether its faces have loaded, and an M's width in it, for verification.</summary>
    internal async Task<(string Family, bool Loaded, double CellWidth)> ReadFontAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.font()"));
        var root = json.RootElement;
        return (root.GetProperty("family").GetString() ?? "", root.GetProperty("loaded").GetBoolean(), root.GetProperty("cellWidth").GetDouble());
    }
    internal async Task SendFromRendererAsync(string text) => await ScriptAsync("window.sic.input(" + JsonSerializer.Serialize(text) + ")");
    internal async Task<bool> PressKeyAsync(string key, bool ctrl = false, bool shift = false, bool alt = false, string code = "") =>
        JsonSerializer.Deserialize<bool>(await ScriptAsync("window.sic.key(" + JsonSerializer.Serialize(key) + "," + JsonSerializer.Serialize(new { ctrlKey = ctrl, shiftKey = shift, altKey = alt, code }) + ")"));
    /// <summary>The sides the page takes Alt+Arrow toward, as it last heard them, for verification.</summary>
    internal async Task<PaneNeighbors> ReadNeighborsAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.neighbors()"));
        var sides = json.RootElement;
        return new(sides.GetProperty("left").GetBoolean(), sides.GetProperty("right").GetBoolean(), sides.GetProperty("up").GetBoolean(), sides.GetProperty("down").GetBoolean());
    }
    /// <summary>Whether the window's keyboard focus is on this terminal, for verification.</summary>
    internal bool HasFocus => _webView.FocusState != FocusState.Unfocused;
    /// <summary>What has the window's focus while the terminal has the keyboard.</summary>
    internal WebView2 FocusTarget => _webView;

    // Read off the window's thread too, right before an insert is written.
    private volatile bool _covered;

    /// <summary>
    /// Another view of the pane lies over the terminal, or no longer does (<see cref="PaneViewHost"/>). The terminal stays loaded, visible and at its size, so its
    /// page draws and acknowledges on and nothing is resized; only what the user does no longer reaches it.
    /// </summary>
    public void Cover(bool covered)
    {
        if (_covered == covered) return;
        _covered = covered;
        IsHitTestVisible = AllowDrop = _webView.IsTabStop = !covered;
        if (covered) { AutomationProperties.SetAccessibilityView(_webView, AccessibilityView.Raw); OutlineDrop(false); }
        else _webView.ClearValue(AutomationProperties.AccessibilityViewProperty);
    }
    private static bool Droppable(DataPackageView data) => data.Contains(StandardDataFormats.StorageItems) || data.Contains(StandardDataFormats.Text);

    private void OnDragOver(object sender, DragEventArgs args)
    {
        if (!IsRunning || _covered || !Droppable(args.DataView)) { args.AcceptedOperation = DataPackageOperation.None; return; }
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.Caption = args.DataView.Contains(StandardDataFormats.StorageItems) ? FileDropCaption : "Paste";
        OutlineDrop(true);
    }

    private async void OnDrop(object sender, DragEventArgs args)
    {
        OutlineDrop(false);
        if (!IsRunning || _covered || !Droppable(args.DataView)) return;
        var deferral = args.GetDeferral();
        try { await OnDropAsync(args.DataView); }
        catch (Exception exception) { Failed?.Invoke(exception); }
        finally { deferral.Complete(); }
    }

    /// <summary>The Windows drop handler, also exercised with a storage item in verification.</summary>
    internal async Task OnDropAsync(DataPackageView data)
    {
        if (_covered) return;
        var asked = DropMade?.Invoke() ?? 0;
        PasteDrop(data.Contains(StandardDataFormats.StorageItems)
            ? PathPaste.Join((await data.GetStorageItemsAsync()).Select(item => item.Path))
            : PathPaste.FromText(await data.GetTextAsync()), asked);
    }

    /// <summary>Lights or clears the page's accent outline, once per change, for a drag the page itself never sees.</summary>
    private async void OutlineDrop(bool on)
    {
        if (_dropOutlined == on) return;
        _dropOutlined = on;
        // Only the outline: a page that is gone or not ready is no reason to fail the terminal.
        try { await ScriptAsync("window.sic.outlineDrop(" + (on ? "true" : "false") + ")"); }
        catch (Exception) { }
    }

    /// <summary>
    /// Hands dropped paths or text to the pane, which pastes them as it pastes the clipboard (<see cref="Dropped"/>). What was dropped can take a while to read:
    /// a terminal covered meanwhile takes it no more.
    /// </summary>
    private void PasteDrop(string dropped, long asked)
    {
        if (dropped.Length > 0 && !_covered) Dropped?.Invoke(dropped, asked);
    }

    /// <summary>Puts text in the program's prompt for the user to send: a program that does not take bracketed pastes gets it as one line, so no line break in it is an Enter.</summary>
    /// <param name="onOwnScreen">Only while the program shows a screen of its own that takes pastes, which the page looks at in the same step.</param>
    /// <returns>Whether it went in. Never under another view of the pane, where the user would not see it.</returns>
    internal async Task<bool> InsertAsync(string text, bool onOwnScreen = false) => !_covered && await ScriptAsync("window.sic.insert(" + JsonSerializer.Serialize(ClipboardText.ForPaste(text)) + (onOwnScreen ? ", true)" : ")")) == "true";

    /// <summary>
    /// Puts text in the program's prompt for the user to send, its lines and tabs as they are, or not at all: with a line break or a tab in it a program
    /// that takes no bracketed pastes is given nothing, where <see cref="InsertAsync"/> makes one line of it. The page judges that once it has drawn all
    /// the output it was sent before, and only once <paramref name="allowed"/> has answered. Never tried again. Once this has said that nothing was
    /// written, nothing is. Nothing goes to a terminal under another view of its pane, where the user would not see it.
    /// </summary>
    /// <param name="allowed">Asked on the window's thread once no other write can come before this one (<see cref="ConPtySession.WriteInputClaimedAsync"/>). It may take its time.</param>
    /// <param name="still">Asked there once the page has judged, for what may have changed since <paramref name="allowed"/>.</param>
    /// <param name="current">
    /// Asked last of all, right before the first byte, on no thread in particular: whether the pane is in the run and the conversation still that
    /// <paramref name="allowed"/> was asked of. It reads only what any thread may, and must not wait.
    /// </param>
    /// <param name="patience">How long the page may take. Text it hands back after that is dropped.</param>
    /// <param name="onOwnScreen">Only while the program shows a screen of its own that takes pastes.</param>
    /// <param name="onlyPaste">Only as a bracketed paste, one line too.</param>
    internal async Task<ExactInsert> InsertExactAsync(string text, Func<Task<bool>> allowed, Func<bool> still, Func<bool> current, TimeSpan patience, bool onOwnScreen = false, bool onlyPaste = false)
    {
        if (!TakesInsert || _run is not { } run) return ExactInsert.NotWritten;
        var claim = new WriteClaim();
        var write = WriteInsertAsync(run, claim, allowed, still, current, () => JudgeAsync(text, patience, onOwnScreen, onlyPaste, probe: false));
        // It waits for the writes before it, for what allowed looks at and for the page; given up in time, it is never written.
        if (await Task.WhenAny(write, Task.Delay(InsertWriteBudget + patience)) == write) return await write;
        if (claim.GiveUp()) return ExactInsert.NotWritten;
        return await Task.WhenAny(write, Task.Delay(InsertWriteBudget)) == write ? await write : ExactInsert.Unconfirmed;
    }

    /// <summary>Whether <see cref="InsertExactAsync"/> would put the text in, as far as the page can tell: <see cref="ExactInsert.Ready"/> when it would. Nothing goes in.</summary>
    internal async Task<ExactInsert> ProbeInsertAsync(string text, TimeSpan patience, bool onOwnScreen = false, bool onlyPaste = false) =>
        (await JudgeAsync(text, patience, onOwnScreen, onlyPaste, probe: true)).Outcome;

    private bool TakesInsert => !_covered && Ready.IsCompletedSuccessfully && _disposal is null && IsRunning && _webView.CoreWebView2 is not null;

    /// <summary>How long an insert may wait to be written, besides the page's part, and then how long its write may take.</summary>
    private static readonly TimeSpan InsertWriteBudget = TimeSpan.FromSeconds(5);

    // The inserts the page is judging, by their id. On the window's thread alone.
    private readonly Dictionary<string, PendingInsert> _inserts = [];

    private sealed class PendingInsert
    {
        internal TaskCompletionSource<ExactInsert> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>The text as the page hands it back.</summary>
        internal string? Data { get; set; }
    }

    /// <summary>
    /// Has the page judge an insert by all the output it has been given, and make it the paste the program takes now. With the answer comes the count of
    /// mode changes in that output (<see cref="OutputWatch.PasteModeChanges"/>): once more have been read, the answer is of a program that may have moved on.
    /// </summary>
    private async Task<(ExactInsert Outcome, string? Data, long PasteModeChanges)> JudgeAsync(string text, TimeSpan patience, bool onOwnScreen, bool onlyPaste, bool probe)
    {
        if (!TakesInsert) return (ExactInsert.NotWritten, null, 0);
        var id = Guid.NewGuid().ToString("N");
        var insert = _inserts[id] = new();
        var given = _pasteModeChangesGiven;
        try
        {
            // The way the output goes, and so behind it: a script could overtake what was posted before.
            _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "insert", id, text = ClipboardText.ForPaste(text), onOwnScreen, onlyPaste, probe }));
            var outcome = await Task.WhenAny(insert.Done.Task, Task.Delay(patience)) == insert.Done.Task ? await insert.Done.Task : ExactInsert.NotWritten;
            return (outcome, outcome == ExactInsert.Inserted ? insert.Data : null, given);
        }
        finally { _inserts.Remove(id); }
    }

    /// <summary>
    /// Writes an insert. All that speaks against it is asked with the session's input gate held, the slow part first and the page after it, so the paste is
    /// never one made for a program as it was before the wait. What has been read of the program since stops it too, ahead of the page and of the window's
    /// thread, which may both be behind: a change of its modes, or its report that it waits for the user. So does another run or conversation in the pane,
    /// or another view over the terminal.
    /// It is in the pane's count of input before the gate opens for the next write: the Enter of a message that waits there finds the prompt touched,
    /// however busy the window's thread is. The rest of what input brings follows on that thread. One that is refused or given up is no input at all.
    /// </summary>
    private async Task<ExactInsert> WriteInsertAsync(ConPtyBackend run, WriteClaim claim, Func<Task<bool>> allowed, Func<bool> still, Func<bool> current, Func<Task<(ExactInsert Outcome, string? Data, long PasteModeChanges)>> judge)
    {
        var why = ExactInsert.NotWritten;
        var given = 0L;
        TerminalInput input = default;
        var count = InputCount;
        var outcome = await run.WriteClaimedAsync(claim,
            () => DispatchAsync(async () =>
            {
                if (await allowed()) return true;
                why = ExactInsert.Refused;
                return false;
            }),
            () => DispatchAsync<string>(async () =>
            {
                (why, var data, given) = await judge();
                if (data is null) return null;
                if (!still()) { why = ExactInsert.Refused; return null; }
                why = ExactInsert.Changed;
                input = new(data, FromUser: true, Source: InputSource.Insert);
                return data;
            }),
            () =>
            {
                var standing = run.Watch?.Standing(given, () => !_covered && current()) ?? PasteStanding.Changed;
                if (standing == PasteStanding.Waits) why = ExactInsert.Waits;
                return standing == PasteStanding.Stands;
            },
            () => count?.Record(input));
        if (outcome == GuardedWrite.RejectedBeforeWrite) return why;
        Input?.Invoke(input with { Counted = count is not null });
        return outcome == GuardedWrite.Written ? ExactInsert.Inserted : ExactInsert.Unconfirmed;
    }

    /// <summary>
    /// Types text as a paste. Every paste reaches the page through here, so the filter is applied here whoever calls: control
    /// characters out but the tab, each line break one Enter (<see cref="ClipboardText.ForPaste"/>), as Windows Terminal pastes.
    /// </summary>
    /// <remarks>Nothing under another view of the pane: one asked for as it was covered is no longer for what the user sees.</remarks>
    internal async Task PasteAsync(string text, bool dropped = false)
    {
        if (!_covered) await ScriptAsync("window.sic.paste(" + JsonSerializer.Serialize(ClipboardText.ForPaste(text)) + (dropped ? ", true)" : ")"));
    }
    /// <summary>
    /// Verification: drops text through the page's own drag listeners, the way a drop from another app arrives. Reports whether
    /// the page took it, whether the outline showed while the drag was over the terminal and in which color, and whether it cleared.
    /// </summary>
    internal async Task<(bool Accepted, bool Outlined, string Outline, bool Cleared)> DropTextAsync(string text)
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.drop(" + JsonSerializer.Serialize(text) + ")"));
        var result = json.RootElement;
        return (result.GetProperty("accepted").GetBoolean(), result.GetProperty("outlined").GetBoolean(),
            result.GetProperty("outline").GetString() ?? "", result.GetProperty("cleared").GetBoolean());
    }
    /// <summary>The user's own selection, never the one find holds on its match, and whether the program has copied (OSC 52) since the last press of the left button.</summary>
    internal async Task<(string Selection, bool ProgramCopied)> ReadPickedAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.picked()"));
        return (json.RootElement.GetProperty("selection").GetString() ?? "", json.RootElement.GetProperty("programCopied").GetBoolean());
    }
    /// <summary>The selection a right-click found that was too long to come with its request (<see cref="TerminalContextMenuRequest.Snapshot"/>), which the page then lets go.</summary>
    internal async Task<string> TakeSnapshotAsync(int snapshot) => JsonSerializer.Deserialize<string?>(await ScriptAsync("window.sic.menuSelection(" + snapshot + ")"))
        ?? throw new InvalidOperationException("The selection is no longer there.");
    internal async Task ClearAsync() => await ScriptAsync("window.sic.clear()");
    internal async Task<bool> FindAsync(string text, bool backward = false, bool incremental = false) =>
        (await ScriptAsync("window.sic.find(" + JsonSerializer.Serialize(text) + "," + JsonSerializer.Serialize(new { backward, incremental }) + ")")) == "true";
    internal async Task ClearFindAsync() => await ScriptAsync("window.sic.clearFind()");
    internal async Task<string> ReadScreenAsync() => JsonSerializer.Deserialize<string>(await ScriptAsync("window.sic.screenText()")) ?? "";
    /// <summary>The column <paramref name="text"/> starts at on the last line that holds it, -1 when none does, for verification.</summary>
    internal async Task<int> ColumnOfAsync(string text) => JsonSerializer.Deserialize<int>(await ScriptAsync("window.sic.columnOf(" + JsonSerializer.Serialize(text) + ")"));
    /// <summary>The screen row of the last line that holds <paramref name="text"/> (negative in the scrollback, -1000 when none does), for verification.</summary>
    internal async Task<int> RowOfAsync(string text) => JsonSerializer.Deserialize<int>(await ScriptAsync("window.sic.rowOf(" + JsonSerializer.Serialize(text) + ")"));
    /// <summary>The renderer's windowsPty option as set, for verification.</summary>
    internal async Task<(string? Backend, int? BuildNumber)> ReadWindowsPtyAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.windowsPty()"));
        var pty = json.RootElement;
        return (pty.TryGetProperty("backend", out var backend) ? backend.GetString() : null,
            pty.TryGetProperty("buildNumber", out var build) ? build.GetInt32() : null);
    }
    /// <summary>Verification: runs a script in the page once it is ready and returns its value as JSON (the hidden-page measurement's probe).</summary>
    internal Task<string> EvaluateForCheckAsync(string script) => ScriptAsync(script);
    internal async Task<(int Columns, int Rows)> GetDimensionsAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.dimensions()"));
        return (json.RootElement.GetProperty("columns").GetInt32(), json.RootElement.GetProperty("rows").GetInt32());
    }
    /// <summary>Verification: the top row in view, the scrollback's bottom top row, the rows shown, and the row the selection starts on (-1 with none).</summary>
    internal async Task<(int Top, int Base, int Rows, int SelectionRow)> ReadViewportAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.viewport()"));
        var root = json.RootElement;
        return (root.GetProperty("top").GetInt32(), root.GetProperty("base").GetInt32(), root.GetProperty("rows").GetInt32(), root.GetProperty("selectionRow").GetInt32());
    }
    internal async Task FocusInputAsync()
    {
        _webView.Focus(FocusState.Programmatic);
        await ScriptAsync("window.sic.focus()");
    }
    internal async Task CaptureAsync(string path)
    {
        await using var stream = File.Create(path);
        using var randomAccess = stream.AsRandomAccessStream();
        await _webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, randomAccess);
    }
    /// <summary>
    /// Writes straight to the pseudoconsole, for exit commands that must reach the agent even when the renderer has no focus. False
    /// when nothing was written, the session having stopped or never started.
    /// </summary>
    internal Task<bool> WriteAsync(string text) => _run?.WriteAsync(text) ?? Task.FromResult(false);

    /// <summary>
    /// Writes straight to the pseudoconsole only if <paramref name="guard"/> still holds once the write owns the session's input
    /// gate (<see cref="ConPtySession.WriteInputGuardedAsync"/>): checked against the user's keys and every other
    /// write at the moment the bytes are committed. Refused before a byte when the session has stopped or never started.
    /// </summary>
    internal Task<GuardedWrite> WriteGuardedAsync(string text, Func<bool> guard) => _run?.WriteGuardedAsync(text, guard) ?? Task.FromResult(GuardedWrite.RejectedBeforeWrite);

    /// <summary>True when the process ended within the budget.</summary>
    internal async Task<bool> WaitForExitAsync(TimeSpan budget)
    {
        if (_run is not { } run) return true;
        try { await run.Completion.WaitAsync(budget); return true; }
        catch (TimeoutException) { return false; }
    }
    /// <summary>SicTerm itself ended the process, or is about to: how it exits says nothing of the program.</summary>
    internal bool StopAsked { get; private set; }

    internal async Task StopAsync()
    {
        StopAsked = true;
        if (_run is { } run) await run.StopAsync();
    }
    /// <summary>Once, however many callers ask: a tab closing while the app quits disposes its panes from both paths.</summary>
    public ValueTask DisposeAsync() => new(_disposal ??= DisposeOnceAsync());

    private async Task DisposeOnceAsync()
    {
        // Whatever the page wait is doing (before the view joined the window or while its page loads), it ends as a
        // cancellation; a page failure after the close is not reported for a terminal nobody holds any more.
        _loaded.TrySetCanceled();
        _ready.TrySetCanceled();
        await StopAsync();
        _disposed = true;
        _webView.Close();
    }
}
