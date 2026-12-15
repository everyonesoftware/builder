using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;

namespace Builder.Windows;

// Keep the native submenu's hover, arrow navigation, placement fallback and dismissal.
// The main hit area also invokes the picker, unlike a normal submenu header.
public sealed class RecentPickerMenuItem : MenuItem
{
    private FrameworkElement? action;
    private Button? chevron;
    private bool pressed;

    public override void OnApplyTemplate()
    {
        if (chevron is not null) chevron.Click -= OpenRecent;
        base.OnApplyTemplate();
        action = GetTemplateChild("PART_PickerAction") as FrameworkElement;
        chevron = GetTemplateChild("PART_RecentChevron") as Button;
        if (chevron is not null) chevron.Click += OpenRecent;
    }

    private void OpenRecent(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        // Clicking an already-hovered chevron must keep its flyout open.
        SetCurrentValue(IsSubmenuOpenProperty, true);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        pressed = !e.Handled && HitsPicker(e);
        if (pressed) e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!e.Handled && pressed && HitsPicker(e))
        {
            e.Handled = true;
            OnClick();
        }
        pressed = false;
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        pressed = false;
        base.OnMouseLeave(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && IsKeyboardFocused && e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            OnClick();
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnClick()
    {
        base.OnClick();
        // WPF's normal menu dismissal only handles leaf roles. This is a header
        // even when invoked as a picker, so dismiss before the queued command runs.
        if (ItemsControlFromItemContainer(this) is MenuItem parent)
            parent.IsSubmenuOpen = false;
    }

    private bool HitsPicker(MouseEventArgs e) => action is not null &&
        new Rect(action.RenderSize).Contains(e.GetPosition(action));

    protected override AutomationPeer OnCreateAutomationPeer() => new PickerPeer(this);

    private sealed class PickerPeer(RecentPickerMenuItem owner) : MenuItemAutomationPeer(owner), IInvokeProvider
    {
        protected override List<AutomationPeer>? GetChildrenCore()
        {
            var children = base.GetChildrenCore();
            // An expanded MenuItem exposes its recent entries instead of its template children.
            if (owner.chevron is not null && CreatePeerForElement(owner.chevron) is { } button)
            {
                children ??= [];
                if (!children.Contains(button)) children.Insert(0, button);
            }
            return children;
        }

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        void IInvokeProvider.Invoke()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            _ = owner.Dispatcher.InvokeAsync(owner.OnClick);
        }
    }
}
