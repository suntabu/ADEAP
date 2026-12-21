using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AdeapEditor.Desktop;

public sealed class DependencyGraphView : UserControl
{
    private static readonly Geometry ArrowIcon = Geometry.Parse("M1,4H8L5,1L6.5,0L11.5,5L6.5,10L5,9L8,6H1Z");
    private static readonly Geometry WarningIcon = Geometry.Parse("M3,0H5V6H3Z M3,8H5V10H3Z");
    private static readonly IBrush LightLinkText = SolidColorBrush.Parse("#185FA7");
    private static readonly IBrush DarkLinkText = SolidColorBrush.Parse("#A7CEFF");
    private static readonly IBrush LightLinkBackground = SolidColorBrush.Parse("#EDF5FF");
    private static readonly IBrush DarkLinkBackground = SolidColorBrush.Parse("#203349");
    private static readonly IBrush LightWarningText = SolidColorBrush.Parse("#A13C33");
    private static readonly IBrush DarkWarningText = SolidColorBrush.Parse("#FFAB9F");
    private static readonly IBrush LightWarningBackground = SolidColorBrush.Parse("#FFF2EE");
    private static readonly IBrush DarkWarningBackground = SolidColorBrush.Parse("#492D2A");

    public static readonly StyledProperty<IReadOnlyList<EditorDependencyNode>> NodesProperty =
        AvaloniaProperty.Register<DependencyGraphView, IReadOnlyList<EditorDependencyNode>>(nameof(Nodes), []);
    public static readonly StyledProperty<IReadOnlyList<EditorDependencyEdge>> EdgesProperty =
        AvaloniaProperty.Register<DependencyGraphView, IReadOnlyList<EditorDependencyEdge>>(nameof(Edges), []);

    private readonly Canvas _canvas = new() { Background = Brushes.Transparent };
    private readonly DependencyArrowSurface _arrows = new();
    private readonly Cursor _edgeCursor = new(StandardCursorType.Hand);
    private bool _renderPending;
    private DependencyEdgePlacement? _hoveredRoute;

    public DependencyGraphView()
    {
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _canvas,
        };

        _canvas.PointerMoved += OnCanvasPointerMoved;
        _canvas.PointerExited += (_, _) => SetHoveredRoute(null);
        _canvas.PointerPressed += OnCanvasPointerPressed;
        ActualThemeVariantChanged += (_, _) => ApplyButtonTheme();
    }

    public IReadOnlyList<EditorDependencyNode> Nodes
    {
        get => GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public IReadOnlyList<EditorDependencyEdge> Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    public event Action<EditorDependencyNode>? NodePressed;
    public event Action<EditorDependencyEdge>? EdgePressed;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == NodesProperty || change.Property == EdgesProperty) && !_renderPending)
        {
            _renderPending = true;
            Dispatcher.UIThread.Post(RefreshGraph, DispatcherPriority.Render);
        }
    }

    private void RefreshGraph()
    {
        _renderPending = false;
        DependencyGraphLayout layout = DependencyGraphLayout.Create(Nodes, Edges);
        SetHoveredRoute(null);
        _canvas.Children.Clear();
        _canvas.Width = layout.Size.Width;
        _canvas.Height = layout.Size.Height;
        _arrows.Update(layout.Edges, layout.Size);
        _canvas.Children.Add(_arrows);
        foreach (var edge in layout.Edges)
            _canvas.Children.Add(CreateEdgeButton(edge));
        foreach (var node in layout.Nodes)
            _canvas.Children.Add(CreateNodeButton(node));
        ApplyButtonTheme();
    }

    private Button CreateNodeButton(DependencyNodePlacement placement)
    {
        var node = placement.Node;
        var button = new Button
        {
            DataContext = node,
            IsEnabled = node.CanOpen,
            Cursor = node.CanOpen ? _edgeCursor : null,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 5),
            Content = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new TextBlock { Text = node.Title, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock
                    {
                        Text = node.DisplaySubtitle,
                        FontSize = 11,
                        Opacity = 0.8,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                },
            },
        };
        button.Classes.Add("dependencyGraphNode");
        SetBounds(button, placement.Bounds);
        string label = $"{node.Title}\n{node.Subtitle}";
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => NodePressed?.Invoke(node);
        return button;
    }

    private Button CreateEdgeButton(DependencyEdgePlacement placement)
    {
        var edge = placement.Edge;
        var button = new Button
        {
            DataContext = edge,
            Content = new PathIcon
            {
                Data = edge.IsVerified ? ArrowIcon : WarningIcon,
                Width = edge.IsVerified ? 12 : 5,
                Height = 10,
                IsHitTestVisible = false,
            },
            Cursor = _edgeCursor,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        button.Classes.Add("dependencyGraphEdge");
        SetBounds(button, placement.Button);
        ToolTip.SetTip(button, edge.Tooltip);
        AutomationProperties.SetName(button, edge.Tooltip);
        button.Click += (_, _) => EdgePressed?.Invoke(edge);
        button.PointerEntered += (_, _) => _arrows.Highlight = placement;
        button.PointerExited += (_, _) => _arrows.Highlight = null;
        button.GotFocus += (_, _) => _arrows.Highlight = placement;
        button.LostFocus += (_, _) => _arrows.Highlight = null;
        return button;
    }

    private void ApplyButtonTheme()
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var card = ThemeBrush("SystemControlBackgroundAltHighBrush");
        var cardBorder = ThemeBrush("SystemControlForegroundBaseLowBrush");
        var cardText = ThemeBrush("SystemControlForegroundBaseHighBrush");
        foreach (var button in _canvas.Children.OfType<Button>())
        {
            if (button.DataContext is EditorDependencyEdge edge && button.Content is PathIcon icon)
            {
                var (foreground, background) = (edge.IsVerified, dark) switch
                {
                    (true, true) => (DarkLinkText, DarkLinkBackground),
                    (true, false) => (LightLinkText, LightLinkBackground),
                    (false, true) => (DarkWarningText, DarkWarningBackground),
                    _ => (LightWarningText, LightWarningBackground),
                };
                button.BorderBrush = foreground;
                button.Background = background;
                icon.Foreground = foreground;
                continue;
            }

            if (card is not null) button.Background = card;
            if (cardBorder is not null) button.BorderBrush = cardBorder;
            if (cardText is not null) button.Foreground = cardText;
        }
    }

    private IBrush? ThemeBrush(string resource) =>
        this.TryFindResource(resource, out var value) ? value as IBrush : null;

    private static void SetBounds(Control control, Rect bounds)
    {
        control.Width = bounds.Width;
        control.Height = bounds.Height;
        Canvas.SetLeft(control, bounds.Left);
        Canvas.SetTop(control, bounds.Top);
    }

    private void OnCanvasPointerMoved(object? sender, PointerEventArgs args)
    {
        if (ReferenceEquals(args.Source, _canvas))
            SetHoveredRoute(_arrows.Find(args.GetPosition(_canvas)));
        else if (_hoveredRoute is not null)
            SetHoveredRoute(null);
    }

    private void OnCanvasPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!ReferenceEquals(args.Source, _canvas) || !args.GetCurrentPoint(_canvas).Properties.IsLeftButtonPressed ||
            _arrows.Find(args.GetPosition(_canvas)) is not { } target)
            return;

        args.Handled = true;
        EdgePressed?.Invoke(target.Edge);
    }

    private void SetHoveredRoute(DependencyEdgePlacement? route)
    {
        if (ReferenceEquals(_hoveredRoute, route)) return;
        var previous = _hoveredRoute;
        _hoveredRoute = route;
        if (route is not null || ReferenceEquals(_arrows.Highlight, previous))
            _arrows.Highlight = route;
        _canvas.Cursor = route is not null ? _edgeCursor : null;
        ToolTip.SetTip(_canvas, route?.Edge.Tooltip);
    }

    private sealed class DependencyArrowSurface : Control
    {
        private static readonly Palette Light = new("#617487", "#B3443B", "#185FA7");
        private static readonly Palette Dark = new("#92A5B9", "#EF9487", "#8DBDFF");
        private IReadOnlyList<DrawnEdge> _links = [];
        private DependencyEdgePlacement? _highlight;

        internal DependencyArrowSurface()
        {
            IsHitTestVisible = false;
            ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        }

        internal DependencyEdgePlacement? Highlight
        {
            get => _highlight;
            set
            {
                if (ReferenceEquals(_highlight, value)) return;
                _highlight = value;
                InvalidateVisual();
            }
        }

        internal void Update(IReadOnlyList<DependencyEdgePlacement> placements, Size size)
        {
            Width = size.Width;
            Height = size.Height;
            _links = placements.Select(CreateGeometry).ToArray();
            Highlight = null;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var palette = ActualThemeVariant == ThemeVariant.Dark ? Dark : Light;
            DrawnEdge? highlighted = null;
            foreach (var link in _links)
            {
                if (ReferenceEquals(link.Placement, _highlight)) highlighted = link;
                else Draw(context, palette, link, false);
            }
            if (highlighted is not null) Draw(context, palette, highlighted, true);
        }

        internal DependencyEdgePlacement? Find(Point position)
        {
            const double HitRadiusSquared = 36;
            DependencyEdgePlacement? nearest = null;
            double distance = HitRadiusSquared;
            foreach (var link in _links)
            {
                var next = ClosestPoint(link.Placement.Route, position);
                Vector offset = position - next;
                double found = offset.SquaredLength;
                if (found >= distance) continue;
                nearest = link.Placement;
                distance = found;
            }
            return nearest;
        }

        private static void Draw(DrawingContext context, Palette palette, DrawnEdge link, bool highlighted)
        {
            bool verified = link.Placement.Edge.IsVerified;
            IBrush brush = highlighted ? palette.Highlight : verified ? palette.Regular : palette.Error;
            var pen = new Pen(brush, highlighted ? 2.4 : 1.25, verified ? null : DashStyle.Dash);
            context.DrawGeometry(null, pen, link.Line);
            context.DrawGeometry(brush, null, link.Arrowhead);
            if (link.Leader is { } leader)
                context.DrawLine(pen, leader, link.Placement.Button.Center);
        }

        private static DrawnEdge CreateGeometry(DependencyEdgePlacement placement)
        {
            var route = placement.Route;
            var body = new StreamGeometry();
            using (var path = body.Open())
            {
                path.BeginFigure(route[0], false);
                foreach (var point in route.Skip(1))
                    path.LineTo(point);
                path.EndFigure(false);
            }

            Point end = route[^1];
            Vector stem = end - route[^2];
            double length = stem.Length;
            if (length == 0)
            {
                stem = new Vector(1, 0);
                length = 1;
            }
            var forward = stem / length;
            var normal = new Vector(-forward.Y, forward.X);
            var origin = end - forward * 8;
            var arrow = new StreamGeometry();
            using (var path = arrow.Open())
            {
                path.BeginFigure(end, true);
                path.LineTo(origin + normal * 3.5);
                path.LineTo(origin - normal * 3.5);
                path.EndFigure(true);
            }

            var attached = ClosestPoint(route, placement.Button.Center);
            Vector offset = attached - placement.Button.Center;
            Point? leader = offset.Length > 9 ? attached : null;
            return new DrawnEdge(placement, body, arrow, leader);
        }

        private static Point ClosestPoint(IReadOnlyList<Point> points, Point position)
        {
            Point nearest = points[0];
            double distance = double.MaxValue;
            for (int index = 0; index < points.Count - 1; index++)
            {
                var start = points[index];
                Vector segment = points[index + 1] - start;
                if (segment.SquaredLength == 0) continue;
                var relative = position - start;
                double fraction = Math.Clamp((relative.X * segment.X + relative.Y * segment.Y) / segment.SquaredLength, 0, 1);
                Point projection = start + segment * fraction;
                Vector offset = position - projection;
                double length = offset.SquaredLength;
                if (length >= distance) continue;
                nearest = projection;
                distance = length;
            }
            return nearest;
        }

        private sealed record DrawnEdge(DependencyEdgePlacement Placement, Geometry Line, Geometry Arrowhead, Point? Leader);

        private sealed class Palette(string regular, string error, string highlight)
        {
            internal IBrush Regular { get; } = SolidColorBrush.Parse(regular);
            internal IBrush Error { get; } = SolidColorBrush.Parse(error);
            internal IBrush Highlight { get; } = SolidColorBrush.Parse(highlight);
        }
    }
}
