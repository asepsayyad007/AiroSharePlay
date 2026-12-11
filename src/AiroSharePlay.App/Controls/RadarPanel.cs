using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AiroSharePlay.App.Controls;

public readonly record struct RadarGeometry(Point Center, double Orbit, double Inner, double Outer)
{
    public const double Node = 52;
    public const double NodeWidth = 114;
    public const double NodeHeight = 98;
    public const double Hub = 60;
    public const int MaxOnRadar = 8;

    public static RadarGeometry For(Size stage)
    {
        var center = new Point(stage.Width / 2, stage.Height / 2);
        double byWidth = stage.Width / 2 - NodeWidth / 2 - 10;
        double byTop = stage.Height / 2 - Node / 2 - 10;
        double byBottom = (stage.Height / 2 - (NodeHeight - Node / 2) - 10) / 0.93;
        double minOrbit = Hub / 2 + NodeHeight - Node / 2 + 16;
        double orbit = Math.Max(minOrbit, Math.Min(byWidth, Math.Min(byTop, byBottom)));
        return new RadarGeometry(center, orbit, orbit * 0.60, orbit * 1.12);
    }

    public static double Angle(int i, int n) =>
        -Math.PI / 2 + 2 * Math.PI * i / n + (n % 2 == 0 ? Math.PI / n : 0);

    public Point IconCenter(int i, int n)
    {
        if (n <= 1) return new Point(Center.X, Center.Y - Orbit);
        double a = Angle(i, n);
        return new Point(Center.X + Orbit * Math.Cos(a), Center.Y + Orbit * Math.Sin(a));
    }
}

public sealed class RadarPanel : Panel
{
    readonly ConditionalWeakTable<UIElement, object> _was = new();

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement c in InternalChildren)
            c.Measure(new Size(RadarGeometry.NodeWidth, RadarGeometry.NodeHeight));
        return new Size(
            double.IsInfinity(available.Width) ? 0 : available.Width,
            double.IsInfinity(available.Height) ? 0 : available.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        var g = RadarGeometry.For(final);
        int n = InternalChildren.Count;
        for (int i = 0; i < n; i++)
        {
            var p = g.IconCenter(i, n);
            var child = InternalChildren[i];
            var at = new Point(p.X - RadarGeometry.NodeWidth / 2, p.Y - 4 - RadarGeometry.Node / 2);
            child.Arrange(new Rect(at, new Size(RadarGeometry.NodeWidth, RadarGeometry.NodeHeight)));
            Glide(child, at);
        }
        return final;
    }

    void Glide(UIElement child, Point at)
    {
        if (_was.TryGetValue(child, out var old) && old is Point from && (from - at).Length > 0.5)
        {
            var move = child.RenderTransform as TranslateTransform ?? new TranslateTransform();
            child.RenderTransform = move;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(420);
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from.X - at.X + move.X, 0, dur) { EasingFunction = ease });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from.Y - at.Y + move.Y, 0, dur) { EasingFunction = ease });
        }
        _was.AddOrUpdate(child, at);
    }
}
