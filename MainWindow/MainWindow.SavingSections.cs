using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Gladhen3;

// Saving a list that is split into sections: one PDF per section, all in one folder.
//
// If one file can't be written, the others still are. The user is told at the end which files
// failed.
public sealed partial class MainWindow
{
    /// <summary>What happened while the sections were being saved.</summary>
    private sealed class SectionSaveResult
    {
        /// <summary>The names of the files that were written.</summary>
        public List<string> Written { get; } = [];

        /// <summary>The files that couldn't be written, each as "name - reason".</summary>
        public List<string> Failed { get; } = [];

        /// <summary>The pages that were left out of a file because they couldn't be read.</summary>
        public List<string> SkippedItems { get; } = [];

        /// <summary>How many images the chosen compression method failed on.</summary>
        public int CodecFailures { get; set; }
    }

    private async Task SaveSectionsAsync(List<PdfSection> sections)
    {
        if (!TryBeginSave())
            return;

        try
        {
            await WriteSectionsAsync(sections);
        }
        finally
        {
            EndSave();
        }
    }

    private async Task WriteSectionsAsync(List<PdfSection> sections)
    {
        var folder = await PickOutputFolderAsync();
        if (folder == null)
            return;

        var fileNames = PdfSection.ResolveFileNames(sections, _resourceLoader.GetString("SectionDefaultNamePrefix"));

        var existing = fileNames.Where(name => File.Exists(Path.Combine(folder, name))).ToList();
        if (existing.Count > 0 && !await ConfirmReplaceAsync(existing))
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusCancelled");
            return;
        }

        SetBusy(true);
        SectionSaveResult result;
        try
        {
            result = await WriteSectionFilesAsync(sections, folder, fileNames);
        }
        finally
        {
            SetBusy(false);
        }

        Log.Information("Split save finished: {Written} written, {Failed} failed, into {Folder}",
            result.Written.Count, result.Failed.Count, folder);

        await ReportSectionsSavedAsync(folder, result);
        await ReportCodecFailuresAsync(result.CodecFailures);
    }

    /// <summary>
    /// Asks for the folder to save in.
    /// </summary>
    /// <returns>The folder's path, or null if the user cancelled or the picker failed.</returns>
    private async Task<string?> PickOutputFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

        StorageFolder? folder;
        try
        {
            folder = await picker.PickSingleFolderAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Folder picker failed");
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleSaveFailed"),
                _resourceLoader.GetString("DialogContentSaveFailedPicker"));
            StatusTextBlock.Text = _resourceLoader.GetString("StatusSaveCancelled");
            return null;
        }

        if (folder == null)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusCancelled");
            return null;
        }

        return folder.Path;
    }

    /// <summary>
    /// Asks whether these existing files may be replaced.
    /// </summary>
    private async Task<bool> ConfirmReplaceAsync(List<string> existing)
    {
        var dialog = new ContentDialog
        {
            Title = _resourceLoader.GetString("DialogTitleOverwriteFiles"),
            Content = string.Format(
                _resourceLoader.GetString("DialogContentOverwriteFiles"),
                existing.Count,
                FormatNameList(existing)),
            PrimaryButtonText = _resourceLoader.GetString("DialogButtonReplace"),
            CloseButtonText = _resourceLoader.GetString("DialogButtonCancel"),
            XamlRoot = Content.XamlRoot,
        };

        return await Dialogs.DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Writes one PDF for each section.
    /// </summary>
    /// <param name="fileNames">The file name for each section, in the same order.</param>
    private async Task<SectionSaveResult> WriteSectionFilesAsync(List<PdfSection> sections, string folder, List<string> fileNames)
    {
        // The user can go on editing while the files are written. Copies of the pages and the
        // settings make sure that every file is written as things were when the save started.
        var pagesPerSection = sections.Select(section => SnapshotItems(section.Items)).ToList();
        var allPages = pagesPerSection.SelectMany(pages => pages).ToList();
        var settings = AppSettings.Current;

        var result = new SectionSaveResult();

        for (var i = 0; i < sections.Count; i++)
        {
            var fileName = fileNames[i];
            var path = Path.Combine(folder, fileName);
            var pages = pagesPerSection[i];

            StatusTextBlock.Text = string.Format(
                _resourceLoader.GetString("StatusSavingSection"), i + 1, sections.Count, fileName);

            try
            {
                // This file may replace a source PDF that later sections still have to read.
                PreserveSourceBeforeOverwrite(path, allPages);

                var built = await Task.Run(() => PdfService.CreatePdfFromDocuments(pages, path, settings));
                result.Written.Add(fileName);
                result.SkippedItems.AddRange(built.SkippedItems);
                result.CodecFailures += built.CodecFailures;
            }
            catch (PdfOperationException ex)
            {
                Log.Warning(ex, "Could not write section {Name} ({Reason})", fileName, ex.Reason);
                result.Failed.Add($"{fileName} - {DescribeFailure(ex).Title}");
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Warning(ex, "Access denied writing section {Name}", fileName);
                result.Failed.Add($"{fileName} - {_resourceLoader.GetString("DialogTitleAccessDenied")}");
            }
            catch (Exception ex)
            {
                // Anything else is a bug, but the other sections can still be written.
                Log.Error(ex, "Unexpected failure writing section {Name}", fileName);
                result.Failed.Add($"{fileName} - {_resourceLoader.GetString("DialogTitleError")}");
            }
        }

        return result;
    }

    /// <summary>
    /// Tells the user which files were saved, which weren't, and which pages were left out.
    /// </summary>
    private async Task ReportSectionsSavedAsync(string folder, SectionSaveResult result)
    {
        var written = result.Written.Count;
        var failed = result.Failed.Count;

        if (failed == 0)
        {
            StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusSectionsSaved"), written);
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleSuccess"),
                string.Format(_resourceLoader.GetString("DialogContentSectionsSaved"), written, folder));
        }
        else if (written == 0)
        {
            var title = _resourceLoader.GetString("DialogTitleSaveFailed");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusError").Replace("{0}", title);
            await ShowDialogAsync(
                title,
                string.Format(_resourceLoader.GetString("DialogContentSectionsAllFailed"), FormatNameList(result.Failed)));
        }
        else
        {
            StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusSectionsPartlySaved"), written, failed);
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleSomeFilesSkipped"),
                string.Format(
                    _resourceLoader.GetString("DialogContentSectionsPartlySaved"),
                    written, folder, FormatNameList(result.Failed)));
        }

        if (result.SkippedItems.Count > 0)
        {
            Log.Warning("{Count} item(s) omitted across the split save", result.SkippedItems.Count);
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleSomeFilesSkipped"),
                string.Format(_resourceLoader.GetString("DialogContentPagesSkipped"), FormatNameList(result.SkippedItems)));
        }
    }
}
