using Gladhen3.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Gladhen3;

// Splitting the list into sections, each of which is saved as its own PDF.
//
// A section starts at a divider, which is a row of type SectionBreak in the same list as the
// pages. The sections themselves aren't stored anywhere: PdfSection.Split works them out from
// the dividers. This is why the user can move a split by dragging its divider like any page.
//
// Saving the sections is in MainWindow.SavingSections.cs.
public sealed partial class MainWindow
{
    /// <summary>
    /// The section name being edited, with its old value and the list from before the edit.
    /// </summary>
    private sealed record SectionRename(DocumentItem Divider, string OldName, ListState ListBefore);

    private SectionRename? _sectionRename;

    private bool HasSections => _documentItems.Any(item => item.Type == DocumentType.SectionBreak);

    // ----- Keeping the dividers up to date -----

    private static DocumentItem CreateSectionBreak() => new() { Type = DocumentType.SectionBreak };

    /// <summary>
    /// Makes sure that the first section has a divider, every section has a name, and the page
    /// counts on the dividers are right. Call this after changing the list.
    /// </summary>
    private void RefreshSections()
    {
        AddMissingFirstDivider();
        NameUnnamedSections();
        UpdateSectionSummaries();
    }

    /// <summary>
    /// If the list has dividers but doesn't start with one, adds one at the start.
    /// </summary>
    private void AddMissingFirstDivider()
    {
        if (HasSections && IsPage(_documentItems[0]))
            _documentItems.Insert(0, CreateSectionBreak());
    }

    /// <summary>
    /// Names each section that has no name yet after the file its pages came from.
    /// </summary>
    /// <remarks>
    /// When several sections come from the same file, they are numbered: "report 1", "report 2".
    /// A section with pages from different files is named by its position, such as "Document 3".
    /// </remarks>
    private void NameUnnamedSections()
    {
        var sections = PdfSection.Split(_documentItems);
        var sourceNames = sections.Select(section => PdfSection.SuggestName(section.Items)).ToList();

        var sectionsPerSource = sourceNames
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        var numbersUsed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < sections.Count; i++)
        {
            if (sections[i].BreakItem is not { } divider)
                continue;

            var sourceName = sourceNames[i];

            // Sections that already have a name are counted too, so the numbers follow the
            // order of the sections in the list.
            var number = numbersUsed.GetValueOrDefault(sourceName) + 1;
            numbersUsed[sourceName] = number;

            if (!string.IsNullOrWhiteSpace(divider.SectionName))
                continue;

            if (sourceName.Length == 0)
                divider.SectionName = $"{_resourceLoader.GetString("SectionDefaultNamePrefix")} {i + 1}";
            else if (sectionsPerSource[sourceName] > 1)
                divider.SectionName = $"{sourceName} {number}";
            else
                divider.SectionName = sourceName;
        }
    }

    /// <summary>
    /// Updates the page count shown on each divider.
    /// </summary>
    private void UpdateSectionSummaries()
    {
        foreach (var section in PdfSection.Split(_documentItems))
        {
            if (section.BreakItem is not { } divider)
                continue;

            if (section.IsEmpty)
            {
                divider.SectionSummary = _resourceLoader.GetString("SectionEmpty");
                divider.SectionEstimate = string.Empty;
            }
            else
            {
                divider.SectionSummary = string.Format(_resourceLoader.GetString("SectionPageCount"), section.Items.Count);
            }
        }
    }

    // ----- Split commands -----

    private void SplitHere_Click(object sender, RoutedEventArgs e)
    {
        SplitBefore(GetCurrentItem());
    }

    /// <summary>
    /// Starts a new section at this page. Existing splits are kept.
    /// </summary>
    private void SplitBefore(DocumentItem? page)
    {
        if (Pages.Count == 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNoPagesToSplit");
            return;
        }

        // The first page already starts a section, and a divider isn't in Pages at all.
        var position = page == null ? -1 : Pages.ToList().IndexOf(page);
        if (position <= 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusPickPageToSplit");
            return;
        }

        SplitAt([0, position, .. GetSplitPositions()]);
    }

    /// <summary>
    /// Starts a new section wherever the pages change from one source file to another.
    /// </summary>
    private void SplitBySource_Click(object sender, RoutedEventArgs e)
    {
        if (Pages.Count == 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNoPagesToSplit");
            return;
        }

        var positions = new List<int> { 0 };
        string? previousSource = null;

        for (var i = 0; i < Pages.Count; i++)
        {
            // An inserted blank page has no source file. It stays with the page before it.
            if (Pages[i].Type == DocumentType.BlankPage)
                continue;

            // FilePath is the original file, even if the page is now read from a copy (see
            // MainWindow.SourceCopies.cs).
            var source = Pages[i].FilePath;
            if (previousSource != null && !string.Equals(source, previousSource, StringComparison.OrdinalIgnoreCase))
                positions.Add(i);

            previousSource = source;
        }

        SplitAt(positions);
    }

    /// <summary>
    /// Asks for a number of pages, and starts a new section after every that many pages.
    /// </summary>
    private async void SplitEveryN_Click(object sender, RoutedEventArgs e)
    {
        var pageCount = Pages.Count;
        if (pageCount < 2)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNoPagesToSplit");
            return;
        }

        var pagesPerFile = await AskForNumberAsync(
            _resourceLoader.GetString("DialogTitleSplitEveryN"),
            _resourceLoader.GetString("DialogLabelPagesPerFile"),
            minimum: 1,
            maximum: pageCount);
        if (pagesPerFile == null)
            return;

        var positions = new List<int>();
        for (var i = 0; i < pageCount; i += pagesPerFile.Value)
            positions.Add(i);

        SplitAt(positions);
    }

    /// <summary>
    /// Asks for a number of files, and divides the pages evenly over them.
    /// </summary>
    private async void SplitIntoN_Click(object sender, RoutedEventArgs e)
    {
        var pageCount = Pages.Count;
        if (pageCount < 2)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNoPagesToSplit");
            return;
        }

        var fileCount = await AskForNumberAsync(
            _resourceLoader.GetString("DialogTitleSplitIntoN"),
            _resourceLoader.GetString("DialogLabelNumberOfFiles"),
            minimum: 2,
            maximum: pageCount);
        if (fileCount == null)
            return;

        // If the pages don't divide evenly, the first files get one page more: 10 pages over
        // 3 files gives 4, 3 and 3.
        var (pagesPerFile, extraPages) = Math.DivRem(pageCount, fileCount.Value);
        var positions = new List<int>();
        var position = 0;
        for (var i = 0; i < fileCount.Value; i++)
        {
            positions.Add(position);
            position += i < extraPages ? pagesPerFile + 1 : pagesPerFile;
        }

        SplitAt(positions);
    }

    private void RemoveAllSplits_Click(object sender, RoutedEventArgs e)
    {
        if (!HasSections)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNoSplitsToRemove");
            return;
        }

        RecordUndo();
        ReorderRows(Pages);
        UpdateUIState();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSplitsRemoved");
    }

    /// <summary>
    /// Removes one divider, which joins its pages to the section before it.
    /// </summary>
    private void RemoveSectionBreak_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DocumentItem { Type: DocumentType.SectionBreak } divider })
            return;

        RecordUndo();
        _documentItems.Remove(divider);
        RefreshSections();
        UpdateUIState();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusSplitRemoved");
    }

    /// <summary>
    /// Where the dividers are now, each given as the position of the page that follows it.
    /// </summary>
    private List<int> GetSplitPositions()
    {
        var positions = new List<int>();
        var pagePosition = 0;

        foreach (var item in _documentItems)
        {
            if (item.Type == DocumentType.SectionBreak)
                positions.Add(pagePosition);
            else
                pagePosition++;
        }

        return positions;
    }

    /// <summary>
    /// Replaces all dividers with new ones before the pages at these positions, and tells the
    /// user how many sections there are now.
    /// </summary>
    /// <param name="positions">Page positions, counted from 0 without the dividers. Must include 0. Repeated positions count once.</param>
    private void SplitAt(IEnumerable<int> positions)
    {
        RecordUndo();

        var sectionStarts = positions.ToHashSet();
        var rows = new List<DocumentItem>();
        for (var i = 0; i < Pages.Count; i++)
        {
            if (sectionStarts.Contains(i))
                rows.Add(CreateSectionBreak());

            rows.Add(Pages[i]);
        }

        ReorderRows(rows);
        RefreshSections();
        UpdateUIState();

        var sectionCount = PdfSection.Split(_documentItems).Count;
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusSplitInto"), sectionCount);
    }

    /// <summary>
    /// Asks the user for a whole number. The box starts at the minimum.
    /// </summary>
    /// <returns>The number, or null if the user cancelled or left the box empty.</returns>
    private async Task<int?> AskForNumberAsync(string title, string label, int minimum, int maximum)
    {
        var input = new NumberBox
        {
            Header = label,
            Value = minimum,
            Minimum = minimum,
            Maximum = maximum,
            SmallChange = 1,
            LargeChange = 5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = input,
            PrimaryButtonText = _resourceLoader.GetString("DialogButtonOK"),
            CloseButtonText = _resourceLoader.GetString("DialogButtonCancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
        };

        if (await Dialogs.DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
            return null;

        // An empty box has the value NaN.
        if (double.IsNaN(input.Value))
            return null;

        var number = (int)Math.Round(input.Value);
        return number < minimum || number > maximum ? null : number;
    }

    // ----- Renaming a section -----

    private void SectionName_GotFocus(object sender, RoutedEventArgs e)
    {
        SetListShortcutsEnabled(false);

        // The text box changes the name directly, so remember the list from before the edit. It
        // becomes an undo step when the text box loses focus, if the name has changed by then.
        _sectionRename = sender is FrameworkElement { DataContext: DocumentItem { Type: DocumentType.SectionBreak } divider }
            ? new SectionRename(divider, divider.SectionName, CaptureState())
            : null;
    }

    private void SectionName_LostFocus(object sender, RoutedEventArgs e)
    {
        SetListShortcutsEnabled(true);

        var rename = _sectionRename;
        _sectionRename = null;

        if (sender is not FrameworkElement { DataContext: DocumentItem { Type: DocumentType.SectionBreak } divider })
            return;

        // A name that was cleared goes back to the automatic one.
        if (string.IsNullOrWhiteSpace(divider.SectionName))
        {
            divider.SectionName = string.Empty;
            NameUnnamedSections();
            UpdateSectionSummaries();
        }

        if (rename != null && rename.Divider == divider && rename.OldName != divider.SectionName)
            PushUndo(rename.ListBefore);
    }

    /// <summary>
    /// Turns the shortcuts for undo, redo, select all and remove on or off.
    /// </summary>
    /// <remarks>
    /// They are off while a section name is being typed. Otherwise Ctrl+Z, Ctrl+Y, Ctrl+A and
    /// Delete would act on the pages instead of the text.
    /// </remarks>
    private void SetListShortcutsEnabled(bool enabled)
    {
        foreach (var menuItem in new[] { UndoMenuItem, RedoMenuItem, SelectAllMenuItem, RemoveMenuItem })
        {
            foreach (var shortcut in menuItem.KeyboardAccelerators)
                shortcut.IsEnabled = enabled;
        }
    }
}
