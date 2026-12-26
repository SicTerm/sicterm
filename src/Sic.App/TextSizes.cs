using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Sic.Core.Appearance;

namespace Sic.App;

/// <summary>
/// The window's own text at the chosen size (Settings → Appearance → Interface text size, <see cref="InterfaceText"/>). Every text
/// is given its size at 100 % (<see cref="Sized"/>), which stays with it, so a change of the setting is worked out from that and
/// never from a size already scaled. The text of WinUI's own controls follows the resources its styles read. Windows' text size
/// applies on top, to every text, by itself; it is known here only to leave the room its lines take (<see cref="Line"/>).
/// </summary>
internal static class TextSizes
{
    /// <summary>A text's size at 100 %; 0 for one not sized here.</summary>
    private static readonly DependencyProperty UsualProperty = DependencyProperty.RegisterAttached("Usual", typeof(double), typeof(TextSizes), new PropertyMetadata(0d));

    /// <summary>The setting, as a share of the usual size.</summary>
    internal static double Scale { get; private set; } = 1;
    /// <summary>Windows' own text size (Settings → Accessibility → Text size), as a share.</summary>
    internal static double WindowsScale { get; private set; } = 1;

    /// <summary>A size at 100 % as it is drawn now, to half a pixel.</summary>
    internal static double Px(double size) => Math.Round(size * Scale * 2, MidpointRounding.AwayFromZero) / 2;

    /// <summary>The height a line of text of this size takes, Windows' text size included.</summary>
    internal static double Line(double size) => Math.Ceiling(Px(size) * WindowsScale * 1.36);

    /// <summary>Gives a text, or a control with text, its size at 100 %, and draws it at the size chosen.</summary>
    internal static T Sized<T>(this T element, double size) where T : FrameworkElement
    {
        element.SetValue(UsualProperty, size);
        Draw(element, size);
        return element;
    }

    private static void Draw(DependencyObject element, double usual)
    {
        var size = Px(usual);
        switch (element)
        {
            case TextBlock text: if (text.FontSize != size) text.FontSize = size; break;
            case Control control: if (control.FontSize != size) control.FontSize = size; break;
        }
    }

    /// <summary>Takes the size chosen and Windows' own, before the window's text is made or drawn again (<see cref="Redraw"/>); true when either is another.</summary>
    internal static bool Use(string? size)
    {
        var scale = InterfaceText.Percent(size) / 100d;
        var windows = ReadWindowsScale();
        var changed = scale != Scale || windows != WindowsScale;
        (Scale, WindowsScale) = (scale, windows);
        // What WinUI's own styles read: buttons, lists, switches, menus and boxes, then tooltips and notices.
        var resources = Application.Current.Resources;
        foreach (var (key, usual) in new[] { ("ControlContentThemeFontSize", 14d), ("ToolTipContentThemeFontSize", 12d), ("InfoBarTitleFontSize", 14d), ("InfoBarMessageFontSize", 14d) })
            resources[key] = Px(usual);
        return changed;
    }

    private static double ReadWindowsScale()
    {
        try { return Math.Clamp(new Windows.UI.ViewManagement.UISettings().TextScaleFactor, 1, 2.25); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return 1; }
    }

    /// <summary>
    /// Draws every sized text under <paramref name="root"/> at the size chosen now, on screen or not: tooltips and the content of
    /// controls not yet laid out too.
    /// </summary>
    internal static void Redraw(DependencyObject? root)
    {
        if (root is null) return;
        if (root.GetValue(UsualProperty) is double usual && usual > 0) Draw(root, usual);
        if (ToolTipService.GetToolTip(root) is ToolTip { Content: DependencyObject tip }) Redraw(tip);
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < children; index++) Redraw(VisualTreeHelper.GetChild(root, index));
        if (children == 0 && root is ContentControl { Content: DependencyObject content }) Redraw(content);
    }
}
