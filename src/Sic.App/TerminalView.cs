using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using Sic.Core.Appearance;
using Sic.Core.State;
using Sic.Core.Terminals;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Sic.App;

/// <summary>A right-click: whether there is a terminal selection, whether the program has mouse reporting on, and whether it copied (OSC 52) since the last click.</summary>
internal sealed record TerminalContextMenuRequest(double X, double Y, bool HasSelection, bool MouseReporting = false, bool ProgramCopied = false);

/// <summary>One xterm.js renderer in a WebView2 bound to one ConPTY session. The host draws every piece of chrome; the page draws only cells.</summary>
internal sealed class TerminalView : Grid, IAsyncDisposable
{
    private const string Host = "appassets.sic.local";
    private const string PageBase = "https://appassets.sic.local/terminal.html";
    private static readonly TerminalPalette Palette = ThemeCatalog.Terminal;
    /// <summary>The page's colors (<see cref="RendererTheme"/>), made once: the palette never changes.</summary>
    private static readonly object PageTheme = RendererTheme(Palette);
    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly WebView2 _webView = new() { Opacity = 0 };
    private string? _page;
    private readonly string _browserDirectory;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Set when the view first joins the window, cancelled if it is disposed before then; see WaitForPageAsync.
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ConPtySession? _session;
    private Task? _initialization;
    private Task? _outputPump;
    private int _columns = 120, _rows = 30;
    private bool _disposed;
    private Task? _disposal;
    // Set while the console host starts off the UI thread (StartAsync), when there is no session yet to say the pane is taken.
    private bool _starting;
    private PaneNeighbors _neighbors;
    private bool _dropOutlined;
    // Settings → Pet images: whether kitty graphics leave the output for the page (docs/decisions/pet-images.md). Read by the
    // output pump on its own thread, set on the UI thread.
    private volatile bool _petImages = true;
    private readonly KittyImagePoster _images = new();

    internal Task Ready => _ready.Task;
    /// <summary>How long the terminal page may take to load once the view is in the window. Verification shortens it.</summary>
    internal static TimeSpan LoadBudget { get; set; } = TimeSpan.FromSeconds(25);
    internal bool IsRunning => _session is { Completion.IsCompleted: false };
    /// <summary>The process the terminal runs and when it started; null until it has started.</summary>
    internal int? ProcessId => _session?.ProcessId;
    internal DateTimeOffset? ProcessStartedAt { get; private set; }
    internal event Action<Exception>? Failed;
    internal event Action<int>? Exited;
    /// <summary>The terminal showed output, the latest that long ago: the page posts at most one report a burst, at its start and once at its end.</summary>
    internal event Action<TimeSpan>? Activity;
    // The bell, the title and the program's own reports are read from the output here, as it leaves the pseudoconsole
    // (TerminalOscScanner), not by the page: a hidden tab's page runs late, and a program asking whether the terminal reads
    // OSC 7501 waits for the answer. Raised on the UI thread, once each, after the output that carried them is handed over.
    internal event Action? Bell;
    internal event Action<string>? TitleChanged;
    /// <summary>The program reported its state over OSC 7501 (docs/decisions/program-status.md): the report's body as sent, for <see cref="Sic.Core.Agents.ProgramStatus.Parse"/>.</summary>
    internal event Action<string>? StatusReported;
    /// <summary>What the terminal sends the process: keystrokes and pastes, xterm's own answers to the process's queries, and the host's answer to an OSC 7501 query.</summary>
    internal event Action<string>? Input;
    internal event Action<TerminalContextMenuRequest>? ContextMenuRequested;
    internal event Action<string, string?>? Shortcut;
    /// <summary>
    /// The program put text on the clipboard (OSC 52), this long after the user's last key, click or drag in the terminal (null
    /// when there was none); the page takes writes only, never a read.
    /// </summary>
    internal event Action<string, TimeSpan?>? ProgramCopied;
    /// <summary>
    /// Files, folders or text dropped on the terminal, as the text to paste: the paths quoted for PowerShell, or the text. The
    /// pane pastes it as it pastes the clipboard.
    /// </summary>
    internal event Action<string>? Dropped;
    /// <summary>The program asked to put this many characters on the clipboard, more than one message carries; nothing was copied.</summary>
    internal event Action<int>? ProgramCopyRefused;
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
    /// Settings → Pet images as the view starts; a change later comes with the appearance (<see cref="ApplyAppearanceAsync"/>).
    /// Off, the output reaches the page untouched, as before images were drawn, and the page draws none.
    /// </summary>
    internal bool PetImages { get => _petImages; init => _petImages = value; }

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
    /// so the first paint has it. A change later comes with the appearance (<see cref="ApplyAppearanceAsync"/>).
    /// </summary>
    internal int BackgroundOpacity
    {
        get => _backgroundOpacity;
        init { _backgroundOpacity = TerminalOpacity.Clamp(value); PaintBacking(); }
    }

    /// <summary>The page's address, with the colors, the font, the size and the opacity it opens with; what every navigation and message is checked against.</summary>
    private string Page => _page ??= PageBase + "?bg=" + Palette.Background.ToLowerInvariant() + "&fg=" + Palette.Foreground.ToLowerInvariant()
        + "&font=" + Uri.EscapeDataString(FontFamily) + "&size=" + FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "&opacity=" + TerminalOpacity.Alpha(_backgroundOpacity).ToString(System.Globalization.CultureInfo.InvariantCulture);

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
    /// Settings → Terminal opacity changed while the view is open. WinUI reads the backing brush as the browser's visual is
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
        var index = Children.IndexOf(_webView);
        Children.RemoveAt(index);
        Children.Insert(index, _webView);
    }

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
            : (Css(ThemeCatalog.TerminalAccent), Css(Palette.Selection));
    }

    /// <summary>Settings → Highlight color changed, or the theme whose accent it is: find's two colors alone, to a page that is up.</summary>
    internal async Task ApplyFindColorAsync()
    {
        if (!Ready.IsCompletedSuccessfully || _webView.CoreWebView2 is null) return;
        var (active, others) = FindColors();
        await _webView.CoreWebView2.ExecuteScriptAsync("window.sic.setAppearance(" + JsonSerializer.Serialize(new { searchMatch = others, searchActive = active }) + ")");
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

    /// <summary>The terminal's colors are <see cref="ThemeCatalog.Terminal"/> whatever the app theme; see that property for why.</summary>
    internal TerminalView(string browserDirectory)
    {
        _browserDirectory = browserDirectory;
        // The page paints the terminal's background itself, at Settings → Terminal opacity; the browser's own default is clear
        // so nothing solid lies under a see-through page, and the backing under it is the view's (BackingKeys).
        foreach (var key in BackingKeys) _webView.Resources[key] = _backing;
        Background = new SolidColorBrush(Theme.Parse(Palette.Background));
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
            catch (Exception exception) { _ready.TrySetException(exception); Failed?.Invoke(exception); }
        };
    }

    /// <summary>
    /// One browser environment per browser folder, shared by every terminal and made once: each view used to make its own,
    /// which found the runtime and opened the user data folder again for every pane. The first use also brings up the shared
    /// browser process, so <see cref="WarmUp"/> asks for it at launch, off the critical path, before any terminal needs it.
    /// Used on the UI thread only. A creation that fails is forgotten, so the next terminal tries again rather than failing on the same error.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<CoreWebView2Environment>> Environments = new(StringComparer.OrdinalIgnoreCase);

    internal static Task<CoreWebView2Environment> EnvironmentAsync(string browserDirectory) => Environments.GetOrAdd(browserDirectory, CreateEnvironmentAsync);

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync(string browserDirectory)
    {
        try { return await CoreWebView2Environment.CreateWithOptionsAsync(null, browserDirectory, null); }
        catch { Environments.TryRemove(browserDirectory, out _); throw; }
    }

    /// <summary>Starts the browser environment ahead of the first terminal; nothing waits for it, and a failure is the first terminal's to report.</summary>
    internal static void WarmUp(string browserDirectory)
    {
        _ = EnvironmentAsync(browserDirectory).ContinueWith(task => Diagnostics.Log("browser warm-up: " + task.Exception?.GetBaseException().Message),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private async Task InitializeAsync()
    {
        var environment = await EnvironmentAsync(_browserDirectory);
        await _webView.EnsureCoreWebView2Async(environment);
        var core = _webView.CoreWebView2;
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
            var exception = new InvalidOperationException("The terminal page failed to load: " + args.WebErrorStatus);
            _ready.TrySetException(exception);
            Failed?.Invoke(exception);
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
            if (json.Length > 1_048_576) return;
            using var document = JsonDocument.Parse(json);
            var message = document.RootElement;
            var type = message.GetProperty("type").GetString();
            switch (type)
            {
                case "ready":
                    _columns = message.GetProperty("columns").GetInt32();
                    _rows = message.GetProperty("rows").GetInt32();
                    _pageHidden = message.TryGetProperty("hidden", out var readyHidden) && readyHidden.ValueKind == JsonValueKind.True;
                    ResetOutputCredits();
                    // A terminal started before its page (StartAsync's headless start) hands its output over now.
                    if (_session is { } started && _headless is { } held) AttachHeadless(started, held);
                    _webView.Opacity = 1;
                    _ready.TrySetResult();
                    SendNeighbors();
                    break;
                case "renderer-error":
                    var rendererError = new InvalidOperationException("Terminal renderer: " + message.GetProperty("message").GetString());
                    _ready.TrySetException(rendererError);
                    Failed?.Invoke(rendererError);
                    break;
                case "input" when IsRunning:
                    var input = message.GetProperty("data").GetString() ?? "";
                    Input?.Invoke(input);
                    await _session!.WriteInputAsync(input);
                    break;
                case "output-ack":
                    OutputAcknowledged();
                    break;
                case "visibility":
                    _pageHidden = message.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True;
                    // Shown again: whatever it had not acknowledged while hidden no longer holds its output back.
                    if (!_pageHidden) ResetOutputCredits();
                    break;
                case "resize":
                    _columns = message.GetProperty("columns").GetInt32();
                    _rows = message.GetProperty("rows").GetInt32();
                    if (IsRunning && _columns > 0 && _rows > 0) ResizePty(_session!, _columns, _rows);
                    _measured?.TrySetResult();
                    break;
                case "link":
                    // Web addresses only, and none longer than the page sends (terminal.ts, MAX_LINK).
                    if (message.GetProperty("uri").GetString() is { Length: <= 2048 } address && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    break;
                case "activity":
                    Activity?.Invoke(TimeSpan.FromMilliseconds(message.TryGetProperty("age", out var age) && age.TryGetDouble(out var ago) ? Math.Max(0, ago) : 0));
                    break;
                case "contextmenu":
                    ContextMenuRequested?.Invoke(new TerminalContextMenuRequest(message.GetProperty("x").GetDouble(), message.GetProperty("y").GetDouble(),
                        message.TryGetProperty("hasSelection", out var selected) && selected.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("mouseReporting", out var reporting) && reporting.ValueKind == JsonValueKind.True,
                        message.TryGetProperty("programCopied", out var programCopied) && programCopied.ValueKind == JsonValueKind.True));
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
                case "kitty-miss" when _petImages:
                    // The page was sent a frame by reference and no longer holds it: the image goes again in full, if still remembered.
                    if (message.TryGetProperty("key", out var key) && key.TryGetInt64(out var missing) && _images.Resend(missing) is { } resent)
                        _webView.CoreWebView2.PostWebMessageAsJson(resent);
                    break;
                case "drop" when IsRunning:
                    // Files and folders from Explorer arrive as File objects whose full paths only the host can read; text arrives as text.
                    PasteDrop(args.AdditionalObjects is { Count: > 0 } files
                        ? PathPaste.Join(files.OfType<CoreWebView2File>().Select(file => file.Path))
                        : PathPaste.FromText(message.TryGetProperty("text", out var droppedText) ? droppedText.GetString() ?? "" : ""));
                    break;
            }
        }
        catch (ObjectDisposedException) when (!IsRunning) { }
        catch (Exception exception) { Failed?.Invoke(exception); }
    }

    /// <summary>
    /// Tells the page a zoom's motion, a pane divider's drag or the window's sizing by an edge has begun or ended (PaneCanvas,
    /// MainWindow.SizeMove): it refits only at the end, so the agent repaints once and not mid-motion. A page not ready yet fits
    /// when it is.
    /// </summary>
    internal void HoldFit(bool held)
    {
        if (!Ready.IsCompletedSuccessfully || _disposal is not null) return;
        try { _webView.CoreWebView2.PostWebMessageAsJson(held ? """{"type":"zooming","on":true}""" : """{"type":"zooming","on":false}"""); }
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
        try { _webView.CoreWebView2.PostWebMessageAsJson(message); }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or ObjectDisposedException) { }
    }

    /// <summary>
    /// Waits for the terminal page, counting only the time since the view joined the window. A TabView holds only the
    /// selected tab's content, so a view made for a pane in another tab is not loaded and its page cannot start; the budget
    /// used to run from the moment the view was made, and a start whose tab was not showing then failed with "The operation
    /// has timed out." unless the tab was shown in time. It now waits for the tab, without a limit. Disposing the view ends
    /// the wait with a cancellation, whichever part of it is under way.
    /// </summary>
    private async Task WaitForPageAsync()
    {
        await _loaded.Task;
        try { await Ready.WaitAsync(LoadBudget); }
        catch (TimeoutException) { throw new TimeoutException("The terminal page did not load within " + StartConflict.Elapsed(LoadBudget) + "."); }
    }

    /// <summary>
    /// Starts <paramref name="request"/> once the page is ready. <paramref name="mayStart"/> is asked again at that moment,
    /// since the wait can be long: a close decided meanwhile (a tab, a pane, a Quit) has already asked the running agents to
    /// exit, and one started after that would be stopped by the teardown without being asked.
    /// </summary>
    internal async Task StartAsync(TerminalLaunchRequest request, Func<bool>? mayStart = null, (int Columns, int Rows)? headless = null)
    {
        if (headless is { } grid && !Ready.IsCompleted) { await StartHeadlessAsync(request, mayStart, grid); return; }
        // A page ready before its start was asked for was made elsewhere (TerminalViewPool's spare) and measured that place.
        var prewarmed = Ready.IsCompletedSuccessfully;
        await WaitForPageAsync();
        if (prewarmed) await RemeasureAsync();
        // The page can report ready and the view be closed before this continuation runs; nothing may start in a closed view.
        if (_disposal is not null || mayStart?.Invoke() == false) throw new OperationCanceledException("The terminal was closed before it started.");
        if (IsRunning || _starting) throw new InvalidOperationException("This pane already owns a running terminal.");
        // Off the UI thread (December 13, 2026): the pipes, the console host and the process take tens of milliseconds, more
        // under an antivirus, which held every frame of the window while a Resume all started its panes. The terminal inherits
        // SicTerm's variables, brought in line first with any an installer changed (read once for a burst of starts).
        _starting = true;
        var (columns, rows) = (_columns, _rows);
        ConPtySession session;
        try { session = await Task.Run(() => { EnvironmentRefresh.ApplyIfStale(); return ConPtySession.Start(request with { Columns = columns, Rows = rows }); }); }
        finally { _starting = false; }
        // A close decided while it started ends it here, as one decided before would have kept it from starting.
        if (_disposal is not null || mayStart?.Invoke() == false || _webView.CoreWebView2 is null)
        {
            await session.DisposeAsync();
            throw new OperationCanceledException("The terminal was closed while it started.");
        }
        _session = session;
        // The page can have changed size while the console host started: the pseudoconsole takes the page's size now, never the
        // one it was started with.
        _ptySize = (columns, rows);
        if ((_columns, _rows) != (columns, rows) && _columns > 0 && _rows > 0) ResizePty(session, _columns, _rows);
        ProcessStartedAt = DateTimeOffset.UtcNow;
        SendPty(_session.Host);
        // The settings follow the start (SessionPane); this one must be in place before the first output, or with pet images
        // off the page would paint over a pet's placeholder cells until they came.
        _webView.CoreWebView2.PostWebMessageAsJson(_petImages ? """{"type":"pet-images","on":true}""" : """{"type":"pet-images","on":false}""");
        _outputPump = PumpOutputAsync(_session);
        await FocusInputAsync();
    }

    /// <summary>
    /// Starts <paramref name="request"/> now, at <paramref name="grid"/>, without waiting for the page (December 13, 2026): a pane
    /// in a tab that is not showing has no page until the tab is shown (TabView holds the selected tab's content alone), and
    /// Resume all used to show every tab in turn to start its panes. The output pump runs at once, so the program's questions
    /// (OSC 7501) are answered and its title, bell and status reach the tab, while its output is kept for the page
    /// (<see cref="HeadlessOutputBuffer"/>). When the page reports ready it is told the console host, given the output, and
    /// the pseudoconsole is resized once to the page's own measure, never to anything older (<see cref="AttachHeadless"/>).
    /// </summary>
    private async Task StartHeadlessAsync(TerminalLaunchRequest request, Func<bool>? mayStart, (int Columns, int Rows) grid)
    {
        if (_disposal is not null || mayStart?.Invoke() == false) throw new OperationCanceledException("The terminal was closed before it started.");
        if (IsRunning || _starting) throw new InvalidOperationException("This pane already owns a running terminal.");
        _starting = true;
        ConPtySession session;
        try { session = await Task.Run(() => { EnvironmentRefresh.ApplyIfStale(); return ConPtySession.Start(request with { Columns = grid.Columns, Rows = grid.Rows }); }); }
        finally { _starting = false; }
        if (_disposal is not null || mayStart?.Invoke() == false)
        {
            await session.DisposeAsync();
            throw new OperationCanceledException("The terminal was closed while it started.");
        }
        _session = session;
        _ptySize = grid;
        ProcessStartedAt = DateTimeOffset.UtcNow;
        // The page may have loaded while the console host started (its tab shown meanwhile): it takes the output as a page would.
        if (Ready.IsCompletedSuccessfully && _webView.CoreWebView2 is not null) AttachHeadless(session, null);
        else _headless = new HeadlessOutputBuffer();
        _outputPump = PumpOutputAsync(session);
    }

    /// <summary>
    /// The page of a terminal started headless is ready: the console host goes to it before any output, then the output kept
    /// meanwhile, then the pseudoconsole takes the page's grid if it was started at another. On the UI thread, as the pump's
    /// hand-overs are, so nothing kept arrives after newer output.
    /// </summary>
    private void AttachHeadless(ConPtySession session, HeadlessOutputBuffer? held)
    {
        var core = _webView.CoreWebView2;
        SendPty(session.Host);
        core.PostWebMessageAsJson(_petImages ? """{"type":"pet-images","on":true}""" : """{"type":"pet-images","on":false}""");
        if (held is not null)
        {
            var (chunks, dropped) = held.Drain();
            foreach (var chunk in chunks) core.PostWebMessageAsJson(chunk);
            if (dropped > 0) Diagnostics.Log($"terminal: {dropped} characters of output kept before the page loaded were let go (process {session.ProcessId})");
            HeadlessFlushed = chunks.Count;
        }
        _headless = null;
        if (!session.Completion.IsCompleted && _columns > 0 && _rows > 0 && (_columns, _rows) != _ptySize) ResizePty(session, _columns, _rows);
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
            _webView.CoreWebView2.PostWebMessageAsJson("""{"type":"measure"}""");
            if (await Task.WhenAny(measured.Task, Task.Delay(TimeSpan.FromSeconds(1))) != measured.Task) Diagnostics.Log("terminal: a spare's page did not measure its pane; it starts at " + _columns + "x" + _rows);
        }
        finally { _measured = null; }
    }

    private void ResizePty(ConPtySession session, int columns, int rows)
    {
        session.Resize(columns, rows);
        _ptySize = (columns, rows);
    }

    // Output kept for a page not loaded yet (StartHeadlessAsync); null once the page has it, and for a terminal started with its page.
    private volatile HeadlessOutputBuffer? _headless;
    private (int Columns, int Rows) _ptySize;

    /// <summary>Whether the terminal runs without its page yet: started headless, its tab not shown since.</summary>
    internal bool Headless => _headless is not null;
    /// <summary>Verification: characters of output kept for the page while it has not loaded.</summary>
    internal long HeadlessHeld => _headless?.Length ?? 0;
    /// <summary>The grid the pseudoconsole was last given, and the page's own; for verification.</summary>
    internal (int Columns, int Rows) PtySize => _ptySize;
    internal (int Columns, int Rows) Grid => (_columns, _rows);
    /// <summary>Verification: how many kept messages the page was given when it loaded.</summary>
    internal int HeadlessFlushed { get; private set; }

    /// <summary>The console host the terminal's pseudoconsole runs in (<see cref="ConsoleHost"/>), null before it starts.</summary>
    internal string? PseudoconsoleHost => _session?.Host;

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
    }

    /// <summary>
    /// The most output one hand-over to the page carries. An agent redrawing its whole screen writes hundreds of kilobytes a
    /// second; each hand-over is a trip through the UI thread and the browser's message channel, so what arrives while the
    /// page takes one goes in the next as a single message, up to this much, rather than a message per pipe read.
    /// </summary>
    private const int OutputBatchLimit = 128 * 1024;

    private async Task PumpOutputAsync(ConPtySession session)
    {
        // Kitty graphics (Hermes's pet) leave the stream here while Settings → Pet images is on, since xterm swallows APC
        // unread; see docs/decisions/pet-images.md. Off, there is no splitter and the output goes through untouched.
        KittyGraphicsSplitter? graphics = null;
        var commands = new List<KittyGraphicsCommand>();
        // One hand-over's messages: the text in as few output messages as the images in it allow, in the order they came.
        var messages = new List<string>();
        var text = new ArrayBufferWriter<byte>(16384);
        void FlushText()
        {
            if (text.WrittenCount == 0) return;
            messages.Add(OutputMessage(text.WrittenMemory));
            text.ResetWrittenCount();
        }
        // The bell, titles and OSC 7501 (see Bell above), read without changing the stream; the page no longer reports them.
        var scanner = new TerminalOscScanner();
        var found = new List<TerminalOscEvent>();
        var droppedLogged = false;
        try
        {
            var output = session.Output;
            while (await output.WaitToReadAsync().ConfigureAwait(false))
            {
                var taken = 0;
                while (taken < OutputBatchLimit && output.TryRead(out var chunk))
                {
                    taken += chunk.Length;
                    scanner.Scan(chunk, found);
                    var bytes = chunk;
                    if (_petImages) graphics ??= new KittyGraphicsSplitter();
                    if (graphics is not null)
                    {
                        bytes = graphics.Split(chunk, commands);
                        foreach (var command in commands)
                            if (_petImages && _images.ToPageMessage(command) is { } image) { FlushText(); messages.Add(image); }
                        commands.Clear();
                        // Turned off: once no command is part-read, the output goes on without the splitter.
                        if (!_petImages && graphics.Idle) graphics = null;
                    }
                    if (bytes.Length > 0) text.Write(bytes);
                }
                FlushText();
                // A program asking whether the terminal reads OSC 7501 (Claude Code, Antigravity) reports only once answered: the
                // same body back, written here at once rather than by a page that may be hidden and throttled.
                var asked = false;
                foreach (var item in found)
                    if (item.Kind == TerminalOscEventKind.ProgramStatusQuery)
                    {
                        // A program that asked and ended at once has no input left to answer into.
                        try { await session.WriteInputAsync(TerminalOscScanner.ProgramStatusQueryResponse).ConfigureAwait(false); asked = true; }
                        catch (Exception exception) when (exception is ObjectDisposedException or IOException) { }
                    }
                var events = found.Count == 0 ? Array.Empty<TerminalOscEvent>() : found.Where(item => item.Kind != TerminalOscEventKind.ProgramStatusQuery).ToArray();
                found.Clear();
                if (messages.Count == 0 && events.Length == 0 && !asked) continue;
                var batch = messages.ToArray();
                messages.Clear();
                // A shown page is kept at most OutputCredits messages ahead of xterm's parsing; a hidden one is never waited for.
                var outputs = batch.Count(message => message.StartsWith(OutputPrefix, StringComparison.Ordinal));
                if (outputs > 0) await TakeOutputCreditsAsync(outputs).ConfigureAwait(false);
                // The control gives up its CoreWebView2 when it is closed, or unloaded from the tree, while output is still coming (seen
                // October 7, 2026, as a null reference from here); output with nowhere to go is dropped rather than failing the pane,
                // and the first such drop of a view not being closed is logged, since a tab's output would be lost rather than late.
                await DispatchAsync(() =>
                {
                    if (_headless is { } held)
                    {
                        foreach (var message in batch) held.Add(message);
                        // The page reports output as activity once it writes it (terminal.ts, noteActivity); with no page yet the
                        // host does, so a tab not shown still says its agent works.
                        if (outputs > 0 && !_disposed) Activity?.Invoke(TimeSpan.Zero);
                    }
                    else if (_webView.CoreWebView2 is { } core) foreach (var message in batch) core.PostWebMessageAsJson(message);
                    else if (batch.Length > 0 && !droppedLogged && _disposal is null)
                    {
                        droppedLogged = true;
                        Diagnostics.Log("terminal: output dropped, the view has no browser (process " + session.ProcessId + ")");
                    }
                    if (_disposed) return;
                    // The answer is recorded as sent, like xterm's own, so the redraw it brings is not taken for work.
                    if (asked) Input?.Invoke(TerminalOscScanner.ProgramStatusQueryResponse);
                    foreach (var item in events)
                        switch (item.Kind)
                        {
                            case TerminalOscEventKind.Bell: Bell?.Invoke(); break;
                            case TerminalOscEventKind.TitleChanged: TitleChanged?.Invoke(item.Value); break;
                            case TerminalOscEventKind.ProgramStatusReport: StatusReported?.Invoke(item.Value); break;
                        }
                }).ConfigureAwait(false);
            }
            var exitCode = await session.Completion.ConfigureAwait(false);
            await DispatchAsync(() => Exited?.Invoke(exitCode)).ConfigureAwait(false);
        }
        catch (Exception exception) when (!_disposed)
        {
            await DispatchAsync(() => Failed?.Invoke(exception)).ConfigureAwait(false);
        }
    }

    private const string OutputPrefix = "{\"type\":\"output\",\"data\":\"", OutputSuffix = "\"}";

    /// <summary>
    /// Output messages a shown page may hold unparsed (December 13, 2026). The page acknowledges each once xterm has parsed it
    /// (output-ack); while this many are out the pump waits, so a flood fills the pseudoconsole's pipe and slows the program
    /// rather than queuing seconds of writes in the browser ahead of a Ctrl+C. The wait is bounded: a hidden page (Chromium
    /// throttles its timers, and xterm parses in them) is never waited for, which is what made the October 16 attempt hold up
    /// agents in background tabs, and a page that has not acknowledged in <see cref="OutputCreditWait"/> is taken to have
    /// lost the count, which starts again. The host's OSC scanner reads every chunk before the wait, so a tab's presence never
    /// waits on its page.
    /// </summary>
    private const int OutputCredits = 4;
    private static readonly TimeSpan OutputCreditWait = TimeSpan.FromMilliseconds(250);
    private int _outputInFlight;
    private volatile bool _pageHidden;
    private readonly SemaphoreSlim _outputAcked = new(0);
    /// <summary>Verification: acknowledgements received, and waits that ran out, since the view was made.</summary>
    internal int OutputAcks, OutputCreditTimeouts;

    private async Task TakeOutputCreditsAsync(int count)
    {
        var deadline = System.Diagnostics.Stopwatch.GetTimestamp();
        // Output kept for a page not loaded yet is not the page's to acknowledge.
        if (_headless is not null) return;
        while (!_pageHidden && !_disposed && Volatile.Read(ref _outputInFlight) >= OutputCredits)
        {
            var left = OutputCreditWait - System.Diagnostics.Stopwatch.GetElapsedTime(deadline);
            if (left <= TimeSpan.Zero || !await _outputAcked.WaitAsync(left).ConfigureAwait(false))
            {
                Interlocked.Increment(ref OutputCreditTimeouts);
                ResetOutputCredits();
                break;
            }
        }
        Interlocked.Add(ref _outputInFlight, count);
    }

    private void OutputAcknowledged()
    {
        Interlocked.Increment(ref OutputAcks);
        if (Interlocked.Decrement(ref _outputInFlight) < 0) Interlocked.Exchange(ref _outputInFlight, 0);
        if (_outputAcked.CurrentCount == 0) _outputAcked.Release();
    }

    private void ResetOutputCredits()
    {
        Interlocked.Exchange(ref _outputInFlight, 0);
        if (_outputAcked.CurrentCount == 0) _outputAcked.Release();
    }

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

    private static string Css(string hex) => "#" + hex.ToLowerInvariant();

    private static object RendererTheme(TerminalPalette palette) => new
    {
        background = Css(palette.Background), foreground = Css(palette.Foreground), cursor = Css(palette.Cursor), selectionBackground = Css(palette.Selection),
        black = Css(palette.Black), red = Css(palette.Red), green = Css(palette.Green), yellow = Css(palette.Yellow),
        blue = Css(palette.Blue), magenta = Css(palette.Magenta), cyan = Css(palette.Cyan), white = Css(palette.White),
        brightBlack = Css(palette.BrightBlack), brightRed = Css(palette.BrightRed), brightGreen = Css(palette.BrightGreen), brightYellow = Css(palette.BrightYellow),
        brightBlue = Css(palette.BrightBlue), brightMagenta = Css(palette.BrightMagenta), brightCyan = Css(palette.BrightCyan), brightWhite = Css(palette.BrightWhite)
    };

    /// <summary>
    /// The font and the terminal options from Settings, with the fixed palette. The app theme plays no part. Pet images turned
    /// off stop the pump posting images before the page drops its own; turned on, the pump posts again only once the page takes them.
    /// </summary>
    internal async Task ApplyAppearanceAsync(AppPreferences preferences)
    {
        await WaitForPageAsync();
        var accent = Css(ThemeCatalog.TerminalAccent);
        var (searchActive, searchMatch) = FindColors();
        SetBackgroundOpacity(TerminalOpacity.Effective(preferences.Chrome, preferences.TerminalOpacity));
        var settings = new
        {
            theme = PageTheme, preferences.FontFamily, preferences.FontSize, searchMatch, searchActive, accent,
            cursorStyle = TerminalOptions.NormalizeCursorStyle(preferences.CursorStyle), preferences.CursorBlink,
            scrollback = TerminalOptions.ClampScrollback(preferences.Scrollback), preferences.CopyOnSelect, preferences.PetImages,
            programOpensLinks = ProgramOpensLinks,
            backgroundOpacity = TerminalOpacity.Alpha(_backgroundOpacity)
        };
        if (!preferences.PetImages && _petImages)
        {
            _petImages = false;
            _images.Clear();
        }
        await _webView.CoreWebView2.ExecuteScriptAsync("window.sic.setAppearance(" + JsonSerializer.Serialize(settings, CamelCase) + ")");
        if (preferences.PetImages) _petImages = true;
    }

    private async Task<string> ScriptAsync(string expression)
    {
        await WaitForPageAsync();
        return await _webView.CoreWebView2.ExecuteScriptAsync(expression);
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
    /// <summary>
    /// Verification: selects the last screen line containing <paramref name="text"/> and releases the mouse over the terminal,
    /// the way a drag ends. Returns the text the page sent to be copied, empty when it sent nothing.
    /// </summary>
    internal async Task<string> SelectAndReleaseAsync(string text) =>
        JsonSerializer.Deserialize<string>(await ScriptAsync("window.sic.selectAndRelease(" + JsonSerializer.Serialize(text) + ")")) ?? "";
    /// <summary>Verification: whether the program has copied (OSC 52) since the last press of the left button, which is what lets the menu's Copy take it.</summary>
    internal async Task<bool> ProgramCopiedAsync() => JsonSerializer.Deserialize<bool>(await ScriptAsync("window.sic.programCopied()"));
    /// <summary>Verification: a press of the left button sent to the page's window, where its own listeners hear it and xterm's do not.</summary>
    internal async Task PressLeftAsync() => await ScriptAsync("window.dispatchEvent(new MouseEvent('mousedown', { button: 0 }))");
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
    private static bool Droppable(DataPackageView data) => data.Contains(StandardDataFormats.StorageItems) || data.Contains(StandardDataFormats.Text);

    private void OnDragOver(object sender, DragEventArgs args)
    {
        if (!IsRunning || !Droppable(args.DataView)) { args.AcceptedOperation = DataPackageOperation.None; return; }
        args.AcceptedOperation = DataPackageOperation.Copy;
        args.DragUIOverride.Caption = args.DataView.Contains(StandardDataFormats.StorageItems) ? FileDropCaption : "Paste";
        OutlineDrop(true);
    }

    private async void OnDrop(object sender, DragEventArgs args)
    {
        OutlineDrop(false);
        if (!IsRunning || !Droppable(args.DataView)) return;
        var deferral = args.GetDeferral();
        try
        {
            PasteDrop(args.DataView.Contains(StandardDataFormats.StorageItems)
                ? PathPaste.Join((await args.DataView.GetStorageItemsAsync()).Select(item => item.Path))
                : PathPaste.FromText(await args.DataView.GetTextAsync()));
        }
        catch (Exception exception) { Failed?.Invoke(exception); }
        finally { deferral.Complete(); }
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

    /// <summary>Hands dropped paths or text to the pane, which pastes them as it pastes the clipboard (<see cref="Dropped"/>).</summary>
    private void PasteDrop(string dropped)
    {
        if (dropped.Length > 0) Dropped?.Invoke(dropped);
    }

    /// <summary>
    /// Types text as a paste. Every paste reaches the page through here, so the filter is applied here whoever calls: control
    /// characters out but the tab, each line break one Enter (<see cref="ClipboardText.ForPaste"/>), as Windows Terminal pastes.
    /// </summary>
    internal async Task PasteAsync(string text) => await ScriptAsync("window.sic.paste(" + JsonSerializer.Serialize(ClipboardText.ForPaste(text)) + ")");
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
    internal async Task<string> GetSelectionAsync() => JsonSerializer.Deserialize<string>(await ScriptAsync("window.sic.selection()")) ?? "";
    internal async Task ClearAsync() => await ScriptAsync("window.sic.clear()");
    internal async Task<bool> FindAsync(string text, bool backward = false, bool incremental = false) =>
        (await ScriptAsync("window.sic.find(" + JsonSerializer.Serialize(text) + "," + JsonSerializer.Serialize(new { backward, incremental }) + ")")) == "true";
    internal async Task ClearFindAsync() => await ScriptAsync("window.sic.clearFind()");
    internal async Task<string> ReadScreenAsync() => JsonSerializer.Deserialize<string>(await ScriptAsync("window.sic.screenText()")) ?? "";
    /// <summary>The column <paramref name="text"/> starts at on the last line that holds it, -1 when none does, for verification.</summary>
    internal async Task<int> ColumnOfAsync(string text) => JsonSerializer.Deserialize<int>(await ScriptAsync("window.sic.columnOf(" + JsonSerializer.Serialize(text) + ")"));
    /// <summary>The screen row of the last line that holds <paramref name="text"/> (negative in the scrollback, -1000 when none does), for verification.</summary>
    internal async Task<int> RowOfAsync(string text) => JsonSerializer.Deserialize<int>(await ScriptAsync("window.sic.rowOf(" + JsonSerializer.Serialize(text) + ")"));
    /// <summary>What the page's image overlay holds and last drew (window.sic.petImages(), kittyImages.ts), for verification.</summary>
    internal async Task<JsonElement> ReadPetImagesAsync()
    {
        using var json = JsonDocument.Parse(await ScriptAsync("window.sic.petImages()"));
        return json.RootElement.Clone();
    }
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
    /// <summary>Writes straight to the pseudoconsole, for exit commands that must reach the agent even when the renderer has no focus.</summary>
    internal async Task WriteAsync(string text)
    {
        if (_session is not null && IsRunning) await _session.WriteInputAsync(text);
    }

    /// <summary>True when the process ended within the budget.</summary>
    internal async Task<bool> WaitForExitAsync(TimeSpan budget)
    {
        if (_session is null) return true;
        try { await _session.Completion.WaitAsync(budget); return true; }
        catch (TimeoutException) { return false; }
    }
    internal async Task StopAsync()
    {
        if (_session is not null) await _session.DisposeAsync();
        if (_outputPump is not null) await _outputPump;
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
