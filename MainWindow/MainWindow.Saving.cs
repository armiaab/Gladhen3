using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Gladhen3;

// Saving the list as a PDF file.
//
// Saving several sections as separate PDFs is in MainWindow.SavingSections.cs. The PDF itself is
// built by PdfService.
public sealed partial class MainWindow
{
    /// <summary>
    /// True from the moment a save (or an extract) asks where to save until its last file is written.
    /// </summary>
    /// <remarks>
    /// Two saves at once could write the same file, or copy a source PDF aside twice. Disabling
    /// the Save button isn't enough on its own, because editing the list during a save runs
    /// UpdateUIState, which turns the button back on.
    /// </remarks>
    private bool _isSaving;

    /// <summary>What happened when the user was asked where to save.</summary>
    private enum DestinationOutcome
    {
        Picked,
        Cancelled,
        Failed,
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSaving)
            return;

        // Without section dividers, this is one section holding every page.
        var sections = PdfSection.Split(_documentItems).Where(section => !section.IsEmpty).ToList();

        if (sections.Count == 0)
        {
            await ShowDialogAsync(_resourceLoader.GetString("DialogTitleNoPages"), _resourceLoader.GetString("DialogContentNoPages"));
            return;
        }

        if (sections.Count > 1)
        {
            await SaveSectionsAsync(sections);
            return;
        }

        await SaveItemsAsync(sections[0].Items, suggestedName: null, SingleSourcePdf(sections[0].Items));
    }

    /// <summary>
    /// Starts a save, unless one is already running.
    /// </summary>
    /// <returns>False if another save is running.</returns>
    private bool TryBeginSave()
    {
        if (_isSaving)
            return false;

        _isSaving = true;
        SaveButton.IsEnabled = false;
        return true;
    }

    private void EndSave()
    {
        _isSaving = false;
        SaveButton.IsEnabled = Pages.Count > 0;
    }

    /// <summary>
    /// Saves these pages as one PDF, in a place the user chooses.
    /// </summary>
    /// <param name="suggestedName">The file name to suggest, or null for the default name.</param>
    /// <param name="original">The PDF all the pages came from, if they came from just one. See <see cref="PickPdfDestinationAsync"/>.</param>
    private async Task SaveItemsAsync(List<DocumentItem> items, string? suggestedName, string? original = null)
    {
        if (!TryBeginSave())
            return;

        try
        {
            await WriteItemsAsync(items, suggestedName, original);
        }
        finally
        {
            EndSave();
        }
    }

    /// <summary>
    /// Asks where to save, builds the PDF, and tells the user the result. Never throws.
    /// </summary>
    /// <remarks>
    /// If the file is open in another program, or the folder can't be written to, the user can
    /// try again or choose another place, as many times as needed.
    /// </remarks>
    private async Task WriteItemsAsync(List<DocumentItem> items, string? suggestedName, string? original)
    {
        var (outcome, outputPath) = await PickPdfDestinationAsync(suggestedName, original);
        if (outcome != DestinationOutcome.Picked)
            return;

        StatusTextBlock.Text = _resourceLoader.GetString("StatusCreatingPdf");
        SetBusy(true);
        try
        {
            while (true)
            {
                try
                {
                    await CreatePdfAndReportAsync(items, outputPath);
                    return;
                }
                catch (PdfOperationException ex) when (ex.Reason == PdfFailureReason.FileInUse)
                {
                    Log.Warning(ex, "Destination in use: {Path}", outputPath);

                    var nextPath = await AskWhatToDoWhenFileInUseAsync(outputPath);
                    if (nextPath == null)
                        return;

                    outputPath = nextPath;
                }
                catch (UnauthorizedAccessException ex)
                {
                    Log.Warning(ex, "Access denied while saving PDF: {Path}", outputPath);

                    var nextPath = await AskForOtherLocationAfterAccessDeniedAsync(outputPath);
                    if (nextPath == null)
                        return;

                    outputPath = nextPath;
                }
                catch (PdfOperationException ex)
                {
                    // An expected failure. Its reason says what went wrong, in words the user
                    // can act on.
                    Log.Warning(ex, "Could not create PDF ({Reason}): {Path}", ex.Reason, outputPath);
                    var (title, message) = DescribeFailure(ex);
                    StatusTextBlock.Text = _resourceLoader.GetString("StatusError").Replace("{0}", title);
                    await ShowDialogAsync(title, message);
                    return;
                }
                catch (Exception ex)
                {
                    // Anything else is a bug. Show a general message; the details go to the log.
                    Log.Error(ex, "Unexpected failure creating PDF: {Path}", outputPath);
                    StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
                    await ShowDialogAsync(_resourceLoader.GetString("DialogTitleError"), _resourceLoader.GetString("DialogContentUnexpectedError"));
                    return;
                }
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Builds the PDF on a background thread, then tells the user it was saved, and what was
    /// left out if anything was.
    /// </summary>
    private async Task CreatePdfAndReportAsync(List<DocumentItem> items, string outputPath)
    {
        PreserveSourceBeforeOverwrite(outputPath);

        // Copy the pages and settings now. Changes the user makes while the PDF is being built
        // belong to the next save.
        var snapshot = SnapshotItems(items);
        var settings = AppSettings.Current;
        var result = await Task.Run(() => PdfService.CreatePdfFromDocuments(snapshot, outputPath, settings));

        StatusTextBlock.Text = _resourceLoader.GetString("StatusPdfCreatedSuccessfully");
        await ShowDialogAsync(
            _resourceLoader.GetString("DialogTitleSuccess"),
            string.Format(_resourceLoader.GetString("DialogContentPdfSaved"), outputPath));

        // The PDF was saved, but the user has to know which pages are missing from it.
        if (result.SkippedItems.Count > 0)
        {
            Log.Warning("{Count} item(s) omitted from {Path}", result.SkippedItems.Count, outputPath);
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleSomeFilesSkipped"),
                string.Format(_resourceLoader.GetString("DialogContentPagesSkipped"), FormatNameList(result.SkippedItems)));
        }

        await ReportCodecFailuresAsync(result.CodecFailures);
    }

    /// <summary>
    /// Tells the user the file is open in another program, and asks whether to try again,
    /// choose another place, or cancel.
    /// </summary>
    /// <returns>The path to try next, or null if the user cancelled.</returns>
    private async Task<string?> AskWhatToDoWhenFileInUseAsync(string outputPath)
    {
        var dialog = new ContentDialog
        {
            Title = _resourceLoader.GetString("DialogTitleFileInUse"),
            Content = string.Format(_resourceLoader.GetString("DialogContentFileInUse"), Path.GetFileName(outputPath)),
            PrimaryButtonText = _resourceLoader.GetString("DialogButtonRetry"),
            SecondaryButtonText = _resourceLoader.GetString("DialogButtonChooseLocation"),
            CloseButtonText = _resourceLoader.GetString("DialogButtonCancel"),
            XamlRoot = Content.XamlRoot,
        };

        var choice = await Dialogs.DialogHost.ShowAsync(dialog);

        if (choice == ContentDialogResult.Primary)
            return outputPath;

        if (choice == ContentDialogResult.Secondary)
            return await PickOtherLocationAsync(outputPath);

        StatusTextBlock.Text = _resourceLoader.GetString("StatusCancelled");
        return null;
    }

    /// <summary>
    /// Tells the user the file can't be written there, and offers to choose another place.
    /// </summary>
    /// <returns>The path to try next, or null if the user cancelled.</returns>
    private async Task<string?> AskForOtherLocationAfterAccessDeniedAsync(string outputPath)
    {
        var dialog = new ContentDialog
        {
            Title = _resourceLoader.GetString("DialogTitleAccessDenied"),
            Content = string.Format(_resourceLoader.GetString("DialogContentAccessDenied"), Path.GetFileName(outputPath)),
            PrimaryButtonText = _resourceLoader.GetString("DialogButtonChooseLocation"),
            CloseButtonText = _resourceLoader.GetString("DialogButtonCancel"),
            XamlRoot = Content.XamlRoot,
        };

        if (await Dialogs.DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary)
            return await PickOtherLocationAsync(outputPath);

        StatusTextBlock.Text = _resourceLoader.GetString("StatusCancelled");
        return null;
    }

    /// <summary>
    /// Asks for another place to save, suggesting the same file name.
    /// </summary>
    /// <returns>The chosen path, or null if the user cancelled.</returns>
    private async Task<string?> PickOtherLocationAsync(string outputPath)
    {
        var (outcome, path) = await PickPdfDestinationAsync(Path.GetFileNameWithoutExtension(outputPath));
        return outcome == DestinationOutcome.Picked ? path : null;
    }

    /// <summary>
    /// Asks the user where to save the PDF.
    /// </summary>
    /// <param name="suggestedName">The file name to suggest, or null for the default name.</param>
    /// <param name="original">
    /// The PDF all the pages came from, if they came from just one. The picker then opens in its
    /// folder with its name filled in, so saving over the original takes one click.
    /// </param>
    /// <remarks>
    /// This uses the Windows App SDK's picker, because the older Windows.Storage picker can't
    /// open in a given folder in a desktop app. The picker runs in another process and can fail
    /// in many ways, so every exception is caught.
    /// </remarks>
    private async Task<(DestinationOutcome Outcome, string Path)> PickPdfDestinationAsync(string? suggestedName, string? original = null)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(AppWindow.Id)
        {
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedName ?? _resourceLoader.GetString("SuggestedFileNameDocument"),
            DefaultFileExtension = ".pdf",
        };
        picker.FileTypeChoices.Add(_resourceLoader.GetString("FileTypePdfDocument"), new List<string> { ".pdf" });

        // If the original has been deleted, its folder may be gone too, so don't suggest it.
        if (original != null && File.Exists(original))
        {
            picker.SuggestedFolder = Path.GetDirectoryName(original);
            picker.SuggestedFileName = Path.GetFileNameWithoutExtension(original);
        }

        Microsoft.Windows.Storage.Pickers.PickFileResult? file;
        try
        {
            file = await picker.PickSaveFileAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Save file picker failed");
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleSaveFailed"),
                _resourceLoader.GetString("DialogContentSaveFailedPicker"));
            StatusTextBlock.Text = _resourceLoader.GetString("StatusSaveCancelled");
            return (DestinationOutcome.Failed, string.Empty);
        }

        if (file == null)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusCancelled");
            return (DestinationOutcome.Cancelled, string.Empty);
        }

        return (DestinationOutcome.Picked, file.Path);
    }

    /// <summary>
    /// Copies of the items, safe to hand to a background thread while the user keeps editing.
    /// </summary>
    /// <remarks>
    /// Settings don't need copying: AppSettings.Current is replaced, never changed, when the
    /// user saves Settings, so the object read now stays as it is.
    /// </remarks>
    private static List<DocumentItem> SnapshotItems(IEnumerable<DocumentItem> items)
    {
        return [.. items.Select(item => item.Clone())];
    }

    /// <summary>
    /// The PDF file every page came from, or null if they came from several files or include images.
    /// </summary>
    /// <remarks>
    /// This uses FilePath, the file the user added. After the user has saved over that file,
    /// the rows read from a copy of the original (SourcePdfPath), but the picker should still
    /// suggest the user's own file.
    /// </remarks>
    private static string? SingleSourcePdf(IEnumerable<DocumentItem> items)
    {
        string? source = null;
        foreach (var item in items)
        {
            if (item.Type == DocumentType.BlankPage)
                continue;

            if (item.Type != DocumentType.PdfPage)
                return null;

            if (source == null)
                source = item.FilePath;
            else if (!string.Equals(source, item.FilePath, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return source;
    }

    /// <summary>
    /// Turns a PdfService failure into a title and message in the user's language.
    /// </summary>
    private (string Title, string Message) DescribeFailure(PdfOperationException failure)
    {
        var fileName = Path.GetFileName(failure.Path ?? string.Empty);

        return failure.Reason switch
        {
            PdfFailureReason.FileInUse => (
                _resourceLoader.GetString("DialogTitleFileInUse"),
                string.Format(_resourceLoader.GetString("DialogContentFileInUse"), fileName)),

            PdfFailureReason.AccessDenied => (
                _resourceLoader.GetString("DialogTitleAccessDenied"),
                string.Format(_resourceLoader.GetString("DialogContentAccessDenied"), fileName)),

            PdfFailureReason.DirectoryNotFound => (
                _resourceLoader.GetString("DialogTitleSaveFailed"),
                string.Format(_resourceLoader.GetString("DialogContentDirectoryNotFound"), Path.GetDirectoryName(failure.Path ?? string.Empty))),

            PdfFailureReason.NoPages => (
                _resourceLoader.GetString("DialogTitleNoPages"),
                _resourceLoader.GetString("DialogContentNoPages")),

            PdfFailureReason.CodecUnavailable => (
                _resourceLoader.GetString("DialogTitleCodecUnavailable"),
                string.Format(
                    _resourceLoader.GetString("DialogContentCodecUnavailable"),
                    Dialogs.CodecText.Reason(_resourceLoader, failure.CodecReason ?? CodecFailureReason.Unknown))),

            _ => (
                _resourceLoader.GetString("DialogTitleError"),
                _resourceLoader.GetString("DialogContentUnexpectedError")),
        };
    }

    /// <summary>
    /// Tells the user how many images the chosen compression method failed on. Those images
    /// were kept as they were.
    /// </summary>
    /// <remarks>
    /// Without this, a broken compression plugin would look the same as one that simply found
    /// nothing to make smaller.
    /// </remarks>
    private async Task ReportCodecFailuresAsync(int failures)
    {
        if (failures == 0)
            return;

        await ShowDialogAsync(
            _resourceLoader.GetString("DialogTitleCodecFailed"),
            string.Format(_resourceLoader.GetString("DialogContentCodecFailed"), failures));
    }
}
