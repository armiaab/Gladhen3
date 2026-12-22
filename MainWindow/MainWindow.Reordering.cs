using Gladhen3.Models;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace Gladhen3;

// Changing the order of the pages: sorting, dragging pages to a new place in the list, and
// moving them with Ctrl+Shift+Up and Ctrl+Shift+Down.
//
// Dragging is built into the WinUI list (CanReorderItems in the XAML). The code here only
// records an undo step and updates the sections afterwards.
public sealed partial class MainWindow
{
    /// <summary>
    /// The list as it was when the user started dragging. It becomes an undo step if the drag
    /// moves anything.
    /// </summary>
    private ListState? _dragStart;

    private void DocumentView_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        // Remember the list as it was. When the drop is reported, the list has already changed.
        _dragStart = CaptureState();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusReordering");
    }

    private void DocumentView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        var listBeforeDrag = _dragStart;
        _dragStart = null;

        if (args.DropResult != DataPackageOperation.Move)
            return;

        if (listBeforeDrag != null)
            PushUndo(listBeforeDrag);

        // A page may have been dragged past a section divider, into another section.
        ReindexViewerPage();
        RefreshSections();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusReorderComplete");
    }

    private void SortByFileNameAsc_Click(object sender, RoutedEventArgs e)
    {
        SortPages(item => item.FileName, ascending: true);
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSortedByFilenameAsc");
    }

    private void SortByFileNameDesc_Click(object sender, RoutedEventArgs e)
    {
        SortPages(item => item.FileName, ascending: false);
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSortedByFilenameDesc");
    }

    private void SortByTypeAsc_Click(object sender, RoutedEventArgs e)
    {
        SortPages(item => item.Type, ascending: true);
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSortedByTypeImagesFirst");
    }

    private void SortByTypeDesc_Click(object sender, RoutedEventArgs e)
    {
        SortPages(item => item.Type, ascending: false);
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSortedByTypePdfsFirst");
    }

    /// <summary>
    /// Sorts the pages within each section. Section dividers stay where they are.
    /// </summary>
    /// <remarks>
    /// The sort is stable: pages with the same key keep their order (for example the pages of
    /// one PDF when sorting by file name).
    /// </remarks>
    private void SortPages<T>(Func<DocumentItem, T?> key, bool ascending) where T : IComparable
    {
        var sorted = new List<DocumentItem>(_documentItems.Count);
        var section = new List<DocumentItem>();

        void AddSortedSection()
        {
            if (section.Count == 0)
                return;

            sorted.AddRange(ascending ? section.OrderBy(key) : section.OrderByDescending(key));
            section.Clear();
        }

        foreach (var item in _documentItems)
        {
            if (item.Type == DocumentType.SectionBreak)
            {
                AddSortedSection();
                sorted.Add(item);
            }
            else
            {
                section.Add(item);
            }
        }

        AddSortedSection();

        RecordUndo();
        ReorderRows(sorted);

        UpdateSectionSummaries();
    }

    // ----- Keyboard -----

    /// <summary>
    /// Enter opens the viewer, and Ctrl+Shift+Up or Down moves the focused row.
    /// </summary>
    /// <remarks>
    /// This is the "preview" event, which comes before the list handles the key. The list uses
    /// the arrow keys itself, so the normal KeyDown event never arrives for them.
    /// </remarks>
    private async void DocumentView_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var control = IsKeyDown(VirtualKey.Control);
        var item = ItemFromVisual(e.OriginalSource);

        // Ctrl+Enter is the shortcut for splitting, and Enter does nothing on a section divider.
        if (e.Key == VirtualKey.Enter && !control && item != null && IsPage(item))
        {
            e.Handled = true;
            await TryOpenViewerAsync(item);
            return;
        }

        if (e.Key is VirtualKey.Up or VirtualKey.Down && control && IsKeyDown(VirtualKey.Shift))
        {
            var step = e.Key == VirtualKey.Up ? -1 : 1;
            e.Handled = MoveRow((ListViewBase)sender, item ?? GetCurrentItem(), step);
        }
    }

    private static bool IsKeyDown(VirtualKey key)
    {
        return InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    }

    /// <summary>
    /// Moves a row up (<paramref name="step"/> is -1) or down (1), and keeps the focus on it.
    /// </summary>
    /// <returns>False if there is no such row, or it is already at that end of the list.</returns>
    private bool MoveRow(ListViewBase view, DocumentItem? item, int step)
    {
        if (item == null)
            return false;

        _lastFocusedItem = item;

        var index = _documentItems.IndexOf(item);
        var newIndex = index + step;
        if (index < 0 || newIndex < 0 || newIndex >= _documentItems.Count)
            return false;

        RecordUndo();
        _documentItems.Move(index, newIndex);
        ReindexViewerPage();
        RefreshSections();

        // The list creates a new container for the moved row during layout. Focus that one.
        view.UpdateLayout();
        (view.ContainerFromItem(item) as SelectorItem)?.Focus(FocusState.Keyboard);
        view.ScrollIntoView(item);

        StatusTextBlock.Text = _resourceLoader.GetString("StatusReorderComplete");
        return true;
    }

    // ----- Changing the rows of the list -----

    /// <summary>
    /// Puts the rows in a new order, keeping the selection.
    /// </summary>
    private void ReorderRows(IReadOnlyList<DocumentItem> rows)
    {
        ReplaceRows(rows, ActiveView.SelectedItems.OfType<DocumentItem>().ToList());
    }

    /// <summary>
    /// Replaces the whole contents of the list, then selects the given rows.
    /// </summary>
    private void ReplaceRows(IReadOnlyList<DocumentItem> rows, List<DocumentItem> rowsToSelect)
    {
        _documentItems.Clear();
        foreach (var row in rows)
            _documentItems.Add(row);

        ReindexViewerPage();

        if (rowsToSelect.Count == 0)
            return;

        DocumentGridView.SelectedItems.Clear();
        DocumentListView.SelectedItems.Clear();
        foreach (var row in InListOrder(rowsToSelect))
        {
            DocumentGridView.SelectedItems.Add(row);
            DocumentListView.SelectedItems.Add(row);
        }
    }
}
