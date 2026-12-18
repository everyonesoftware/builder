using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Navigation;
using System.Windows.Threading;

namespace Builder.Windows.Extensions;

// A Popup (rather than a ToolTip) allows the pointer to enter and click the link.
internal sealed class DocumentationHover(TextViewport owner, Action<Uri> navigate)
{
    private readonly DispatcherTimer timer = new();
    private Popup? popup;
    private Window? window;
    private DocumentationSpan? target;
    private DocumentationSpan? popupSpan;
    private int? sourceOffset;
    private CancellationTokenSource? request;
    private Point anchor;

    internal void Move(Point point)
    {
        var hit = owner.DocumentationAt(point);
        var offset = hit is null && owner.RequestHover is not null && owner.WarningAt(point) is null ? owner.SourceOffsetAt(point) : null;
        if (target == hit && (sourceOffset == offset || popup is not null && target is null && offset is { } position &&
            popupSpan is { } span && position >= span.Start && position - span.Start < span.Length))
        {
            if (popup is not null) timer.Stop();
            return;
        }
        if (popup is not null)
        {
            // Allow time to cross the gap from source to popup; don't restart on every mouse move.
            Leave();
            return;
        }
        Clear();
        if (hit is null && offset is null) return;
        target = hit;
        sourceOffset = offset;
        anchor = point;
        window = Window.GetWindow(owner);
        if (window is not null)
        {
            window.Deactivated += Dismiss;
            window.LocationChanged += Dismiss;
            window.SizeChanged += Dismiss;
        }
        Start(TimeSpan.FromMilliseconds(500), () => _ = ShowAsync());
    }

    internal void Leave()
    {
        if (popup is null) Clear();
        else if (!timer.IsEnabled) Start(TimeSpan.FromMilliseconds(350), () =>
        {
            if (popup?.Child.IsMouseOver == true) return;
            Clear();
            if (owner.IsMouseOver) Move(Mouse.GetPosition(owner));
        });
    }

    internal void Clear()
    {
        timer.Stop();
        timer.Tick -= Tick;
        whenElapsed = null;
        target = null;
        sourceOffset = null;
        popupSpan = null;
        request?.Cancel();
        request = null;
        if (window is not null)
        {
            window.Deactivated -= Dismiss;
            window.LocationChanged -= Dismiss;
            window.SizeChanged -= Dismiss;
            window = null;
        }
        var previous = popup;
        popup = null;
        if (previous is not null)
        {
            previous.IsOpen = false;
            previous.Child = null;
        }
    }

    private void Dismiss(object? sender, EventArgs e) => Clear();

    private Action? whenElapsed;

    private void Start(TimeSpan delay, Action action)
    {
        timer.Stop();
        timer.Tick -= Tick;
        whenElapsed = action;
        timer.Interval = delay;
        timer.Tick += Tick;
        timer.Start();
    }

    private void Tick(object? sender, EventArgs e)
    {
        timer.Stop();
        timer.Tick -= Tick;
        var action = whenElapsed;
        whenElapsed = null;
        action?.Invoke();
    }

    private async Task ShowAsync()
    {
        if (!owner.IsVisible || !owner.IsMouseOver)
        {
            Clear();
            return;
        }
        var mouse = Mouse.GetPosition(owner);
        var hit = target;
        if (hit is null && sourceOffset is { } offset && owner.SourceOffsetAt(mouse) == offset && owner.RequestHover is { } lookup)
        {
            using var pending = new CancellationTokenSource();
            request = pending;
            try { hit = await lookup(offset, pending.Token); }
            catch (OperationCanceledException) { return; }
            finally { if (request == pending) request = null; }
            if (pending.IsCancellationRequested || !owner.IsVisible || !owner.IsMouseOver ||
                owner.SourceOffsetAt(Mouse.GetPosition(owner)) != offset) return;
        }
        else if (hit != owner.DocumentationAt(mouse)) hit = null;
        if (hit is not { } span)
        {
            Clear();
            return;
        }
        popupSpan = span;
        var content = CreateContent(span.Documentation, uri => { Clear(); navigate(uri); },
            (source, project) => { Clear(); owner.RequestDefinition(source, project); });
        content.MouseEnter += (_, _) => timer.Stop();
        content.MouseLeave += (_, _) => { if (popup?.Child == content) Leave(); };
        content.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Clear();
            e.Handled = true;
        };
        popup = new Popup
        {
            PlacementTarget = owner, Placement = PlacementMode.Bottom, StaysOpen = true,
            PlacementRectangle = new Rect(Math.Max(0, anchor.X - 12), anchor.Y - 10, 24, 22),
            Child = content,
        };
        popup.IsOpen = true;
    }

    internal static Border CreateContent(ElementDocumentation documentation, Action<Uri> navigate,
        Action<MsBuildPropertySource, string?>? openDefinition = null)
    {
        var title = new TextBlock { Text = documentation.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var stack = new StackPanel { Children = { title } };
        if (documentation.Signature is { } signature)
            stack.Children.Add(new TextBlock { Text = signature, TextWrapping = TextWrapping.Wrap,
                FontFamily = new("Cascadia Mono, Consolas"), Margin = new Thickness(0, 4, 0, 0) });
        if (documentation.Description.Length != 0)
            stack.Children.Add(new TextBlock { Text = documentation.Description, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 8) });
        if (documentation.Project is { } project)
            stack.Children.Add(new TextBlock { Text = $"Project: {System.IO.Path.GetFileName(project)}", ToolTip = project,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 4) });
        foreach (var definition in documentation.Sources ?? [])
        {
            var file = new Hyperlink(new Run($"{System.IO.Path.GetFileName(definition.Path)}:{definition.Line}")) { ToolTip = definition.Path };
            file.Click += (_, _) => openDefinition?.Invoke(definition, documentation.Project);
            stack.Children.Add(new TextBlock(file) { TextTrimming = TextTrimming.CharacterEllipsis });
            var value = definition.Value.Length == 0 ? "(empty)" : definition.Value;
            var details = (definition.InTarget ? "Assigned when target runs: " : "Declared: ") + value;
            if (definition.Condition is { } condition) details += "\nApplies if: " + condition;
            stack.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 64, ToolTip = details, Margin = new Thickness(0, 0, 0, 6) });
        }
        if (documentation.Link is { } uri)
        {
            var link = new Hyperlink(new Run($"{documentation.LinkLabel} ↗")) { NavigateUri = uri };
            link.RequestNavigate += (_, e) => { e.Handled = true; navigate(e.Uri); };
            stack.Children.Add(new TextBlock(link));
        }
        stack.SetResourceReference(TextElement.ForegroundProperty, SystemColors.WindowTextBrushKey);
        var card = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(12), MaxWidth = 340,
            Child = documentation.Sources is { Length: > 0 } || documentation.Link is null ? new ScrollViewer
            {
                MaxHeight = Math.Min(380, SystemParameters.WorkArea.Height * 0.55),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = stack,
            } : stack };
        card.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        card.SetResourceReference(Border.BorderBrushProperty, SystemColors.ActiveBorderBrushKey);
        return card;
    }
}
