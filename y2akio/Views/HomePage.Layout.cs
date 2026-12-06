using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace y2akio.Views;

/// <summary>Narrow-window rearrangements for HomePage rows that can't simply stack (see ResponsiveLayout).</summary>
public sealed partial class HomePage
{
    private const double GalleryHeaderNarrowWidth = 480;
    private const double GalleryFooterNarrowWidth = 640;

    private bool? _galleryHeaderNarrow;
    private bool? _galleryFooterNarrow;

    // Widths come from ResponsiveLayout.AvailableWidth, not ActualWidth/SizeChanged: an overflowing
    // grid reports its content width as ActualWidth, so it would never notice it got too narrow.
    // LayoutUpdated is only hooked while the page is loaded so a navigated-away page can be collected.
    private void InitResponsiveGallery()
    {
        Loaded += (_, _) =>
        {
            GalleryHeaderGrid.LayoutUpdated -= GalleryHeaderGrid_LayoutUpdated;
            GalleryHeaderGrid.LayoutUpdated += GalleryHeaderGrid_LayoutUpdated;
            GalleryFooterGrid.LayoutUpdated -= GalleryFooterGrid_LayoutUpdated;
            GalleryFooterGrid.LayoutUpdated += GalleryFooterGrid_LayoutUpdated;
        };
        Unloaded += (_, _) =>
        {
            GalleryHeaderGrid.LayoutUpdated -= GalleryHeaderGrid_LayoutUpdated;
            GalleryFooterGrid.LayoutUpdated -= GalleryFooterGrid_LayoutUpdated;
        };
    }

    /// <summary>Narrow: Select all / Deselect all drop below the post title.</summary>
    private void GalleryHeaderGrid_LayoutUpdated(object? sender, object e)
    {
        var width = y2akio.Helpers.ResponsiveLayout.AvailableWidth(GalleryHeaderGrid);
        if (width <= 0) return;
        var narrow = width < GalleryHeaderNarrowWidth;
        if (narrow == _galleryHeaderNarrow) return;
        _galleryHeaderNarrow = narrow;

        var grid = GalleryHeaderGrid;
        grid.RowDefinitions.Clear();
        if (narrow)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(GalleryHeaderActions, row: 1, col: 1, span: 2);
            GalleryHeaderActions.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            Place(GalleryHeaderActions, row: 0, col: 2, span: 1);
            GalleryHeaderActions.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
    }

    /// <summary>
    /// Wide:   [folder ............] [save mode] [Download All] [Download Selected]
    /// Narrow: [folder ..............................]
    ///         [save mode ...........................]
    ///         [Download All ...] [Download Selected ]
    /// </summary>
    private void GalleryFooterGrid_LayoutUpdated(object? sender, object e)
    {
        var width = y2akio.Helpers.ResponsiveLayout.AvailableWidth(GalleryFooterGrid);
        if (width <= 0) return;
        var narrow = width < GalleryFooterNarrowWidth;
        if (narrow == _galleryFooterNarrow) return;
        _galleryFooterNarrow = narrow;

        var grid = GalleryFooterGrid;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();

        if (narrow)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < 3; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Place(ChooseGalleryFolderButton,     row: 0, col: 0, span: 2);
            Place(GallerySaveModeComboBox,       row: 1, col: 0, span: 2);
            Place(GalleryDownloadAllButton,      row: 2, col: 0, span: 1);
            Place(GalleryDownloadSelectedButton, row: 2, col: 1, span: 1);

            SetFooterSizing(stretch: true);
        }
        else
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < 3; i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Place(ChooseGalleryFolderButton,     row: 0, col: 0, span: 1);
            Place(GallerySaveModeComboBox,       row: 0, col: 1, span: 1);
            Place(GalleryDownloadAllButton,      row: 0, col: 2, span: 1);
            Place(GalleryDownloadSelectedButton, row: 0, col: 3, span: 1);

            SetFooterSizing(stretch: false);
        }
    }

    private void SetFooterSizing(bool stretch)
    {
        var align = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        GallerySaveModeComboBox.HorizontalAlignment       = align;
        GalleryDownloadAllButton.HorizontalAlignment      = align;
        GalleryDownloadSelectedButton.HorizontalAlignment = align;

        GallerySaveModeComboBox.MinWidth       = stretch ? 0 : 170;
        GalleryDownloadAllButton.MinWidth      = stretch ? 0 : 130;
        GalleryDownloadSelectedButton.MinWidth = stretch ? 0 : 170;
    }

    private static void Place(FrameworkElement element, int row, int col, int span)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, col);
        Grid.SetColumnSpan(element, span);
    }
}
