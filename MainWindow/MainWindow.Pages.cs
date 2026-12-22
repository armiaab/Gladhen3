using Gladhen3.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Gladhen3;

// Page commands: rotate, duplicate, insert a blank page, reverse, extract and remove.
//
// The toolbar, the menus, the right-click menu and the viewer all share these commands. Each
// button or menu item names its command in its Tag in the XAML.
public sealed partial class MainWindow
{
    /// <summary>The page commands. The names must match the Tag values in the XAML.</summary>
    private enum PageCommand
    {
        RotateRight,
        RotateLeft,
        Rotate180,
        Normalize,
        Duplicate,
        InsertBlank,
        Reverse,
        SplitHere,
        Extract,
        Remove,
        Preview,
    }

    /// <summary>The page that the right-click menu was opened on.</summary>
    private DocumentItem? _menuPage;

    // ----- Running a command -----

    private void PageMenu_Opening(object sender, object e)
    {
        _menuPage = sender is FlyoutBase { Target: { } target } ? ItemFromVisual(target) : null;
    }

    private async void PageMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var menuPage = _menuPage;
        _menuPage = null;
        await RunPageCommandAsync(sender, menuPage);
    }

    private async void PageCommand_Click(object sender, RoutedEventArgs e)
    {
        await RunPageCommandAsync(sender, menuPage: null);
    }

    /// <summary>
    /// Runs the command named by the clicked button or menu item. Shows an error message if it fails.
    /// </summary>
    /// <param name="menuPage">The page the right-click menu was opened on, or null for any other button or menu.</param>
    private async Task RunPageCommandAsync(object sender, DocumentItem? menuPage)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !Enum.TryParse<PageCommand>(tag, out var command))
            return;

        try
        {
            await RunPageCommandAsync(command, menuPage);

            // Show the page as it is now, or the next page if this one was removed.
            if (IsViewerOpen && command != PageCommand.Preview)
                await RefreshViewerAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Page command {Command} failed", command);
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
        }
    }

    private async Task RunPageCommandAsync(PageCommand command, DocumentItem? menuPage)
    {
        // These two act on every page when none are selected, so they choose their own pages.
        if (command == PageCommand.Reverse)
        {
            ReversePages();
            return;
        }

        if (command == PageCommand.Normalize)
        {
            await NormalizeAsync(GetPagesToNormalize(menuPage));
            return;
        }

        var targets = GetCommandTargets(menuPage, includeSectionBreaks: command == PageCommand.Remove);
        if (targets.Count == 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString(Pages.Count > 0 ? "StatusPickPageFirst" : "StatusNoPagesYet");
            return;
        }

        switch (command)
        {
            case PageCommand.RotateRight:
                Rotate(targets, 90);
                break;
            case PageCommand.RotateLeft:
                Rotate(targets, -90);
                break;
            case PageCommand.Rotate180:
                Rotate(targets, 180);
                break;
            case PageCommand.Duplicate:
                Duplicate(targets);
                break;
            case PageCommand.InsertBlank:
                InsertBlankAfter(targets);
                break;
            case PageCommand.SplitHere:
                SplitBefore(targets[0]);
                break;
            case PageCommand.Extract:
                await SaveItemsAsync(targets, SuggestExtractName(targets));
                break;
            case PageCommand.Preview:
                await OpenViewerAsync(targets[0]);
                break;
            case PageCommand.Remove:
                Remove(targets);
                break;
        }
    }

    /// <summary>
    /// The rows a command acts on, in list order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Right-clicking a selected page acts on the whole selection. Right-clicking any other page
    /// acts on that page only.
    /// </para>
    /// <para>
    /// Without a right-click, a command acts on the page in the viewer if it is open, and
    /// otherwise on the selection.
    /// </para>
    /// </remarks>
    /// <param name="menuPage">The page the right-click menu was opened on, if it was.</param>
    /// <param name="includeSectionBreaks">Whether selected section dividers count too.</param>
    private List<DocumentItem> GetCommandTargets(DocumentItem? menuPage, bool includeSectionBreaks = false)
    {
        if (menuPage == null && _viewerItem != null)
            return [_viewerItem];

        var selected = SelectedItemsInOrder(includeSectionBreaks);
        if (menuPage == null || selected.Contains(menuPage))
            return selected;

        var canUseMenuPage = (includeSectionBreaks || IsPage(menuPage)) && _documentItems.Contains(menuPage);
        return canUseMenuPage ? [menuPage] : [];
    }

    // ----- The commands -----

    private void Rotate(List<DocumentItem> pages, int degrees)
    {
        RecordUndo();
        foreach (var page in pages)
            page.Rotation += degrees;

        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusRotatedPages"), pages.Count);
    }

    /// <summary>
    /// Copies the pages, and inserts the copies together after the last of them.
    /// </summary>
    /// <remarks>
    /// Duplicating pages 1 to 3 gives 1 2 3 1 2 3, not 1 1 2 2 3 3.
    /// </remarks>
    private void Duplicate(List<DocumentItem> pages)
    {
        RecordUndo();

        var copies = pages.Select(page => page.Clone()).ToList();

        var rows = _documentItems.ToList();
        rows.InsertRange(rows.IndexOf(pages[^1]) + 1, copies);

        ReplaceRows(rows, [.. pages, .. copies]);
        UpdateUIState();
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusDuplicatedPages"), pages.Count);
    }

    /// <summary>
    /// Inserts a blank page after each of these pages.
    /// </summary>
    private void InsertBlankAfter(List<DocumentItem> pages)
    {
        RecordUndo();

        var insertAfter = pages.ToHashSet();
        var name = _resourceLoader.GetString("BlankPageName");
        var rows = new List<DocumentItem>(_documentItems.Count + pages.Count);

        foreach (var item in _documentItems)
        {
            rows.Add(item);
            if (insertAfter.Contains(item))
                rows.Add(new DocumentItem { Type = DocumentType.BlankPage, FileName = name });
        }

        ReplaceRows(rows, pages);
        UpdateUIState();
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusInsertedBlankPages"), pages.Count);
    }

    private void Remove(List<DocumentItem> items)
    {
        RecordUndo();
        foreach (var item in items)
            _documentItems.Remove(item);

        UpdateUIState();
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusRemovedPages"), items.Count(IsPage));
    }

    /// <summary>
    /// Removes every page and section divider, as one undo step.
    /// </summary>
    private void RemoveAll_Click(object sender, RoutedEventArgs e)
    {
        var count = _documentItems.Count;
        if (count > 0)
            RecordUndo();

        _documentItems.Clear();
        UpdateUIState();

        StatusTextBlock.Text = count > 0
            ? string.Format(_resourceLoader.GetString("StatusRemovedPages"), count)
            : _resourceLoader.GetString("StatusNoPagesToRemove");
    }

    /// <summary>
    /// Reverses the order of the chosen pages. If none are chosen, reverses every page within
    /// its own section.
    /// </summary>
    /// <remarks>
    /// This is for paper stacks that were scanned from the last page to the first.
    /// </remarks>
    private void ReversePages()
    {
        var chosen = GetDeliberateSelection();
        var reversedCount = chosen.Count > 0 ? chosen.Count : Pages.Count;
        if (reversedCount < 2)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusPickPageFirst");
            return;
        }

        var rows = _documentItems.ToList();
        if (chosen.Count > 0)
            ReverseChosenPages(rows, chosen);
        else
            ReverseWithinSections(rows);

        RecordUndo();
        ReorderRows(rows);
        UpdateSectionSummaries();
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusReversedPages"), reversedCount);
    }

    /// <summary>
    /// Reverses the chosen pages among the places they occupy. All other rows stay where they are.
    /// </summary>
    /// <param name="chosen">The pages to reverse, in list order.</param>
    private static void ReverseChosenPages(List<DocumentItem> rows, List<DocumentItem> chosen)
    {
        var indexByItem = BuildItemIndexMap(rows);
        var places = chosen.Select(page => indexByItem[page]).ToList();

        for (var i = 0; i < places.Count; i++)
            rows[places[i]] = chosen[^(i + 1)];
    }

    private static void ReverseWithinSections(List<DocumentItem> rows)
    {
        var sectionStart = 0;
        for (var i = 0; i <= rows.Count; i++)
        {
            var isSectionEnd = i == rows.Count || rows[i].Type == DocumentType.SectionBreak;
            if (!isSectionEnd)
                continue;

            rows.Reverse(sectionStart, i - sectionStart);
            sectionStart = i + 1;
        }
    }

    /// <summary>
    /// The file name to suggest when these pages are extracted, or null to use the default name.
    /// </summary>
    private string? SuggestExtractName(List<DocumentItem> pages)
    {
        var sourceName = PdfSection.SuggestName(pages);
        if (sourceName.Length == 0)
            return null;

        return string.Format(_resourceLoader.GetString("ExtractFileNameFormat"), sourceName);
    }
}
