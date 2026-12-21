using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Gladhen3;

// Adding files to the list: from the Add buttons, by dropping files on the window, at startup,
// and from another launch of the app. Also loading the page thumbnails.
public sealed partial class MainWindow
{
    private async void AddFilesButton_Click(object sender, RoutedEventArgs e)
    {
        await PickAndAddFilesAsync(PickerViewMode.Thumbnail, PickerLocationId.DocumentsLibrary, DocumentService.GetAllSupportedExtensions());
    }

    private async void AddImagesButton_Click(object sender, RoutedEventArgs e)
    {
        await PickAndAddFilesAsync(PickerViewMode.Thumbnail, PickerLocationId.PicturesLibrary, DocumentService.GetImageExtensions());
    }

    private async void AddPdfsButton_Click(object sender, RoutedEventArgs e)
    {
        await PickAndAddFilesAsync(PickerViewMode.List, PickerLocationId.DocumentsLibrary, DocumentService.GetPdfExtensions());
    }

    /// <summary>
    /// Lets the user pick files, then adds them. Never throws.
    /// </summary>
    private async Task PickAndAddFilesAsync(PickerViewMode viewMode, PickerLocationId startLocation, IEnumerable<string> extensions)
    {
        IReadOnlyList<StorageFile>? files;
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = viewMode,
                SuggestedStartLocation = startLocation,
            };

            foreach (var extension in extensions)
                picker.FileTypeFilter.Add(extension);

            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            files = await picker.PickMultipleFilesAsync();
        }
        catch (Exception ex)
        {
            // The picker is a separate system component and can fail in ways we can't predict.
            Log.Error(ex, "File picker failed");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
            await ShowDialogAsync(_resourceLoader.GetString("DialogTitleError"), _resourceLoader.GetString("DialogContentUnexpectedError"));
            return;
        }

        if (files?.Count > 0)
            await AddFilesAsync(files);
    }

    /// <summary>
    /// Adds files chosen in a picker or dropped on the window. Never throws.
    /// </summary>
    private async Task AddFilesAsync(IReadOnlyList<StorageFile> files)
    {
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusLoadingFiles"), files.Count);

        var progress = new Progress<(int current, int total, string fileName)>(p =>
        {
            StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusLoadingFileProgress"), p.current, p.total, p.fileName);
        });

        try
        {
            var loaded = await DocumentService.CreateDocumentItemsBatchAsync(files, progress);
            await AddLoadedPagesAsync(loaded, "StatusAddedPages");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error adding files");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
            await ShowDialogAsync(_resourceLoader.GetString("DialogTitleError"), _resourceLoader.GetString("DialogContentUnexpectedError"));
        }
    }

    /// <summary>
    /// Adds the files the app was started with. Never throws.
    /// </summary>
    private async Task LoadDocumentsAsync(IEnumerable<string> paths)
    {
        var pathList = paths.ToList();
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusLoadingFiles"), pathList.Count);

        try
        {
            var loaded = await DocumentService.LoadDocumentsFromPathsAsync(pathList);
            await AddLoadedPagesAsync(loaded, "StatusLoadedPages", nothingAddedStatusKey: "StatusNoSupportedFiles");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error loading documents");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
            await ShowDialogAsync(_resourceLoader.GetString("DialogTitleError"), _resourceLoader.GetString("DialogContentUnexpectedError"));
        }
    }

    /// <summary>
    /// Adds files sent by another launch of the app, for example when the user picks more files
    /// in Explorer while the app is already open. Never throws.
    /// </summary>
    public async Task AddFilesFromPathsAsync(IEnumerable<string> paths)
    {
        try
        {
            var pathList = paths.Where(path => DocumentService.IsSupportedFile(path) && File.Exists(path)).ToList();
            if (pathList.Count == 0)
            {
                StatusTextBlock.Text = _resourceLoader.GetString("StatusNoSupportedFilesReceived");
                return;
            }

            StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusReceivingFiles"), pathList.Count);

            var loaded = await DocumentService.LoadDocumentsFromPathsAsync(pathList);
            await AddLoadedPagesAsync(loaded, "StatusAddedPagesFromAnotherInstance");
        }
        catch (Exception ex)
        {
            // App calls this when another launch hands over its files. The user started that
            // from outside this window, so a status message is enough.
            Log.Error(ex, "Error adding files from paths");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
        }
    }

    /// <summary>
    /// Adds loaded pages to the list as one undo step, starts loading their thumbnails, and tells
    /// the user about any files that couldn't be read.
    /// </summary>
    /// <param name="addedStatusKey">The status message to show when pages were added. It gets the page count.</param>
    /// <param name="nothingAddedStatusKey">The status message to show when nothing was added, if any.</param>
    private async Task AddLoadedPagesAsync(DocumentLoadResult loaded, string addedStatusKey, string? nothingAddedStatusKey = null)
    {
        if (loaded.Items.Count > 0)
            RecordUndo();

        await AddItemsInBatchesAsync(loaded.Items);
        UpdateUIState();

        if (loaded.Items.Count > 0)
        {
            StatusTextBlock.Text = string.Format(_resourceLoader.GetString(addedStatusKey), loaded.Items.Count);

            // The pages can be used straight away; their thumbnails appear as they load.
            _ = LoadThumbnailsAsync(loaded.Items);
        }
        else if (nothingAddedStatusKey != null)
        {
            StatusTextBlock.Text = _resourceLoader.GetString(nothingAddedStatusKey);
        }

        await ReportSkippedFilesAsync(loaded.FailedFiles);
    }

    /// <summary>
    /// Adds pages to the list 100 at a time, letting the window redraw in between, so that the
    /// pages of a large PDF appear gradually instead of the window freezing.
    /// </summary>
    private async Task AddItemsInBatchesAsync(IReadOnlyList<DocumentItem> items)
    {
        const int BatchSize = 100;

        for (var i = 0; i < items.Count; i++)
        {
            _documentItems.Add(items[i]);
            if ((i + 1) % BatchSize == 0)
                await Task.Delay(1);
        }
    }

    /// <summary>
    /// Tells the user which files couldn't be added, if any.
    /// </summary>
    private async Task ReportSkippedFilesAsync(IReadOnlyList<string> skippedFiles)
    {
        if (skippedFiles.Count == 0)
            return;

        Log.Warning("{Count} file(s) skipped: {Files}", skippedFiles.Count, string.Join(", ", skippedFiles));
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusFilesFailed"), skippedFiles.Count);

        await ShowDialogAsync(
            _resourceLoader.GetString("DialogTitleSomeFilesSkipped"),
            string.Format(_resourceLoader.GetString("DialogContentSomeFilesSkipped"), FormatNameList(skippedFiles)));
    }

    // ----- Dropping files on the window -----

    /// <summary>
    /// Says what a drop over the page list would do.
    /// </summary>
    /// <remarks>
    /// Files dragged in from outside the app are added (Copy). Anything else is a page being
    /// dragged within the list, which moves it (see MainWindow.Reordering.cs).
    /// </remarks>
    private void DocumentView_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Move;
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = _resourceLoader.GetString("DragDropAdd");
        e.DragUIOverride.IsContentVisible = true;
        e.DragUIOverride.IsCaptionVisible = true;
        StatusTextBlock.Text = _resourceLoader.GetString("StatusDropToAdd");
    }

    /// <summary>
    /// Adds files dropped on the window. Unsupported files are ignored.
    /// </summary>
    private async void DocumentView_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        var items = await e.DataView.GetStorageItemsAsync();
        var files = items.OfType<StorageFile>()
            .Where(file => DocumentService.IsSupportedFile(file.Path))
            .ToList();

        if (files.Count > 0)
            await AddFilesAsync(files);
    }

    // ----- Thumbnails -----

    /// <summary>
    /// Loads thumbnails for pages that don't have one yet, up to 6 at a time.
    /// </summary>
    /// <remarks>
    /// Pages from the same PDF are rendered together, so that each PDF file is opened only once.
    /// A thumbnail that fails to load only leaves its page without a preview, so failures are
    /// logged and not shown to the user.
    /// </remarks>
    private static async Task LoadThumbnailsAsync(List<DocumentItem> items)
    {
        if (items.Count == 0)
            return;

        var pagesByPdf = new Dictionary<string, List<DocumentItem>>(StringComparer.OrdinalIgnoreCase);
        var images = new List<DocumentItem>();

        foreach (var item in items)
        {
            if (item.Thumbnail != null)
                continue;

            if (item.Type == DocumentType.Image)
            {
                images.Add(item);
            }
            else if (item.Type == DocumentType.PdfPage)
            {
                var sourcePath = item.SourcePdfPath ?? item.FilePath;
                if (string.IsNullOrEmpty(sourcePath))
                    continue;

                if (!pagesByPdf.TryGetValue(sourcePath, out var pages))
                {
                    pages = [];
                    pagesByPdf[sourcePath] = pages;
                }

                pages.Add(item);
            }
        }

        const int MaxAtOnce = 6;
        using var limiter = new SemaphoreSlim(MaxAtOnce);

        var tasks = new List<Task>(images.Count + pagesByPdf.Count);
        foreach (var image in images)
            tasks.Add(LoadImageThumbnailAsync(image, limiter));

        foreach (var (sourcePath, pages) in pagesByPdf)
            tasks.Add(LoadPdfThumbnailsAsync(sourcePath, pages, limiter));

        await Task.WhenAll(tasks);
    }

    private static async Task LoadImageThumbnailAsync(DocumentItem item, SemaphoreSlim limiter)
    {
        await limiter.WaitAsync();
        try
        {
            using var stream = await OffUiStorage.OpenReadAsync(item.FilePath);

            var bitmap = new BitmapImage { DecodePixelWidth = 200 };
            await bitmap.SetSourceAsync(stream);
            item.Thumbnail = bitmap;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error loading image thumbnail: {Path}", item.FilePath);
        }
        finally
        {
            limiter.Release();
        }
    }

    /// <summary>
    /// Renders thumbnails for several pages of one PDF, opening the file once.
    /// </summary>
    private static async Task LoadPdfThumbnailsAsync(string sourcePath, List<DocumentItem> pages, SemaphoreSlim limiter)
    {
        const uint ThumbnailWidth = 200;

        await limiter.WaitAsync();
        try
        {
            if (!File.Exists(sourcePath))
                return;

            var pdf = await OffUiStorage.LoadPdfAsync(sourcePath);

            foreach (var item in pages)
            {
                if (item.PageNumber < 1 || item.PageNumber > pdf.PageCount)
                    continue;

                // Each page separately, so that one bad page doesn't cost the others their thumbnails.
                try
                {
                    using var page = pdf.GetPage((uint)(item.PageNumber - 1));
                    using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();

                    var aspectRatio = page.Size.Height / page.Size.Width;
                    var options = new Windows.Data.Pdf.PdfPageRenderOptions
                    {
                        DestinationWidth = ThumbnailWidth,
                        DestinationHeight = (uint)(ThumbnailWidth * aspectRatio),
                    };

                    await page.RenderToStreamAsync(stream, options);

                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    item.Thumbnail = bitmap;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error loading PDF page thumbnail: {Path} page {Page}", sourcePath, item.PageNumber);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error loading PDF thumbnails for: {Path}", sourcePath);
        }
        finally
        {
            limiter.Release();
        }
    }
}
