using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace AdeapEditor.Desktop;

internal readonly record struct EditorLineMarker(int Start, int Count, IBrush Brush);

public sealed class ProtocolJsonEditor : TextEditor
{
    public static readonly DirectProperty<ProtocolJsonEditor, string> TextProperty =
        AvaloniaProperty.RegisterDirect<ProtocolJsonEditor, string>(
            nameof(Text), editor => editor.Text, (editor, text) => editor.Text = text,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<EditorOutlineItem>?> SectionsProperty =
        AvaloniaProperty.Register<ProtocolJsonEditor, IReadOnlyList<EditorOutlineItem>?>(nameof(Sections));
    public static readonly StyledProperty<IReadOnlyList<EditorReferenceLink>?> LinkSpansProperty =
        AvaloniaProperty.Register<ProtocolJsonEditor, IReadOnlyList<EditorReferenceLink>?>(nameof(LinkSpans));

    private static readonly IReadOnlyDictionary<string, SectionColors> Palette = new Dictionary<string, SectionColors>
    {
        ["Identity"] = new("#5B6A86"),
        ["Capability"] = new("#3268C2"),
        ["Model"] = new("#7D48B1"),
        ["Prompt"] = new("#AA6524"),
        ["Tools"] = new("#148177"),
        ["Parameters"] = new("#366C5A"),
        ["Members"] = new("#A65087"),
        ["Policy"] = new("#AE4D54"),
        ["Version"] = new("#4B63AE"),
        ["Evidence"] = new("#805A41"),
    };

    private readonly JsonColorizer _colorizer = new();
    private readonly SectionRenderer _sectionRenderer;
    private string _text = "";
    private bool _loading;
    private IReadOnlyList<EditorLineMarker> _lineMarkers = [];

    protected override Type StyleKeyOverride => typeof(TextEditor);

    public ProtocolJsonEditor()
    {
        ShowLineNumbers = true;
        WordWrap = false;
        Options.ConvertTabsToSpaces = true;
        Options.IndentationSize = 2;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        Options.AllowScrollBelowDocument = false;
        Options.HighlightCurrentLine = true;

        var view = TextArea.TextView;
        view.LineTransformers.Add(_colorizer);
        _sectionRenderer = new SectionRenderer(this);
        view.BackgroundRenderers.Add(_sectionRenderer);
        TextChanged += (_, _) =>
        {
            if (!_loading) SetAndRaise(TextProperty, ref _text, base.Text);
        };
        AddHandler(PointerPressedEvent, OnLinkPressed, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) => UpdateTheme();
        UpdateTheme();
    }

    // External text is a new baseline. Editor-originated changes keep the current document and undo history.
    public new string Text
    {
        get => _text;
        set
        {
            value ??= "";
            if (string.Equals(_text, value, StringComparison.Ordinal)) return;
            _loading = true;
            try
            {
                Document = new TextDocument(value);
                SetAndRaise(TextProperty, ref _text, value);
            }
            finally { _loading = false; }
        }
    }

    public IReadOnlyList<EditorOutlineItem>? Sections
    {
        get => GetValue(SectionsProperty);
        set => SetValue(SectionsProperty, value);
    }

    public IReadOnlyList<EditorReferenceLink>? LinkSpans
    {
        get => GetValue(LinkSpansProperty);
        set => SetValue(LinkSpansProperty, value);
    }

    internal event Action<EditorReferenceLink>? ReferenceClicked;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SectionsProperty)
            TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        else if (change.Property == LinkSpansProperty)
        {
            _colorizer.Links = LinkSpans ?? [];
            TextArea.TextView.Redraw();
        }
    }

    private void OnLinkPressed(object? sender, PointerPressedEventArgs args)
    {
        if (ReferenceClicked is null || LinkSpans is not { Count: > 0 } links ||
            (args.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 && !IsReadOnly ||
            args.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        var view = TextArea.TextView;
        var pointer = args.GetPosition(view);
        if (!new Rect(view.Bounds.Size).Contains(pointer) ||
            view.GetPositionFloor(pointer + view.ScrollOffset) is not { } position || position.IsAtEndOfLine)
            return;

        int offset = Document.GetOffset(position.Location);
        foreach (var link in links)
        {
            if (!link.CanFollow || offset < link.Offset || offset >= link.Offset + link.Length) continue;
            args.Handled = true;
            ReferenceClicked(link);
            return;
        }
    }

    public void Reveal(int offset, int length, bool takeFocus = true)
    {
        int start = Math.Clamp(offset, 0, Document.TextLength);
        int count = Math.Clamp(length, 0, Document.TextLength - start);
        if (takeFocus) TextArea.Focus();
        Select(start, count);
        var location = Document.GetLocation(start);
        ScrollTo(location.Line, location.Column);
    }

    internal static IBrush GetSectionBrush(string categoryKey) => Colors(categoryKey).Accent;

    internal void SetLineMarkers(IReadOnlyList<EditorLineMarker> markers)
    {
        _lineMarkers = markers;
        TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    private static SectionColors Colors(string categoryKey) =>
        Palette.TryGetValue(categoryKey, out SectionColors? colors) ? colors : Palette["Identity"];

    private void UpdateTheme()
    {
        _colorizer.Dark = ActualThemeVariant == ThemeVariant.Dark;
        TextArea.TextView.Redraw();
    }

    private sealed class SectionColors
    {
        public SectionColors(string value)
        {
            Color color = Color.Parse(value);
            Accent = new SolidColorBrush(color);
            Tint = new SolidColorBrush(Color.FromArgb(24, color.R, color.G, color.B));
        }

        public IBrush Accent { get; }
        public IBrush Tint { get; }
    }

    private sealed class SectionRenderer(ProtocolJsonEditor owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView view, DrawingContext context)
        {
            if (!view.VisualLinesValid) return;
            IReadOnlyList<EditorOutlineItem> sections = owner.Sections ?? [];
            foreach (VisualLine line in view.VisualLines)
            {
                int start = line.FirstDocumentLine.Offset;
                int end = line.LastDocumentLine.EndOffset;
                EditorOutlineItem? best = null;
                foreach (EditorOutlineItem section in sections)
                {
                    if (section.Offset > end || section.EndOffset <= start) continue;
                    if (best is null || section.Level > best.Level) best = section;
                }
                IBrush? fill = best is null ? null : Colors(best.CategoryKey).Tint;
                int number = line.FirstDocumentLine.LineNumber;
                foreach (EditorLineMarker marker in owner._lineMarkers)
                {
                    if (number < marker.Start || number >= marker.Start + marker.Count) continue;
                    fill = marker.Brush;
                    break;
                }
                if (fill is null) continue;
                double y = line.VisualTop - view.ScrollOffset.Y;
                context.DrawRectangle(fill, null, new Rect(0, y, view.Bounds.Width, line.Height));
            }
        }
    }

    private sealed class JsonColorizer : DocumentColorizingTransformer
    {
        private const int MaxHighlightedLineLength = 32768;
        private static readonly IBrush LightKey = Brush.Parse("#174C91");
        private static readonly IBrush LightString = Brush.Parse("#884018");
        private static readonly IBrush LightNumber = Brush.Parse("#167456");
        private static readonly IBrush LightLiteral = Brush.Parse("#8046A8");
        private static readonly IBrush DarkKey = Brush.Parse("#9CDCFE");
        private static readonly IBrush DarkString = Brush.Parse("#EAB28D");
        private static readonly IBrush DarkNumber = Brush.Parse("#B9D9A3");
        private static readonly IBrush DarkLiteral = Brush.Parse("#D9AAFE");
        private static readonly IBrush LightLink = Brush.Parse("#174C91");
        private static readonly IBrush DarkLink = Brush.Parse("#8DC8FF");

        internal bool Dark { get; set; }
        internal IReadOnlyList<EditorReferenceLink> Links { get; set; } = [];

        protected override void ColorizeLine(DocumentLine line)
        {
            if (line.Length == 0) return;
            string text = CurrentContext.Document.GetText(line.Offset, Math.Min(line.Length, MaxHighlightedLineLength));
            int offset = line.Offset;
            for (int index = 0; index < text.Length;)
            {
                int start = index;
                char first = text[index++];
                if (first == '"')
                {
                    while (index < text.Length)
                    {
                        char next = text[index++];
                        if (next == '"') break;
                        if (next == '\\' && index < text.Length) index++;
                    }
                    int tail = index;
                    while (tail < text.Length && char.IsWhiteSpace(text[tail])) tail++;
                    bool key = tail < text.Length && text[tail] == ':';
                    Colorize(offset + start, offset + index, Dark ? (key ? DarkKey : DarkString) : (key ? LightKey : LightString));
                }
                else if (char.IsAsciiDigit(first) || first == '-' && index < text.Length && char.IsAsciiDigit(text[index]))
                {
                    while (index < text.Length && (char.IsAsciiDigit(text[index]) || text[index] is '.' or 'e' or 'E' or '+' or '-'))
                        index++;
                    Colorize(offset + start, offset + index, Dark ? DarkNumber : LightNumber);
                }
                else if (char.IsAsciiLetter(first))
                {
                    while (index < text.Length && char.IsAsciiLetter(text[index])) index++;
                    if (text.AsSpan(start, index - start) is "true" or "false" or "null")
                        Colorize(offset + start, offset + index, Dark ? DarkLiteral : LightLiteral);
                }
            }
            foreach (var link in Links)
            {
                if (!link.CanFollow || link.Offset < offset || link.Offset + link.Length > line.EndOffset) continue;
                ChangeLinePart(link.Offset, link.Offset + link.Length, element =>
                {
                    element.TextRunProperties.SetForegroundBrush(Dark ? DarkLink : LightLink);
                    element.TextRunProperties.SetTextDecorations(TextDecorations.Underline);
                });
            }
        }

        private void Colorize(int start, int end, IBrush brush) =>
            ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
    }
}
