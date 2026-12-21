using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace AdeapEditor.Desktop;

public sealed class WorkflowDiagram : Panel
{
    public static readonly StyledProperty<EditorWorkflowGraph?> GraphProperty =
        AvaloniaProperty.Register<WorkflowDiagram, EditorWorkflowGraph?>(nameof(Graph));
    public static readonly StyledProperty<IBrush?> CardBackgroundProperty =
        AvaloniaProperty.Register<WorkflowDiagram, IBrush?>(nameof(CardBackground));
    public static readonly StyledProperty<IBrush?> CardBorderProperty =
        AvaloniaProperty.Register<WorkflowDiagram, IBrush?>(nameof(CardBorder));
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<WorkflowDiagram, IBrush?>(nameof(Foreground));
    public static readonly StyledProperty<IBrush?> ConnectorBrushProperty =
        AvaloniaProperty.Register<WorkflowDiagram, IBrush?>(nameof(ConnectorBrush));

    private const double ColumnGap = 16;
    private const double RowGap = 36;
    private const double MarginSize = 5;
    private const double LaneWidth = 24;
    private readonly List<WorkflowCard> _cards = [];
    private readonly List<Connector> _connectors = [];
    private readonly HashSet<string> _inlineOutcomeConditions = new(StringComparer.Ordinal);
    private readonly ConnectorLayer _connectorLayer;
    private readonly Cursor _sourceCursor = new(StandardCursorType.Hand);

    public WorkflowDiagram()
    {
        _connectorLayer = new ConnectorLayer(this) { IsHitTestVisible = false };
        ActualThemeVariantChanged += (_, _) =>
        {
            StyleCards();
            _connectorLayer.InvalidateVisual();
        };
    }

    public EditorWorkflowGraph? Graph
    {
        get => GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public IBrush? CardBackground
    {
        get => GetValue(CardBackgroundProperty);
        set => SetValue(CardBackgroundProperty, value);
    }

    public IBrush? CardBorder
    {
        get => GetValue(CardBorderProperty);
        set => SetValue(CardBorderProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public IBrush? ConnectorBrush
    {
        get => GetValue(ConnectorBrushProperty);
        set => SetValue(ConnectorBrushProperty, value);
    }

    internal event Action<EditorWorkflowNode>? SourceRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GraphProperty)
        {
            BuildCards();
            InvalidateMeasure();
            _connectorLayer?.InvalidateVisual();
        }
        else if (change.Property == CardBackgroundProperty || change.Property == CardBorderProperty ||
                 change.Property == ForegroundProperty || change.Property == ConnectorBrushProperty)
        {
            StyleCards();
            _connectorLayer?.InvalidateVisual();
        }
    }

    private void BuildCards()
    {
        Children.Clear();
        _cards.Clear();
        _connectors.Clear();
        _inlineOutcomeConditions.Clear();
        if (Graph is not { } graph)
            return;

        var incoming = graph.Edges.Where(edge => !edge.IsReturn).ToLookup(edge => edge.ToId, StringComparer.Ordinal);
        Children.Add(_connectorLayer);
        foreach (EditorWorkflowNode node in graph.Nodes)
        {
            string detailText = node.Detail;
            if (node.Kind is "rework" or "stop")
            {
                string[] labels = incoming[node.Id].Select(edge => edge.Label).Distinct(StringComparer.Ordinal).ToArray();
                if (labels is [string condition] && condition.Length != 0)
                {
                    _inlineOutcomeConditions.Add(node.Id);
                    detailText = detailText.Length == 0 ? condition : condition + "\n" + detailText;
                }
            }
            var title = new TextBlock
            {
                Text = node.Title,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                TextDecorations = node.SourceLocation is null ? null : TextDecorations.Underline,
            };
            var detail = new TextBlock
            {
                Text = detailText,
                FontSize = 12,
                MaxLines = 3,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsVisible = !string.IsNullOrWhiteSpace(detailText),
                Opacity = 0.82,
            };
            var texts = new StackPanel { Spacing = 3, Children = { title, detail } };
            Grid.SetColumn(texts, 1);
            var rail = new Border { CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 2) };
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("3,*"),
                ColumnSpacing = 8,
                Children = { rail, texts },
            };
            Control surface = CreateCardSurface(node, content);
            AutomationProperties.SetName(surface, detail.IsVisible ? node.Title + " " + detailText : node.Title);
            if (detail.IsVisible)
                ToolTip.SetTip(surface, detailText);
            Children.Add(surface);
            _cards.Add(new WorkflowCard(node, surface, rail, title, detail));
        }
        StyleCards();
    }

    private Control CreateCardSurface(EditorWorkflowNode node, Grid content)
    {
        var borderThickness = new Thickness(1);
        var cornerRadius = new CornerRadius(6);
        var padding = new Thickness(9, 6);
        if (node.SourceLocation is null)
            return new Border { Child = content, BorderThickness = borderThickness, CornerRadius = cornerRadius, Padding = padding, Tag = node };

        var button = new Button
        {
            Content = content,
            BorderThickness = borderThickness,
            CornerRadius = cornerRadius,
            Padding = padding,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Cursor = _sourceCursor,
            Tag = node,
        };
        button.Classes.Add("workflowSourceNode");
        button.Click += (_, _) => SourceRequested?.Invoke(node);
        return button;
    }

    private void StyleCards()
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        foreach (WorkflowCard card in _cards)
        {
            if (card.Surface is Button source)
            {
                source.Background = CardBackground;
                source.BorderBrush = CardBorder;
            }
            else if (card.Surface is Border display)
            {
                display.Background = CardBackground;
                display.BorderBrush = CardBorder;
            }
            card.Title.Foreground = Foreground;
            card.Detail.Foreground = Foreground;
            card.Rail.Background = card.Node.Kind switch
            {
                "submission" => Brush.Parse(dark ? "#72BD9D" : "#277655"),
                "rework" or "stop" => Brush.Parse(dark ? "#D6AB6E" : "#9A621D"),
                "review" or "public-check" => Brush.Parse(dark ? "#ABABE9" : "#604B9D"),
                _ => Brush.Parse(dark ? "#8BB7E8" : "#356C9E"),
            };
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_cards.Count == 0)
            return default;

        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 620;
        if (width == 0)
            return default;
        double side = Math.Min(LaneWidth, width / 8);
        double available = width - side * 2;
        int maxColumns = Math.Max(1, (int)((available + ColumnGap) / (112 + ColumnGap)));
        int row = 0;
        double top = MarginSize;

        foreach (var stage in _cards.GroupBy(card => card.Node.Stage).OrderBy(group => group.Key))
        {
            foreach (WorkflowCard[] cards in stage.Chunk(maxColumns))
            {
                double cardWidth = Math.Min(410, (available - ColumnGap * (cards.Length - 1)) / cards.Length);
                double groupWidth = cardWidth * cards.Length + ColumnGap * (cards.Length - 1);
                double x = (width - groupWidth) / 2;
                double height = 0;
                foreach (WorkflowCard card in cards)
                {
                    card.Surface.Measure(new Size(cardWidth, double.PositiveInfinity));
                    height = Math.Max(height, card.Surface.DesiredSize.Height);
                }
                foreach (WorkflowCard card in cards)
                {
                    card.Bounds = new Rect(x, top, cardWidth, height);
                    card.Row = row;
                    x += cardWidth + ColumnGap;
                }
                top += height + RowGap;
                row++;
            }
        }

        BuildConnectors(width, side);
        double bottom = _connectors.Count == 0 ? top - RowGap : Math.Max(top - RowGap,
            _connectors.Max(connector => connector.Route.Max(point => point.Y)));
        var measured = new Size(width, bottom + MarginSize);
        _connectorLayer.Measure(measured);
        return measured;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count > 0)
            _connectorLayer.Arrange(new Rect(finalSize));
        foreach (WorkflowCard card in _cards)
            card.Surface.Arrange(card.Bounds);
        _connectorLayer.InvalidateVisual();
        return finalSize;
    }

    private void BuildConnectors(double width, double side)
    {
        _connectors.Clear();
        if (Graph is not { } graph)
            return;

        var cards = _cards.ToDictionary(card => card.Node.Id, StringComparer.Ordinal);
        foreach (EditorWorkflowEdge edge in graph.Edges)
        {
            if (!cards.TryGetValue(edge.FromId, out var from) || !cards.TryGetValue(edge.ToId, out var to) || from == to)
                continue;

            var source = from.Bounds;
            var destination = to.Bounds;
            string label = !edge.IsReturn && _inlineOutcomeConditions.Contains(edge.ToId) ? "" : edge.Label;
            Point end;
            if (edge.IsReturn || to.Row < from.Row)
            {
                double lane = side * 0.35;
                var start = new Point(source.Center.X, source.Bottom);
                double afterSource = source.Bottom + 12;
                double beforeTarget = Math.Max(2, destination.Top - 8);
                end = new Point(destination.Left + destination.Width * 0.28, destination.Top);
                _connectors.Add(new Connector([start, new Point(start.X, afterSource), new Point(lane, afterSource),
                    new Point(lane, beforeTarget), new Point(end.X, beforeTarget), end],
                    label, new Point(lane + 4, beforeTarget - 15), false, true));
            }
            else if (to.Row > from.Row + 1)
            {
                // Reserve the right-side lane for a branch bypassing an intervening card.
                double lane = width - side * 0.38;
                var start = new Point(source.Right, source.Top + source.Height * 0.69);
                end = new Point(destination.Left + destination.Width * 0.74, destination.Top);
                double beforeTarget = destination.Top - 7;
                _connectors.Add(new Connector([start, new Point(lane, start.Y), new Point(lane, beforeTarget),
                    new Point(end.X, beforeTarget), end],
                    label, new Point(end.X, beforeTarget - 15), true, false));
            }
            else if (to.Row == from.Row)
            {
                bool leftToRight = source.X < destination.X;
                var start = new Point(leftToRight ? source.Right : source.Left, source.Center.Y);
                end = new Point(leftToRight ? destination.Left : destination.Right, destination.Center.Y);
                _connectors.Add(new Connector([start, end], "", default, false, false));
            }
            else
            {
                var start = new Point(source.Center.X, source.Bottom);
                end = new Point(destination.Center.X, destination.Top);
                double elbow = start.Y + (end.Y - start.Y) * 0.42;
                _connectors.Add(new Connector([start, new Point(start.X, elbow), new Point(end.X, elbow), end],
                    label, new Point(end.X + 4, end.Y - 16), false, false));
            }
        }
    }

    private void DrawConnectors(DrawingContext context)
    {
        if (ConnectorBrush is not { } brush)
            return;

        var solid = new Pen(brush, 1.15);
        var dash = new Pen(brush, 1.15, DashStyle.Dash);
        foreach (Connector connector in _connectors)
        {
            for (int index = 1; index < connector.Route.Length; index++)
                context.DrawLine(connector.Dashed ? dash : solid, connector.Route[index - 1], connector.Route[index]);

            Point tip = connector.Route[^1];
            Vector segment = tip - connector.Route[^2];
            if (segment.Length > 0.01)
            {
                Vector direction = segment / segment.Length;
                Vector normal = new(-direction.Y, direction.X);
                context.DrawLine(solid, tip, tip - direction * 6 + normal * 3);
                context.DrawLine(solid, tip, tip - direction * 6 - normal * 3);
            }

            if (connector.Label.Length == 0)
                continue;
            var label = new FormattedText(connector.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 11, Foreground ?? brush);
            double x = connector.EndAligned ? connector.LabelAnchor.X - label.Width : connector.LabelAnchor.X;
            x = Math.Clamp(x, 0, Math.Max(0, Bounds.Width - label.Width));
            context.DrawText(label, new Point(x, Math.Max(0, connector.LabelAnchor.Y)));
        }
    }

    private sealed record Connector(Point[] Route, string Label, Point LabelAnchor, bool EndAligned, bool Dashed);

    private sealed class ConnectorLayer(WorkflowDiagram owner) : Control
    {
        public override void Render(DrawingContext context)
        {
            base.Render(context);
            owner.DrawConnectors(context);
        }
    }

    private sealed record WorkflowCard(EditorWorkflowNode Node, Control Surface, Border Rail, TextBlock Title, TextBlock Detail)
    {
        public Rect Bounds { get; set; }
        public int Row { get; set; }
    }
}
