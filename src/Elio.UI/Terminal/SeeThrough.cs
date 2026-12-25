using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Elio.Core;
using SkiaSharp;

namespace Elio.UI.Terminal;

/// <summary>
/// A terminal whose background lets what is behind the window show through, for those who turn that on in Settings.
/// Only the terminal's own background gives way: text, pictures, the cursor and whatever a program colors itself
/// stay as they are, and so does the rest of the window.
/// </summary>
/// <remarks>
/// The terminal lies on top of several things that paint the window's color, the window itself among them. They
/// are left as they are. The terminal instead puts its background in place of what is under it, at the chosen
/// strength, where it would otherwise have painted over it. So nothing but a terminal can come out see-through,
/// and with the setting at its usual 100 nothing is drawn any differently.
/// </remarks>
internal static class SeeThrough
{
    /// <summary>The setting, held to what it may be. A settings file can say anything.</summary>
    public static int Percent(int setting) => Math.Clamp(setting, AppSettings.MinBackgroundOpacity, AppSettings.OpaqueBackground);

    /// <summary>
    /// The setting for what was typed into its box in Settings: the whole number it starts with, in the digits of
    /// any script, so that "80 %" and "80.5" are both 80. A box left empty, or one that starts with anything else,
    /// keeps what was set, and a number out of range becomes the nearest one that may be.
    /// </summary>
    public static int Typed(string? typed, int current)
    {
        int? percent = null;
        foreach (char c in (typed ?? string.Empty).Trim())
        {
            if (!char.IsDigit(c)) break;

            // Anything this large is the most there is, however many digits follow.
            percent = Math.Min(((percent ?? 0) * 10) + (int)char.GetNumericValue(c), 1000);
        }

        return Percent(percent ?? current);
    }

    /// <summary>
    /// How much of its background a terminal paints for the setting, from 0.3 to 1. Always 1 on a phone, where an
    /// app fills the screen and has nothing behind it.
    /// </summary>
    public static double Fraction(int setting, bool phone) => phone ? 1 : Percent(setting) / 100.0;

    /// <summary>Whether the setting asks for anything to show through at all.</summary>
    public static bool IsOn(int setting, bool phone) => Fraction(setting, phone) < 1;

    /// <summary>
    /// How much of its background a terminal paints in a window of the given kind. Only a window the system puts
    /// together with what is behind it, point by point, can show that. In any other the background is painted whole:
    /// one with a blur or a tint from the system behind it would show that, and not what the user asked to see.
    /// </summary>
    public static double AlphaIn(WindowTransparencyLevel window, double opacity) =>
        window == WindowTransparencyLevel.Transparent && opacity < 1 ? Math.Max(opacity, AppSettings.MinBackgroundOpacity / 100.0) : 1;

    /// <summary>How much of its background a terminal paints where the given control is. All of it while it is in no window.</summary>
    public static double AlphaFor(Visual visual, double opacity) =>
        opacity < 1 && TopLevel.GetTopLevel(visual) is TopLevel window ? AlphaIn(window.ActualTransparencyLevel, opacity) : 1;

    /// <summary>The color to put on the window's surface for a background of the given color (0xRRGGBB) and strength.</summary>
    public static SKColor Color(uint color, double alpha) =>
        new((byte)(color >> 16), (byte)(color >> 8), (byte)color, (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255, MidpointRounding.AwayFromZero));

    /// <summary>
    /// Puts the color in place of whatever is in the area. Painting it over what is there would only tint the
    /// window's own color, which is as opaque as before.
    /// </summary>
    public static void Fill(SKCanvas canvas, SKRect area, uint color, double alpha)
    {
        using var paint = new SKPaint { Color = Color(color, alpha), BlendMode = SKBlendMode.Src, IsAntialias = false, Style = SKPaintStyle.Fill };
        canvas.DrawRect(area, paint);
    }

    [ThreadStatic]
    private static int _solid;

    /// <summary>Whether a terminal drawn on this thread right now paints its whole background, whatever the setting.</summary>
    public static bool IsSolid => _solid > 0;

    /// <summary>
    /// Runs what draws a terminal somewhere other than into its window, as when a picture of it is taken, with the
    /// whole background painted. A picture has nothing behind it to show, and pasted into a chat it would stand on
    /// whatever color the chat has. Only what is drawn on the calling thread during the call is painted whole: the
    /// window is drawn on a thread of its own and never shows a frame of it.
    /// </summary>
    public static void Solid(Action draw)
    {
        _solid++;
        try
        {
            draw();
        }
        finally
        {
            _solid--;
        }
    }

    /// <summary>
    /// Calls back when the control comes into a window, and whenever that window becomes able or unable to show what
    /// is behind it. That changes when the setting does, and can change under a running app, as when a Linux
    /// desktop turns its effects off.
    /// </summary>
    public static void Follow(Control control, Action changed)
    {
        TopLevel? window = null;

        void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TopLevel.ActualTransparencyLevelProperty) changed();
        }

        control.AttachedToVisualTree += (_, _) =>
        {
            if (window is not null) window.PropertyChanged -= OnWindowChanged;
            window = TopLevel.GetTopLevel(control);
            if (window is not null) window.PropertyChanged += OnWindowChanged;
            changed();
        };

        // A tab moved to another window leaves this one, which must not keep the control alive by calling it.
        control.DetachedFromVisualTree += (_, _) =>
        {
            if (window is not null) window.PropertyChanged -= OnWindowChanged;
            window = null;
        };
    }
}

/// <summary>
/// What lies under a see-through terminal: the strip between the edge of its card and its text, which is the
/// terminal's background too and would otherwise stand around it as a frame. In a pane only while the setting is on.
/// </summary>
internal sealed class TerminalBackdrop : Control
{
    private uint _color;
    private double _opacity = 1;

    private TerminalBackdrop()
    {
        IsHitTestVisible = false;
        SeeThrough.Follow(this, InvalidateVisual);
    }

    /// <summary>
    /// Puts a backdrop of the given color (0xRRGGBB) under everything else in the container, or takes it out again
    /// once the background is painted whole. The container's own background stays: it is what shows where the
    /// window cannot let anything through.
    /// </summary>
    public static void Match(Panel container, uint color, double opacity)
    {
        TerminalBackdrop? backdrop = container.Children.OfType<TerminalBackdrop>().FirstOrDefault();
        if (opacity >= 1)
        {
            if (backdrop is not null) container.Children.Remove(backdrop);
            return;
        }

        if (backdrop is null) container.Children.Insert(0, backdrop = new TerminalBackdrop());
        (backdrop._color, backdrop._opacity) = (color, opacity);
        backdrop.InvalidateVisual();
    }

    /// <summary>
    /// Fills the strip between the edge of a terminal's card and its text with the terminal's own background, so the
    /// text does not start right at the rounded corner and the strip does not show as a frame.
    /// </summary>
    public static void MatchInset(Panel container, TerminalAppearance appearance)
    {
        uint color = appearance.Theme.Background;
        container.Background = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));
        Match(container, color, appearance.BackgroundOpacity);
    }

    public override void Render(DrawingContext context)
    {
        double alpha = SeeThrough.AlphaFor(this, _opacity);
        if (alpha < 1) context.Custom(new Opening(new Rect(Bounds.Size), _color, alpha));
    }

    private sealed class Opening(Rect bounds, uint color, double alpha) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => other is Opening opening && opening.Matches(bounds, color, alpha);

        private bool Matches(Rect otherBounds, uint otherColor, double otherAlpha) => bounds == otherBounds && color == otherColor && alpha == otherAlpha;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not ISkiaSharpApiLeaseFeature feature) return;

            using ISkiaSharpApiLease lease = feature.Lease();
            SeeThrough.Fill(lease.SkCanvas, new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height), color, alpha);
        }
    }
}
