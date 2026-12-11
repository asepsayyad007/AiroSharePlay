using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace AiroSharePlay.App.Controls;

public partial class RadarCanvas : UserControl
{
    readonly Ellipse _innerRing = NewGuideRing();
    readonly Ellipse _orbitRing = NewGuideRing();
    readonly Ellipse[] _ripples = [NewRipple(), NewRipple(), NewRipple()];
    readonly Ellipse _halo = new()
    {
        Opacity = 0,
        RenderTransformOrigin = new Point(0.5, 0.5),
        RenderTransform = new ScaleTransform(1, 1),
    };
    readonly Grid _sweepHost = new()
    {
        IsHitTestVisible = false,
        RenderTransformOrigin = new Point(0.5, 0.5),
        RenderTransform = new RotateTransform(0),
    };
    readonly Grid _hub = new();
    readonly Ellipse _hubDisc = new() { StrokeThickness = 1.8 };
    readonly Ellipse _hubSpinner = new()
    {
        StrokeThickness = 2.4,
        StrokeDashArray = [2.4, 2.2],
        RenderTransformOrigin = new Point(0.5, 0.5),
        RenderTransform = new RotateTransform(0),
    };
    readonly TextBlock _hubIcon = new()
    {
        FontFamily = new FontFamily("Segoe MDL2 Assets"),
        Text = "\xE7F4",
        FontSize = 22,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    readonly TextBlock _hubLabel = new()
    {
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        TextAlignment = TextAlignment.Center,
        Width = 140,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    bool _animating;

    public event Action<string>? PeerClicked;
    public event Action<string, string[]>? FilesDroppedOnPeer;

    public RadarCanvas()
    {
        InitializeComponent();

        foreach (var r in _ripples) RingsCanvas.Children.Add(r);
        RingsCanvas.Children.Add(_halo);
        RingsCanvas.Children.Add(_orbitRing);
        RingsCanvas.Children.Add(_innerRing);
        BuildSweep();
        RingsCanvas.Children.Add(_sweepHost);
        BuildHub();
        RingsCanvas.Children.Add(_hub);
        RingsCanvas.Children.Add(_hubLabel);

        Loaded += (_, _) => SetScanning(true);
        Unloaded += (_, _) => SetScanning(false);
        IsVisibleChanged += (_, _) => SetScanning(IsVisible);
    }

    public IEnumerable? ItemsSource
    {
        get => OrbitItems.ItemsSource;
        set
        {
            if (OrbitItems.ItemsSource is INotifyCollectionChanged oldCol)
                oldCol.CollectionChanged -= OnCollectionChanged;
            OrbitItems.ItemsSource = value;
            if (value is INotifyCollectionChanged newCol)
                newCol.CollectionChanged += OnCollectionChanged;
            UpdateEmptyState();
        }
    }

    public string DeviceName
    {
        get => _hubLabel.Text;
        set => _hubLabel.Text = string.IsNullOrWhiteSpace(value) ? "This PC" : value;
    }

    public void SetCaption(string text) => EmptyRadarCaption.Text = text;

    void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    void UpdateEmptyState()
    {
        bool hasAny = OrbitItems.Items.Count > 0;
        EmptyRadarCaption.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
    }

    static Ellipse NewGuideRing() => new() { StrokeThickness = 1, Fill = Brushes.Transparent, Opacity = 0.8 };

    static Ellipse NewRipple() => new()
    {
        StrokeThickness = 1.6,
        Fill = Brushes.Transparent,
        Opacity = 0,
        RenderTransformOrigin = new Point(0.5, 0.5),
        RenderTransform = new ScaleTransform(0.24, 0.24),
    };

    void BuildSweep()
    {
        // Soft radial radar sweep wedge rotated continuously around center
        var path = new Path
        {
            StrokeThickness = 0,
            Data = Geometry.Parse("M 120,120 L 120,0 A 120,120 0 0 1 205,35 Z"),
            Stretch = Stretch.Fill,
            Opacity = 0.14,
        };
        path.SetResourceReference(Shape.FillProperty, "Accent");
        _sweepHost.Children.Add(path);
    }

    void BuildHub()
    {
        _hub.Width = _hub.Height = RadarGeometry.Hub;
        _hubDisc.SetResourceReference(Shape.StrokeProperty, "Accent");
        _hubDisc.SetResourceReference(Shape.FillProperty, "AccentSubtle");
        _hubSpinner.SetResourceReference(Shape.StrokeProperty, "Accent");
        _hubIcon.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        _halo.SetResourceReference(Shape.FillProperty, "AccentSubtle");
        _hubLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        _innerRing.SetResourceReference(Shape.StrokeProperty, "CardBorder");
        _orbitRing.SetResourceReference(Shape.StrokeProperty, "CardBorder");
        foreach (var r in _ripples) r.SetResourceReference(Shape.StrokeProperty, "Accent");

        _hub.Children.Add(_hubDisc);
        _hub.Children.Add(_hubSpinner);
        _hub.Children.Add(_hubIcon);
    }

    void Stage_SizeChanged(object sender, SizeChangedEventArgs e) => PlaceGeometry(e.NewSize);

    void PlaceGeometry(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        var g = RadarGeometry.For(size);
        var center = g.Center;

        void Circle(FrameworkElement el, double radius)
        {
            el.Width = el.Height = 2 * radius;
            Canvas.SetLeft(el, center.X - radius);
            Canvas.SetTop(el, center.Y - radius);
        }

        Circle(_innerRing, g.Inner);
        Circle(_orbitRing, g.Orbit);
        Circle(_sweepHost, g.Outer);
        foreach (var r in _ripples) Circle(r, g.Outer);
        Circle(_hub, RadarGeometry.Hub / 2);
        Circle(_halo, RadarGeometry.Hub / 2 + 16);

        Canvas.SetLeft(_hubLabel, center.X - _hubLabel.Width / 2);
        Canvas.SetTop(_hubLabel, center.Y + RadarGeometry.Hub / 2 + 7);
    }

    public void SetScanning(bool on)
    {
        if (on == _animating) return;
        _animating = on;

        // 1. Halo breath
        var haloScale = (ScaleTransform)_halo.RenderTransform;
        if (!on)
        {
            haloScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            haloScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _halo.BeginAnimation(OpacityProperty, null);
            _halo.Opacity = 0;
        }
        else
        {
            var half = TimeSpan.FromSeconds(1.8);
            var sine = new SineEase { EasingMode = EasingMode.EaseInOut };
            haloScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1.16, half) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine });
            haloScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1.16, half) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine });
            _halo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0.30, half) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine });
        }

        // 2. Three staggered sonar ripples
        var period = TimeSpan.FromSeconds(3.0);
        for (int i = 0; i < _ripples.Length; i++)
        {
            var r = _ripples[i];
            var rs = (ScaleTransform)r.RenderTransform;
            if (!on)
            {
                r.BeginAnimation(OpacityProperty, null);
                rs.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                rs.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                r.Opacity = 0;
                continue;
            }
            var delay = TimeSpan.FromTicks(period.Ticks * i / _ripples.Length);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            rs.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.22, 1.0, period) { BeginTime = delay, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            rs.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.22, 1.0, period) { BeginTime = delay, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            r.BeginAnimation(OpacityProperty, new DoubleAnimation(0.45, 0.0, period) { BeginTime = delay, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
        }

        // 3. Hub dashed spinner + radar sweep rotation
        var spinRot = (RotateTransform)_hubSpinner.RenderTransform;
        var sweepRot = (RotateTransform)_sweepHost.RenderTransform;
        if (!on)
        {
            _hubSpinner.Visibility = Visibility.Collapsed;
            _sweepHost.Visibility = Visibility.Collapsed;
            spinRot.BeginAnimation(RotateTransform.AngleProperty, null);
            sweepRot.BeginAnimation(RotateTransform.AngleProperty, null);
        }
        else
        {
            _hubSpinner.Visibility = Visibility.Visible;
            _sweepHost.Visibility = Visibility.Visible;
            spinRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.8)) { RepeatBehavior = RepeatBehavior.Forever });
            sweepRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(3.2)) { RepeatBehavior = RepeatBehavior.Forever });
        }
    }

    public void PulseNow()
    {
        // Trigger a quick tactile hub bounce when Scan Nearby is clicked
        var sc = new ScaleTransform(1, 1);
        _hub.RenderTransformOrigin = new Point(0.5, 0.5);
        _hub.RenderTransform = sc;
        var anim = new DoubleAnimation(1.0, 1.14, TimeSpan.FromMilliseconds(150))
        {
            AutoReverse = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    void Node_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string peerId })
            PeerClicked?.Invoke(peerId);
    }

    void Node_DragEnter(object sender, System.Windows.DragEventArgs e) => SetHighlight(sender, e.Data.GetDataPresent(DataFormats.FileDrop));
    void Node_DragLeave(object sender, System.Windows.DragEventArgs e) => SetHighlight(sender, false);

    void Node_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Node_Drop(object sender, System.Windows.DragEventArgs e)
    {
        SetHighlight(sender, false);
        e.Handled = true;
        if (sender is FrameworkElement { Tag: string peerId } &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            FilesDroppedOnPeer?.Invoke(peerId, files);
    }

    static void SetHighlight(object sender, bool on)
    {
        if (sender is not FrameworkElement root) return;
        if (root.FindName("NodeGlow") is UIElement glow) glow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (root.RenderTransform is ScaleTransform scale)
        {
            double to = on ? 1.09 : 1.0;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(140)));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(140)));
        }
    }
}
