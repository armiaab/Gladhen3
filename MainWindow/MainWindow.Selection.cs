using Gladhen3.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Collections.Generic;
using System.Linq;
using Windows.System;

namespace Gladhen3;

// Selecting pages.
//
// Normally the lists select like Explorer does: click, Ctrl+click, Shift+click, Shift+arrow
// keys and Ctrl+A are built into WinUI's Extended selection mode. Select mode instead shows a
// check box on every page, so that a single click (or tap) adds or removes a page.
public sealed partial class MainWindow
{
    private void ToggleSelectModeMenu_Click(object sender, RoutedEventArgs e)
    {
        SelectModeToggle.IsChecked = !SelectModeToggle.IsChecked;
    }

    private void SelectModeToggle_Checked(object sender, RoutedEventArgs e)
    {
        _isSelectMode = true;
        UpdateSelectMode();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSelectMode");
    }

    private void SelectModeToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        _isSelectMode = false;
        UpdateSelectMode();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusReady");
    }

    /// <summary>
    /// Switches both lists to or from select mode, keeping the pages that were selected.
    /// </summary>
    private void UpdateSelectMode()
    {
        if (!_isInitialized)
            return;

        // WinUI clears the selection when the selection mode changes, so put it back afterwards.
        var selected = ActiveView.SelectedItems.ToList();

        var mode = _isSelectMode ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Extended;
        DocumentGridView.SelectionMode = mode;
        DocumentListView.SelectionMode = mode;

        foreach (var item in selected)
            ActiveView.SelectedItems.Add(item);

        SelectModeMenuItem.Text = _isSelectMode
            ? _resourceLoader.GetString("TextExitSelectMode")
            : _resourceLoader.GetString("TextEnterSelectMode");

        UpdateSelectionInfo();
    }

    private void DocumentView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionInfo();
    }

    /// <summary>
    /// Shows or hides the "N selected" text and its remove button.
    /// </summary>
    /// <remarks>
    /// They are shown in select mode, or when two or more pages are selected.
    /// </remarks>
    private void UpdateSelectionInfo()
    {
        if (!_isInitialized)
            return;

        var count = ActiveView.SelectedItems.Count;
        var show = !IsViewerOpen && (_isSelectMode || count >= 2);
        SelectionInfoPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        SelectionCountText.Text = count == 1
            ? _resourceLoader.GetString("SelectionCountFormatSingle")
            : string.Format(_resourceLoader.GetString("SelectionCountFormatMultiple"), count);
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        ActiveView.SelectAll();

        var selectedPages = ActiveView.SelectedItems.OfType<DocumentItem>().Count(IsPage);
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusSelectedPages"), selectedPages);
    }

    private void DeselectAllButton_Click(object sender, RoutedEventArgs e)
    {
        ClearSelection();
    }

    /// <summary>
    /// Clears the selection, and leaves select mode if it was on.
    /// </summary>
    private void ClearSelection()
    {
        if (_isSelectMode)
            SelectModeToggle.IsChecked = false;

        DocumentGridView.SelectedItems.Clear();
        DocumentListView.SelectedItems.Clear();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusDeselectedAll");
    }

    /// <summary>
    /// Esc clears the selection anywhere in the main window.
    /// </summary>
    /// <remarks>
    /// This handles the key on its way down from the window to the focused control (the
    /// "preview" event), so that a focused toolbar button can't swallow it first. The viewer and
    /// a section-name text box keep Esc for themselves.
    /// </remarks>
    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || IsViewerOpen)
            return;

        if (FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox)
            return;

        if (!_isSelectMode && ActiveView.SelectedItems.Count == 0)
            return;

        ClearSelection();
        e.Handled = true;
    }

    /// <summary>
    /// A click on empty space in a list clears the selection.
    /// </summary>
    private void DocumentView_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not ListViewBase view || view.SelectedItems.Count == 0)
            return;

        if (ItemFromVisual(e.OriginalSource) != null)
            return;

        // Dragging the scroll bar isn't a click on empty space.
        for (var current = e.OriginalSource as DependencyObject; current != null && current != view; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollBar)
                return;
        }

        view.SelectedItems.Clear();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusDeselectedAll");
    }

    /// <summary>
    /// Shift+F10 or the menu key opens the page menu for the focused page.
    /// </summary>
    /// <remarks>
    /// The menu is attached to each page's item template, which the list's container for the
    /// page doesn't expose, so it has to be opened here.
    /// </remarks>
    private void DocumentView_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || sender is not ListViewBase view)
            return;

        if (ItemFromVisual(e.OriginalSource) is not { } item || !IsPage(item))
            return;

        if (view.ContainerFromItem(item) is not FrameworkElement container)
            return;

        var menu = (MenuFlyout)((FrameworkElement)Content).Resources["PageMenu"];
        menu.ShowAt(container, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        e.Handled = true;
    }

    /// <summary>
    /// The selected rows in list order. Section dividers are left out unless asked for.
    /// </summary>
    private List<DocumentItem> SelectedItemsInOrder(bool includeSectionBreaks = false)
    {
        var selected = ActiveView.SelectedItems.OfType<DocumentItem>().Where(item => includeSectionBreaks || IsPage(item));
        return InListOrder(selected);
    }
}
