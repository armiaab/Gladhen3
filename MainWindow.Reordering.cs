using Gladhen3.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;

namespace Gladhen3;

// Changing the order of the pages: sorting, and dragging pages to a new place in the list.
//
// Dragging is built into the WinUI list (CanReorderItems in the XAML). The code here only
// records an undo step and updates the sections afterwards.
public sealed partial class MainWindow
{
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
        ApplyOrder(sorted);

        UpdateSectionSummaries();
    }
}
