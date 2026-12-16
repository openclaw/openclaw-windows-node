// Fades a single-line title's overflowing end instead of drawing an ellipsis, like the OpenClaw web
// sidebar's hover-marquee mask. The text keeps its normal (inherited) color up to the last
// FadeWidth DIPs, which blend to transparent. High contrast keeps the system ellipsis so a cut
// title stays explicit.
//
// Usage:
//   var title = TitleFade.Create(session.Title);
//   TitleFade.SetText(title, newTitle);
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using OpenClawTray.Chat;
using Windows.Foundation;
using Windows.UI;

namespace OpenClawTray.Helpers;

internal static class TitleFade
{
    /// <summary>Width of the fade at the clipped end, in DIPs.</summary>
    public const double FadeWidth = 16;

    public static TextBlock Create(string text)
    {
        var title = new TextBlock { MaxLines = 1, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        var ink = new Run { Text = text };
        title.Inlines.Add(ink);
        XamlRoot? root = null;
        double scale = 1;
        void Refresh() => Update(title, ink, ChatThemeChanges.IsHighContrast());
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            if (scale == sender.RasterizationScale) return;
            scale = sender.RasterizationScale;
            Refresh();
        }
        void Detach()
        {
            if (root is null) return;
            root.Changed -= RootChanged;
            ChatThemeChanges.Unwatch(title);
            root = null;
        }
        Refresh();
        title.SizeChanged += (_, _) => Refresh();
        title.ActualThemeChanged += (_, _) => Refresh();
        title.RegisterPropertyChangedCallback(TextBlock.ForegroundProperty, (_, _) => Refresh());
        title.Loaded += (_, _) =>
        {
            Detach();
            root = title.XamlRoot;
            if (root is not null)
            {
                scale = root.RasterizationScale;
                root.Changed += RootChanged;
                ChatThemeChanges.Watch(title, Refresh);
            }
            Refresh();
        };
        title.Unloaded += (_, _) => { if (!title.IsLoaded) Detach(); };
        return title;
    }

    public static void SetText(TextBlock title, string text)
    {
        var ink = (Run)title.Inlines[0];
        if (ink.Text == text) return;
        ink.Text = text;
        Update(title, ink, ChatThemeChanges.IsHighContrast());
    }

    private static void Update(TextBlock title, Run ink, bool highContrast)
    {
        // Override only the run: the block must keep inheriting the current row state's ink.
        ink.ClearValue(TextElement.ForegroundProperty);
        title.TextTrimming = highContrast ? TextTrimming.CharacterEllipsis : TextTrimming.Clip;
        if (highContrast) return;
        // ActualWidth is the text's own width when it fits; the layout slot is the space it was given.
        var width = title.ActualWidth;
        var available = LayoutInformation.GetLayoutSlot(title).Width;
        if (width <= FadeWidth * 2 || !Overflows(title, ink.Text, available) || title.Foreground is not SolidColorBrush { Color: var color })
            return;
        // Absolute mapping keeps the fade on the visible edge rather than the full text extent. WinUI
        // maps a text foreground brush in physical pixels, so convert the DIP width.
        var scale = title.XamlRoot?.RasterizationScale ?? 1;
        ink.Foreground = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(width * scale, 0),
            GradientStops =
            {
                new GradientStop { Color = color, Offset = 0 },
                new GradientStop { Color = color, Offset = 1 - FadeWidth / width },
                new GradientStop { Color = Color.FromArgb(0, color.R, color.G, color.B), Offset = 1 },
            },
        };
    }

    private static bool Overflows(TextBlock title, string text, double available)
    {
        var probe = new TextBlock
        {
            Text = text,
            FontFamily = title.FontFamily,
            FontSize = title.FontSize,
            FontWeight = title.FontWeight,
            FontStyle = title.FontStyle,
            CharacterSpacing = title.CharacterSpacing,
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width > available + 0.5;
    }
}
