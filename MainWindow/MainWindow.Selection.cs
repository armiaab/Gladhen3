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
    /// <summary>
    /// The row that last had the keyboard focus. Opening a menu moves the focus to the menu, so
    /// a menu command can't ask which row has it.
    /// </summary>
    private DocumentItem? _lastFocusedItem;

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

    /// <summary>
    /// The selected pages, or an empty list if the user hasn't clearly chosen any.
    /// </summary>
    /// <remarks>
    /// Clicking a page selects it, so one selected page may only mean that the user clicked
    /// somewhere. That counts as a choice only in select mode, where the user ticks a check box.
    /// Two or more selected pages always count.
    /// </remarks>
    private List<DocumentItem> GetDeliberateSelection()
    {
        var selected = SelectedItemsInOrder();
        var minimum = _isSelectMode ? 1 : 2;
        return selected.Count >= minimum ? selected : [];
    }

    private void SelectOddPages_Click(object sender, RoutedEventArgs e)
    {
        SelectAlternatePages(odd: true);
    }

    private void SelectEvenPages_Click(object sender, RoutedEventArgs e)
    {
        SelectAlternatePages(odd: false);
    }

    /// <summary>
    /// Selects pages 1, 3, 5 and so on, or pages 2, 4, 6 and so on.
    /// </summary>
    private void SelectAlternatePages(bool odd)
    {
        if (Pages.Count == 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNoPagesYet");
            return;
        }

        var view = ActiveView;
        view.SelectedItems.Clear();
        for (var i = odd ? 0 : 1; i < Pages.Count; i += 2)
            view.SelectedItems.Add(Pages[i]);

        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusSelectedPages"), view.SelectedItems.Count);
    }

    // ----- Finding rows -----

    private void DocumentView_GotFocus(object sender, RoutedEventArgs e)
    {
        if (ItemFromVisual(e.OriginalSource) is { } item)
            _lastFocusedItem = item;
    }

    /// <summary>
    /// The row a menu command or shortcut acts on when it needs just one: the first selected
    /// row, or else the row that has or last had the focus.
    /// </summary>
    private DocumentItem? GetCurrentItem()
    {
        if (SelectedItemsInOrder(includeSectionBreaks: true) is [var firstSelected, ..])
            return firstSelected;

        if (ItemFromVisual(FocusManager.GetFocusedElement(Content.XamlRoot)) is { } focused)
            return focused;

        return _lastFocusedItem != null && _documentItems.Contains(_lastFocusedItem) ? _lastFocusedItem : null;
    }

    /// <summary>
    /// The row that a visual element belongs to, or null if it isn't part of a row.
    /// </summary>
    /// <remarks>
    /// Elements inside a row have the row as their DataContext. The list's own container around
    /// them doesn't, but has the row as its Content.
    /// </remarks>
    private static DocumentItem? ItemFromVisual(object? source)
    {
        for (var current = source as DependencyObject; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { DataContext: DocumentItem fromContext })
                return fromContext;

            if (current is ContentControl { Content: DocumentItem fromContent })
                return fromContent;
        }

        return null;
    }

    /// <summary>
    /// Puts rows in the order they have in the list. Rows that aren't in the list are left out.
    /// </summary>
    private List<DocumentItem> InListOrder(IEnumerable<DocumentItem> items)
    {
        var indexByItem = BuildItemIndexMap(_documentItems);
        return items.Where(indexByItem.ContainsKey).OrderBy(item => indexByItem[item]).ToList();
    }

    /// <summary>
    /// The index of every row. Looking up many rows this way is much faster than calling
    /// IndexOf for each one, which searches the whole list every time.
    /// </summary>
    private static Dictionary<DocumentItem, int> BuildItemIndexMap(IReadOnlyList<DocumentItem> items)
    {
        var indexByItem = new Dictionary<DocumentItem, int>(items.Count);
        for (var i = 0; i < items.Count; i++)
            indexByItem[items[i]] = i;

        return indexByItem;
    }
}
