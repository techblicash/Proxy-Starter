using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ProxyStarter.App.Helpers;

/// <summary>
/// Prevents nested WPF scrollable controls (such as <see cref="DataGrid"/>, <see cref="ListBox"/>,
/// and multi-line <see cref="TextBox"/>) from trapping mouse-wheel scrolling when they cannot scroll
/// further in the requested direction, forwarding the wheel event to the page's outer <see cref="ScrollViewer"/>.
/// </summary>
internal static class MouseWheelScrollHelper
{
    public static void HandlePreviewMouseWheel(
        DependencyObject hostScope,
        MouseWheelEventArgs e,
        ScrollViewer? explicitTargetScrollViewer = null)
    {
        if (e.Handled || e.Delta == 0)
        {
            return;
        }

        var innerScrollViewer = FindInnerScrollViewer(e.OriginalSource as DependencyObject, hostScope, explicitTargetScrollViewer);
        if (innerScrollViewer is not null && CanScrollInDirection(innerScrollViewer, e.Delta))
        {
            return;
        }

        var target = explicitTargetScrollViewer ?? FindScrollableAncestor(hostScope);
        if (target is null || target.ScrollableHeight <= 0)
        {
            return;
        }

        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = hostScope
        };
        target.RaiseEvent(forwarded);
    }

    internal static bool CanScrollInDirection(ScrollViewer scrollViewer, int delta)
    {
        if (scrollViewer.ScrollableHeight <= 0)
        {
            return false;
        }

        if (delta > 0)
        {
            return scrollViewer.VerticalOffset > 0.5;
        }

        if (delta < 0)
        {
            return scrollViewer.VerticalOffset < scrollViewer.ScrollableHeight - 0.5;
        }

        return false;
    }

    private static ScrollViewer? FindInnerScrollViewer(
        DependencyObject? source,
        DependencyObject boundary,
        ScrollViewer? excluded)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, boundary))
        {
            if (current is ScrollViewer scrollViewer && !ReferenceEquals(scrollViewer, excluded))
            {
                return scrollViewer;
            }

            current = GetParentObject(current);
        }

        return null;
    }

    private static ScrollViewer? FindScrollableAncestor(DependencyObject start)
    {
        var current = GetParentObject(start);
        ScrollViewer? fallback = null;

        while (current is not null)
        {
            if (current is ScrollViewer scrollViewer)
            {
                if (scrollViewer.ScrollableHeight > 0)
                {
                    return scrollViewer;
                }

                fallback ??= scrollViewer;
            }

            current = GetParentObject(current);
        }

        return fallback;
    }

    private static DependencyObject? GetParentObject(DependencyObject child)
    {
        if (child is Visual or Visual3D)
        {
            return VisualTreeHelper.GetParent(child);
        }

        return LogicalTreeHelper.GetParent(child);
    }
}
