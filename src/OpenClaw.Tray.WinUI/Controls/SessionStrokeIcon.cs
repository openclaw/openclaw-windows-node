// Native rendering of the OpenClaw web sidebar's stroke artwork, so Workspace session rows use the
// same shapes as the Control UI instead of approximate Segoe substitutes. Each icon is the 24-unit
// Lucide-style path set from openclaw/openclaw@b48d578d023765ac86fe44d38d65cfac991ad03c
// (ui/src/components/icon-data*.ts, MIT; Lucide artwork ISC), stroked with round caps and joins.
// Like the web's SVGs, the stroke width is in 24-unit artwork space and scales with the icon size.
//
// Usage:
//   var hand = new SessionStrokeIcon { Kind = SessionStrokeIconKind.Hand, IconSize = 15, StrokeWidth = 1.75 };
//   hand.Foreground = ...; // or let it inherit Foreground from a Button's content presenter
//   SessionStrokeIcon.ForSessionIcon("book"); // maps a Gateway session icon id, or None
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace OpenClawTray.Controls;

public enum SessionStrokeIconKind
{
    None,
    Hand,
    AlertTriangle,
    Pin,
    Archive,
    Braces,
    Book,
    Monitor,
    Bot,
    Kanban,
    Coins,
}

/// <summary>
/// One web stroke icon. Its paint follows <see cref="Control.Foreground"/>, including an inherited
/// button foreground, so hover and theme changes recolor it like a font glyph.
/// </summary>
public sealed partial class SessionStrokeIcon : UserControl
{
    // Web rects, circles and lines are written here as equivalent path segments.
    private static readonly IReadOnlyDictionary<SessionStrokeIconKind, string> PathData =
        new Dictionary<SessionStrokeIconKind, string>
        {
            [SessionStrokeIconKind.Hand] =
                "M18 11V6a2 2 0 0 0-4 0v5 M14 10V4a2 2 0 0 0-4 0v6 M10 10.5V6a2 2 0 0 0-4 0v8 " +
                "M6 14v-2a2 2 0 0 0-4 0v4c0 4.4 3.6 8 8 8h2c4.4 0 8-3.6 8-8v-5a2 2 0 0 0-4 0v2",
            [SessionStrokeIconKind.AlertTriangle] =
                "M21.73 18l-8-14a2 2 0 0 0-3.46 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3 M12 9v4 M12 17h0.01",
            [SessionStrokeIconKind.Pin] =
                "M12 17v5 M5 17h14v-1.76a2 2 0 0 0-1.11-1.79l-1.78-0.9A2 2 0 0 1 15 10.76V6h1a2 2 0 0 0 0-4H8" +
                "a2 2 0 0 0 0 4h1v4.76a2 2 0 0 1-1.11 1.79l-1.78 0.9A2 2 0 0 0 5 15.24Z",
            [SessionStrokeIconKind.Archive] =
                "M3 3h18a1 1 0 0 1 1 1v3a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1Z " +
                "M4 8v11a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8 M10 12h4",
            [SessionStrokeIconKind.Braces] =
                "M8 3H7a2 2 0 0 0-2 2v5a2 2 0 0 1-2 2 2 2 0 0 1 2 2v5c0 1.1 0.9 2 2 2h1 " +
                "M16 21h1a2 2 0 0 0 2-2v-5c0-1.1 0.9-2 2-2a2 2 0 0 1-2-2V5a2 2 0 0 0-2-2h-1",
            [SessionStrokeIconKind.Book] = "M4 19.5v-15A2.5 2.5 0 0 1 6.5 2H20v20H6.5a2.5 2.5 0 0 1 0-5H20",
            [SessionStrokeIconKind.Monitor] =
                "M4 3h16a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M8 21h8 M12 17v4",
            [SessionStrokeIconKind.Bot] =
                "M12 8V4H8 M6 8h12a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2v-8a2 2 0 0 1 2-2Z " +
                "M2 14h2 M20 14h2 M15 13v2 M9 13v2",
            [SessionStrokeIconKind.Kanban] =
                "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z M8 7v7 M12 7v4 M16 7v9",
            [SessionStrokeIconKind.Coins] =
                "M2 8a6 6 0 1 0 12 0a6 6 0 1 0-12 0 M18.09 10.37A6 6 0 1 1 10.34 18 M7 6h1v4 " +
                "M16.71 13.88l0.7 0.71l-2.82 2.82",
        };

    private readonly Path _path = new()
    {
        StrokeThickness = 2,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
    };
    private readonly Viewbox _box;
    private SessionStrokeIconKind _kind;
    private bool _isFilled;
    private DependencyObject? _paintSource;

    public SessionStrokeIcon()
    {
        IsTabStop = false;
        IsHitTestVisible = false;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(_path);
        _box = new Viewbox { Stretch = Stretch.Uniform, Width = 16, Height = 16, Child = canvas };
        Content = _box;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        BindPaint();
        Loaded += (_, _) => BindPaint();
    }

    public SessionStrokeIconKind Kind
    {
        get => _kind;
        set
        {
            _kind = value;
            _path.Data = PathData.TryGetValue(value, out var data)
                ? (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data)
                : null;
        }
    }

    /// <summary>Rendered width and height in DIPs.</summary>
    public double IconSize
    {
        get => _box.Width;
        set => _box.Width = _box.Height = value;
    }

    /// <summary>Stroke width in 24-unit artwork space, as in the web's SVG stroke-width.</summary>
    public double StrokeWidth
    {
        get => _path.StrokeThickness;
        set => _path.StrokeThickness = value;
    }

    /// <summary>Fills closed shapes with the foreground, as the web does for a pinned row's pin.</summary>
    public bool IsFilled
    {
        get => _isFilled;
        set
        {
            _isFilled = value;
            BindFill();
        }
    }

    internal Path Shape => _path;

    public static SessionStrokeIconKind ForSessionIcon(string? iconId) => iconId switch
    {
        "braces" => SessionStrokeIconKind.Braces,
        "book" => SessionStrokeIconKind.Book,
        "monitor" => SessionStrokeIconKind.Monitor,
        "bot" => SessionStrokeIconKind.Bot,
        "kanban" => SessionStrokeIconKind.Kanban,
        "coins" => SessionStrokeIconKind.Coins,
        _ => SessionStrokeIconKind.None,
    };

    // WinUI resolves inherited Foreground lazily, without change notifications. As button content
    // with no explicit Foreground, follow the presenter's locally set visual-state Foreground, as a
    // FontIcon would; otherwise follow this control's own (typically ThemeResource) Foreground.
    private void BindPaint()
    {
        DependencyObject source = ReadLocalValue(ForegroundProperty) == DependencyProperty.UnsetValue
            && VisualTreeHelper.GetParent(this) is ContentPresenter presenter
                ? presenter
                : this;
        if (ReferenceEquals(source, _paintSource))
            return;
        _paintSource = source;
        _path.SetBinding(Path.StrokeProperty, PaintBinding());
        BindFill();
    }

    private void BindFill()
    {
        if (_isFilled && _paintSource is not null)
            _path.SetBinding(Path.FillProperty, PaintBinding());
        else
            _path.ClearValue(Path.FillProperty);
    }

    private Binding PaintBinding() => new() { Source = _paintSource, Path = new PropertyPath(nameof(Foreground)) };
}
