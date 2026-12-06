using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace y2akio.Helpers;

/// <summary>
/// Attached property for a Grid whose children sit side by side (one per column, row 0):
/// when the Grid gets narrower than <c>StackBelow</c> DIPs, the children are stacked
/// vertically in a single full-width column; when it widens again the original layout returns.
/// <code>&lt;Grid helpers:ResponsiveLayout.StackBelow="720"&gt;</code>
/// </summary>
public static class ResponsiveLayout
{
    private const double StackedRowSpacing = 16;

    public static readonly DependencyProperty StackBelowProperty =
        DependencyProperty.RegisterAttached("StackBelow", typeof(double), typeof(ResponsiveLayout),
            new PropertyMetadata(0d, OnStackBelowChanged));

    public static double GetStackBelow(Grid grid) => (double)grid.GetValue(StackBelowProperty);
    public static void SetStackBelow(Grid grid, double value) => grid.SetValue(StackBelowProperty, value);

    // Per-grid snapshot of the wide layout, taken the first time it switches to stacked.
    private sealed class WideLayout
    {
        public required List<GridLength> ColumnWidths { get; init; }
        public required double ColumnSpacing { get; init; }
        public required double RowSpacing { get; init; }
        public required Dictionary<FrameworkElement, int> Columns { get; init; }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Grid, WideLayout> Saved = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Grid, object> Stacked = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Grid, System.EventHandler<object>> Hooks = new();

    /// <summary>
    /// The width the parent offered this element in the last measure pass. Unlike ActualWidth this is
    /// not inflated when the content overflows: an overflowing element is arranged at its desired size
    /// and clipped, so its ActualWidth never drops below the content width and can't drive a reflow.
    /// Returns 0 when unknown (not measured yet / collapsed).
    /// </summary>
    public static double AvailableWidth(FrameworkElement element)
    {
        var width = Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetAvailableSize(element).Width
                    - element.Margin.Left - element.Margin.Right;
        return double.IsFinite(width) && width > 0 ? width : 0;
    }

    private static void OnStackBelowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Grid grid || Hooks.TryGetValue(grid, out _)) return;

        // LayoutUpdated has no sender in WinUI, so each grid gets its own closure.
        // It's only attached while the grid is in the tree, so pages can be collected.
        System.EventHandler<object> onLayout = (_, _) => Apply(grid, AvailableWidth(grid));
        Hooks.Add(grid, onLayout);
        grid.Loaded   += (_, _) => { grid.LayoutUpdated -= onLayout; grid.LayoutUpdated += onLayout; };
        grid.Unloaded += (_, _) => grid.LayoutUpdated -= onLayout;
    }

    private static void Apply(Grid grid, double width)
    {
        if (width <= 0) return;
        var stack = width < GetStackBelow(grid);
        var isStacked = Stacked.TryGetValue(grid, out _);
        if (stack == isStacked) return;

        var children = grid.Children.OfType<FrameworkElement>().ToList();

        if (stack)
        {
            if (!Saved.TryGetValue(grid, out _))
            {
                Saved.Add(grid, new WideLayout
                {
                    ColumnWidths  = grid.ColumnDefinitions.Select(c => c.Width).ToList(),
                    ColumnSpacing = grid.ColumnSpacing,
                    RowSpacing    = grid.RowSpacing,
                    Columns       = children.ToDictionary(c => c, Grid.GetColumn),
                });
            }

            // One star column takes all the width; the rest collapse to 0.
            for (var i = 0; i < grid.ColumnDefinitions.Count; i++)
                grid.ColumnDefinitions[i].Width = i == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            grid.ColumnSpacing = 0;
            grid.RowSpacing = StackedRowSpacing;

            // Children keep their left-to-right order, top to bottom.
            var ordered = children.OrderBy(Grid.GetColumn).ToList();
            grid.RowDefinitions.Clear();
            for (var i = 0; i < ordered.Count; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(ordered[i], i);
                Grid.SetColumn(ordered[i], 0);
            }
            Stacked.Add(grid, new object());
        }
        else if (Saved.TryGetValue(grid, out var wide))
        {
            for (var i = 0; i < grid.ColumnDefinitions.Count && i < wide.ColumnWidths.Count; i++)
                grid.ColumnDefinitions[i].Width = wide.ColumnWidths[i];
            grid.ColumnSpacing = wide.ColumnSpacing;
            grid.RowSpacing = wide.RowSpacing;
            grid.RowDefinitions.Clear();
            foreach (var child in children)
            {
                Grid.SetRow(child, 0);
                if (wide.Columns.TryGetValue(child, out var col)) Grid.SetColumn(child, col);
            }
            Stacked.Remove(grid);
        }
    }
}
