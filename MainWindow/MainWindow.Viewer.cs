using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace Gladhen3;

// The page viewer: one page at a time, filling the window, at any zoom.
//
// The viewer is a panel inside the main window (ViewerPanel in the XAML) rather than a dialog,
// because WinUI's ContentDialog can't be wider than 548 pixels. While it is open, the page
// commands (rotate, remove and so on) act on the page it shows.
//
// Pages are rendered to a bitmap, and rendered again at a higher resolution whenever the user
// zooms in far enough that the current bitmap would look blurry. Rendering happens in the
// background. By the time a render finishes, the user may have moved to another page, so every
// render checks it is still wanted (IsStillShowing) before it is put on screen.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
    Justification = "_viewerCancellation is disposed by CancelViewerLoad each time it is replaced and when the viewer closes; a Window is not IDisposable.")]
public sealed partial class MainWindow
{
    private enum ViewerFit
    {
        /// <summary>Zoom so the whole page fits in the window.</summary>
        Page,

        /// <summary>Zoom so the page's width fits in the window.</summary>
        Width,

        /// <summary>The zoom the user chose.</summary>
        Free,
    }

    /// <summary>
    /// The largest bitmap the viewer renders, in pixels along the page's longer side. On an A4
    /// page that is about 430 dpi, and the bitmap takes about 70 MB of memory.
    /// </summary>
    private const uint MaxRenderEdge = 5000;

    /// <summary>
    /// The space around the page, in the same units as the page size. It must match the Margin
    /// of ViewerSheet in the XAML.
    /// </summary>
    private const double SheetMargin = 24;

    /// <summary>How much one step of zooming in or out changes the zoom.</summary>
    private const double ZoomStep = 1.25;

    /// <summary>The = / + key on the main keyboard.</summary>
    private const VirtualKey PlusKey = (VirtualKey)0xBB;

    /// <summary>The - / _ key on the main keyboard.</summary>
    private const VirtualKey MinusKey = (VirtualKey)0xBD;

    /// <summary>The page on show, or null while the viewer is closed.</summary>
    private DocumentItem? _viewerItem;

    /// <summary>
    /// The page's position among all pages. If the page is removed, the viewer moves to the page
    /// that took its place.
    /// </summary>
    private int _viewerPosition;

    private ViewerFit _viewerFit = ViewerFit.Page;

    /// <summary>
    /// The zoom the viewer last set by itself, to tell it apart from a zoom the user chose.
    /// </summary>
    private double _viewerAppliedZoom = 1;

    /// <summary>
    /// Goes up by one every time a page is shown or the viewer closes. A render that started
    /// under an older number is out of date.
    /// </summary>
    private int _viewerVersion;

    /// <summary>
    /// Cancels the loading and rendering of the page on show. Only used on the UI thread, and
    /// disposed by <see cref="CancelViewerLoad"/>.
    /// </summary>
    private CancellationTokenSource? _viewerCancellation;

    /// <summary>The longer side, in pixels, of the bitmap on screen. 0 if there is none.</summary>
    private uint _viewerRenderedEdge;

    /// <summary>
    /// The longest side worth rendering for the page on show: <see cref="MaxRenderEdge"/>
    /// for a PDF page, and the image's own size for an image. 0 for a blank page.
    /// </summary>
    private uint _viewerMaxEdge;

    /// <summary>The render in progress, if any: for which page version, and how large.</summary>
    private (int Version, uint Edge) _viewerRenderInProgress;

    /// <summary>
    /// True while the code itself selects a page in the filmstrip, so that the selection change
    /// isn't mistaken for the user clicking a page.
    /// </summary>
    private bool _isSyncingFilmstrip;

    /// <summary>
    /// Source PDFs opened while the viewer is open, by path, so that moving between pages
    /// doesn't open the same file again. Cleared when the viewer closes.
    /// </summary>
    private readonly Dictionary<string, Task<Windows.Data.Pdf.PdfDocument>> _viewerDocuments = new(StringComparer.OrdinalIgnoreCase);

    private bool IsViewerOpen => _viewerItem != null;

    // ----- Opening and closing -----

    private async Task OpenViewerAsync(DocumentItem item)
    {
        if (!IsPage(item) || !_documentItems.Contains(item))
            return;

        Filmstrip.ItemsSource ??= _documentItems;
        ViewerPanel.Visibility = Visibility.Visible;

        // The "N selected" bar belongs to the page list, which the viewer covers.
        SelectionInfoPanel.Visibility = Visibility.Collapsed;

        _viewerFit = ViewerFit.Page;
        ViewerPanel.UpdateLayout();

        await ShowInViewerAsync(item, samePage: false);
        ViewerScroll.Focus(FocusState.Programmatic);
    }

    private void ViewerBack_Click(object sender, RoutedEventArgs e)
    {
        CloseViewer();
    }

    private void CloseViewer()
    {
        var lastShown = _viewerItem;
        _viewerItem = null;
        _viewerVersion++;
        CancelViewerLoad();

        ViewerPanel.Visibility = Visibility.Collapsed;
        ViewerProgress.IsActive = false;
        ReleaseViewerImage();

        // Windows.Data.Pdf.PdfDocument can't be closed or disposed. Dropping the references
        // lets it be released.
        lock (_viewerDocuments)
        {
            _viewerDocuments.Clear();
        }

        // Go back to the page that was on show, in the page list.
        if (lastShown != null && _documentItems.Contains(lastShown))
        {
            _lastFocusedItem = lastShown;
            var view = ActiveView;

            // Select it too, unless the user had several pages selected.
            if (!_isSelectMode && view.SelectedItems.Count <= 1)
                view.SelectedItem = lastShown;

            view.ScrollIntoView(lastShown);
            view.UpdateLayout();
            (view.ContainerFromItem(lastShown) as SelectorItem)?.Focus(FocusState.Programmatic);
        }

        UpdateSelectionInfo();
    }

    /// <summary>
    /// Cancels the loading and rendering in progress.
    /// </summary>
    /// <remarks>
    /// The token is cancelled before it is disposed, so a render that still holds it sees it
    /// cancelled rather than failing.
    /// </remarks>
    private void CancelViewerLoad()
    {
        var cancellation = _viewerCancellation;
        if (cancellation == null)
            return;

        _viewerCancellation = null;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    /// <summary>
    /// Shows the page again after a page command, or the page that took its place if it was removed.
    /// </summary>
    private async Task RefreshViewerAsync()
    {
        if (_viewerItem == null)
            return;

        var pages = Pages;
        if (pages.Count == 0)
        {
            CloseViewer();
            return;
        }

        var stillThere = pages.Contains(_viewerItem);
        var item = stillThere ? _viewerItem : pages[Math.Clamp(_viewerPosition, 0, pages.Count - 1)];
        await ShowInViewerAsync(item, samePage: stillThere);
    }

    // ----- Showing a page -----

    /// <summary>
    /// Shows a page in the viewer. Never throws: a page that can't be shown gets a message in
    /// its place, and the viewer keeps working.
    /// </summary>
    /// <param name="samePage">True to keep the scroll position, because the same page is shown again.</param>
    private async Task ShowInViewerAsync(DocumentItem item, bool samePage)
    {
        var version = ++_viewerVersion;
        CancelViewerLoad();
        var cancellation = _viewerCancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        _viewerItem = item;

        var pages = Pages;
        var position = 0;
        while (position < pages.Count && !ReferenceEquals(pages[position], item))
            position++;

        _viewerPosition = Math.Min(position, Math.Max(0, pages.Count - 1));
        UpdateViewerControls(pages);

        ReleaseViewerImage();
        ViewerMessage.Visibility = Visibility.Collapsed;
        ViewerProgress.IsActive = true;

        try
        {
            var (width, height, maxEdge) = await MeasureViewerPageAsync(item, cancellationToken);
            if (!IsStillShowing(item, version, cancellationToken))
                return;

            _viewerRenderedEdge = 0;
            _viewerMaxEdge = maxEdge;
            ViewerSheet.Width = width;
            ViewerSheet.Height = height;
            ViewerScroll.UpdateLayout();

            var zoom = _viewerFit == ViewerFit.Free ? ViewerScroll.ZoomFactor : ApplyViewerFit();
            if (!samePage)
                ViewerScroll.ChangeView(0, 0, null, disableAnimation: true);

            if (item.Type == DocumentType.BlankPage)
            {
                ShowViewerMessage(_resourceLoader.GetString("BlankPageName"));
                return;
            }

            await RenderViewerPageAsync(item, version, zoom, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Another page was shown, or the viewer closed.
        }
        catch (Exception ex)
        {
            if (!IsStillShowing(item, version, cancellationToken))
                return;

            Log.Warning(ex, "Viewer could not show {Name} page {Page}", item.FileName, item.PageNumber);
            ReleaseViewerImage();
            ShowViewerMessage(_resourceLoader.GetString("ViewerPageNotShown"));
        }
        finally
        {
            if (version == _viewerVersion)
                ViewerProgress.IsActive = false;
        }
    }

    /// <summary>
    /// True if <paramref name="item"/> is still the page on show, as it was when this load
    /// started. A load or render that finishes after the viewer has moved on must not be shown.
    /// </summary>
    private bool IsStillShowing(DocumentItem item, int version, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested
            && version == _viewerVersion
            && ReferenceEquals(_viewerItem, item);
    }

    private void ShowViewerMessage(string text)
    {
        ViewerMessage.Text = text;
        ViewerMessage.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Updates everything around the page: the title, the details line, "page N of M", the
    /// buttons and the filmstrip.
    /// </summary>
    private void UpdateViewerControls(IReadOnlyList<DocumentItem> pages)
    {
        var item = _viewerItem!;

        ViewerTitle.Text = item.Type == DocumentType.BlankPage ? _resourceLoader.GetString("BlankPageName") : item.FileName;
        ToolTipService.SetToolTip(ViewerTitle, string.IsNullOrEmpty(item.FilePath) ? null : item.FilePath);

        var details = item.Type switch
        {
            DocumentType.PdfPage => string.Format(_resourceLoader.GetString("ViewerDetailsPdfPage"), item.PageNumber, item.TotalPages, item.FileSize),
            DocumentType.BlankPage => _resourceLoader.GetString("ViewerDetailsBlank"),
            _ => item.FileSize,
        };
        if (item.Rotation != 0)
            details += " · " + string.Format(_resourceLoader.GetString("ViewerDetailsTurned"), item.Rotation);

        ViewerDetails.Text = details;

        ViewerCounter.Text = string.Format(_resourceLoader.GetString("ViewerCounterFormat"), _viewerPosition + 1, pages.Count);
        ViewerPreviousButton.IsEnabled = _viewerPosition > 0;
        ViewerNextButton.IsEnabled = _viewerPosition < pages.Count - 1;
        ViewerOpenButton.IsEnabled = item.Type != DocumentType.BlankPage && File.Exists(item.FilePath);

        UpdateFitToggles();
        SyncFilmstrip();
    }

    /// <summary>
    /// The page's size at 100% zoom, rotated the way it will be saved, and the longest side
    /// worth rendering.
    /// </summary>
    private async Task<(double Width, double Height, uint MaxEdge)> MeasureViewerPageAsync(DocumentItem item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        double width, height;
        uint maxEdge;

        switch (item.Type)
        {
            case DocumentType.PdfPage:
            {
                var document = await GetViewerPdfAsync(item, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                using var page = document.GetPage((uint)(item.PageNumber - 1));

                // page.Size is in device-independent pixels (1/96 inch), and already includes
                // the page's own /Rotate.
                (width, height) = (page.Size.Width, page.Size.Height);
                maxEdge = MaxRenderEdge;
                break;
            }

            case DocumentType.Image:
            {
                // Opened with OffUiStorage, because StorageFile on the UI thread can crash the
                // app (see OffUiStorage for details).
                using var stream = await OffUiStorage.OpenReadAsync(item.FilePath, cancellationToken);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);

                // "Oriented" sizes include the photo's EXIF rotation.
                (width, height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
                maxEdge = Math.Min(MaxRenderEdge, Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                break;
            }

            default:
                // The viewer shows a blank page at A4 size (in 1/96 inch). When the PDF is
                // saved, it takes the size of the page before it.
                (width, height) = (210 / 25.4 * 96, 297 / 25.4 * 96);
                maxEdge = 0;
                break;
        }

        // Add the rotation the user chose.
        if (item.Rotation is 90 or 270)
            return (height, width, maxEdge);

        return (width, height, maxEdge);
    }

    /// <summary>
    /// The page's source PDF, opened once while the viewer is open.
    /// </summary>
    private async Task<Windows.Data.Pdf.PdfDocument> GetViewerPdfAsync(DocumentItem item, CancellationToken cancellationToken)
    {
        var path = item.SourcePdfPath ?? item.FilePath;
        Task<Windows.Data.Pdf.PdfDocument> loading;
        lock (_viewerDocuments)
        {
            if (!_viewerDocuments.TryGetValue(path, out loading!) || loading.IsFaulted)
            {
                // Every page of the file shares this, so it isn't cancelled with any one page.
                loading = OffUiStorage.LoadPdfAsync(path, CancellationToken.None);
                _viewerDocuments[path] = loading;
            }
        }

        return await loading.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Renders the page again if the zoom needs a sharper bitmap. Never throws, so it can be
    /// started without waiting for it, as zoom changes do.
    /// </summary>
    private async Task TryRenderViewerPageAsync(int version, double zoom)
    {
        var item = _viewerItem;
        if (item == null || version != _viewerVersion || _viewerMaxEdge == 0)
            return;

        var cancellationToken = _viewerCancellation?.Token ?? CancellationToken.None;
        try
        {
            await RenderViewerPageAsync(item, version, zoom, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Another page was shown, or the zoom changed again.
        }
        catch (Exception ex)
        {
            // The page keeps its current bitmap. Only log it if it is still the page on show.
            if (IsStillShowing(item, version, CancellationToken.None))
                Log.Warning(ex, "Viewer could not render {Name} page {Page}", item.FileName, item.PageNumber);
        }
    }

    /// <summary>
    /// Renders the page sharp enough for <paramref name="zoom"/> and puts it on screen, unless
    /// the bitmap already on screen is sharp enough.
    /// </summary>
    private async Task RenderViewerPageAsync(DocumentItem item, int version, double zoom, CancellationToken cancellationToken)
    {
        if (!IsStillShowing(item, version, cancellationToken))
            return;

        if (item.Type == DocumentType.BlankPage || _viewerMaxEdge == 0)
            return;

        // The bitmap is never smaller than the page's size on screen at 100%. The ScrollViewer
        // applies the zoom after layout, so a smaller bitmap would be scaled up and then down
        // again, and the text would blur.
        var scale = ViewerScroll.XamlRoot?.RasterizationScale ?? 1.0;
        var neededPixels = Math.Max(ViewerSheet.Width, ViewerSheet.Height) * Math.Max(zoom, 1.0) * scale;
        var edge = (uint)Math.Clamp(Math.Ceiling(neededPixels), 64, _viewerMaxEdge);

        // Skip the render if it would be at most 10% bigger than the bitmap on screen, or if a
        // render at least this big is already running.
        if (_viewerRenderedEdge > 0 && edge <= _viewerRenderedEdge * 1.1)
            return;

        if (_viewerRenderInProgress.Version == version && _viewerRenderInProgress.Edge >= edge)
            return;

        _viewerRenderInProgress = (version, edge);
        SoftwareBitmap bitmap;
        try
        {
            bitmap = await RenderPageBitmapAsync(item, edge, cancellationToken);
        }
        finally
        {
            if (_viewerRenderInProgress == (version, edge))
                _viewerRenderInProgress = default;
        }

        // SetBitmapAsync copies the pixels, so the bitmap is disposed either way. The new
        // source is disposed too, unless it ends up on screen. The page can change during
        // either await, so the check is repeated after each.
        SoftwareBitmapSource? source = null;
        try
        {
            using (bitmap)
            {
                if (!IsStillShowing(item, version, cancellationToken))
                    return;

                source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap).AsTask(cancellationToken);
            }

            if (!IsStillShowing(item, version, cancellationToken))
                return;

            var previous = ViewerImage.Source as SoftwareBitmapSource;
            ViewerImage.Source = source;
            source = null;
            previous?.Dispose();
        }
        finally
        {
            source?.Dispose();
        }

        _viewerRenderedEdge = edge;
        Log.Debug("Viewer rendered {Edge}px for a {Width}x{Height} sheet at {Zoom:P0} zoom, scale {Scale}",
            edge, ViewerSheet.Width, ViewerSheet.Height, zoom, scale);
    }

    /// <summary>
    /// Renders the page as a bitmap <paramref name="edge"/> pixels along its longer side,
    /// rotated the way it will be saved.
    /// </summary>
    private async Task<SoftwareBitmap> RenderPageBitmapAsync(DocumentItem item, uint edge, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var rotation = item.Rotation switch
        {
            90 => BitmapRotation.Clockwise90Degrees,
            180 => BitmapRotation.Clockwise180Degrees,
            270 => BitmapRotation.Clockwise270Degrees,
            _ => BitmapRotation.None,
        };

        if (item.Type == DocumentType.PdfPage)
        {
            var document = await GetViewerPdfAsync(item, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            using var page = document.GetPage((uint)(item.PageNumber - 1));
            var scale = edge / Math.Max(page.Size.Width, page.Size.Height);

            using var rendered = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(rendered, new Windows.Data.Pdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale)),

                // BMP isn't compressed, so it is the quickest to write and read back.
                BitmapEncoderId = BitmapEncoder.BmpEncoderId,
            }).AsTask(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var decoder = await BitmapDecoder.CreateAsync(rendered).AsTask(cancellationToken);
            return await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform { Rotation = rotation },
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken);
        }

        using var stream = await OffUiStorage.OpenReadAsync(item.FilePath, cancellationToken);
        var imageDecoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);

        // The scale is worked out from the image's stored size. Its EXIF rotation doesn't
        // change the result, because the image is scaled by the same amount in both directions.
        var fit = Math.Min(1.0, edge / (double)Math.Max(imageDecoder.PixelWidth, imageDecoder.PixelHeight));
        return await imageDecoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(imageDecoder.PixelWidth * fit)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(imageDecoder.PixelHeight * fit)),
                InterpolationMode = BitmapInterpolationMode.Fant,
                Rotation = rotation,
            },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken);
    }

    /// <summary>
    /// Removes the bitmap from the screen and frees it.
    /// </summary>
    /// <remarks>
    /// It is disposed explicitly because its pixels are in unmanaged memory, which the garbage
    /// collector doesn't see, so it might keep large bitmaps around for a long time.
    /// </remarks>
    private void ReleaseViewerImage()
    {
        if (ViewerImage.Source is SoftwareBitmapSource source)
        {
            ViewerImage.Source = null;
            source.Dispose();
        }

        _viewerRenderedEdge = 0;
        _viewerMaxEdge = 0;
        _viewerRenderInProgress = default;
    }

    // ----- Moving between pages -----

    private async void ViewerPrevious_Click(object sender, RoutedEventArgs e)
    {
        await MoveViewerToAsync(_viewerPosition - 1);
    }

    private async void ViewerNext_Click(object sender, RoutedEventArgs e)
    {
        await MoveViewerToAsync(_viewerPosition + 1);
    }

    /// <summary>
    /// Shows the page at <paramref name="position"/>, or the first or last page if it is out of range.
    /// </summary>
    private async Task MoveViewerToAsync(int position)
    {
        var pages = Pages;
        if (pages.Count == 0)
            return;

        var target = pages[Math.Clamp(position, 0, pages.Count - 1)];
        if (target != _viewerItem)
            await ShowInViewerAsync(target, samePage: false);
    }

    /// <summary>
    /// Clicking a page in the filmstrip shows it.
    /// </summary>
    private async void Filmstrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingFilmstrip || !IsViewerOpen)
            return;

        if (Filmstrip.SelectedItem is DocumentItem item && IsPage(item) && item != _viewerItem)
        {
            await ShowInViewerAsync(item, samePage: false);
        }
        else
        {
            // A section divider was clicked: select the page on show again.
            SyncFilmstrip();
        }
    }

    /// <summary>
    /// Selects the page on show in the filmstrip, and scrolls to it.
    /// </summary>
    private void SyncFilmstrip()
    {
        _isSyncingFilmstrip = true;
        try
        {
            Filmstrip.SelectedItem = _viewerItem;
            if (_viewerItem != null)
                Filmstrip.ScrollIntoView(_viewerItem);
        }
        finally
        {
            _isSyncingFilmstrip = false;
        }
    }

    /// <summary>
    /// Keyboard shortcuts in the viewer.
    /// </summary>
    /// <remarks>
    /// This handles keys on their way down to the focused control (the "preview" event), before
    /// the ScrollViewer can use them. Left and Right change page only while the whole width of
    /// the page is visible; when zoomed in, they scroll as usual.
    /// </remarks>
    private async void ViewerPanel_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsViewerOpen)
            return;

        var control = IsKeyDown(VirtualKey.Control);
        var wholeWidthVisible = ViewerScroll.ScrollableWidth < 1;

        switch (e.Key)
        {
            case VirtualKey.Escape:
                e.Handled = true;
                CloseViewer();
                break;

            case VirtualKey.PageDown:
            case VirtualKey.Right when wholeWidthVisible && !control:
                e.Handled = true;
                await MoveViewerToAsync(_viewerPosition + 1);
                break;

            case VirtualKey.PageUp:
            case VirtualKey.Left when wholeWidthVisible && !control:
                e.Handled = true;
                await MoveViewerToAsync(_viewerPosition - 1);
                break;

            case VirtualKey.Home when !control:
                e.Handled = true;
                await MoveViewerToAsync(0);
                break;

            case VirtualKey.End when !control:
                e.Handled = true;
                await MoveViewerToAsync(Pages.Count - 1);
                break;

            case VirtualKey.Add:
            case PlusKey:
                e.Handled = true;
                ZoomViewerBy(ZoomStep);
                break;

            case VirtualKey.Subtract:
            case MinusKey:
                e.Handled = true;
                ZoomViewerBy(1 / ZoomStep);
                break;

            case VirtualKey.Number0 when control:
            case VirtualKey.NumberPad0 when control:
                e.Handled = true;
                SetViewerFit(ViewerFit.Page);
                break;
        }
    }

    // ----- Zoom -----

    private void ViewerZoomIn_Click(object sender, RoutedEventArgs e)
    {
        ZoomViewerBy(ZoomStep);
    }

    private void ViewerZoomOut_Click(object sender, RoutedEventArgs e)
    {
        ZoomViewerBy(1 / ZoomStep);
    }

    private void ViewerFitPage_Click(object sender, RoutedEventArgs e)
    {
        SetViewerFit(ViewerFit.Page);
    }

    private void ViewerFitWidth_Click(object sender, RoutedEventArgs e)
    {
        SetViewerFit(ViewerFit.Width);
    }

    private void SetViewerFit(ViewerFit fit)
    {
        _viewerFit = fit;
        UpdateFitToggles();
        var zoom = ApplyViewerFit();
        _ = TryRenderViewerPageAsync(_viewerVersion, zoom);
    }

    /// <summary>
    /// Zooms to fit the page or its width, as <see cref="_viewerFit"/> says.
    /// </summary>
    /// <returns>The zoom it chose.</returns>
    private double ApplyViewerFit()
    {
        var viewportWidth = ViewerScroll.ViewportWidth > 0 ? ViewerScroll.ViewportWidth : ViewerScroll.ActualWidth;
        var viewportHeight = ViewerScroll.ViewportHeight > 0 ? ViewerScroll.ViewportHeight : ViewerScroll.ActualHeight;
        if (viewportWidth <= 0 || viewportHeight <= 0 || ViewerSheet.Width <= 0)
            return ViewerScroll.ZoomFactor;

        var fitWidth = viewportWidth / (ViewerSheet.Width + (2 * SheetMargin));
        var fitHeight = viewportHeight / (ViewerSheet.Height + (2 * SheetMargin));
        var zoom = _viewerFit == ViewerFit.Width ? fitWidth : Math.Min(fitWidth, fitHeight);
        zoom = Math.Clamp(zoom, ViewerScroll.MinZoomFactor, ViewerScroll.MaxZoomFactor);

        _viewerAppliedZoom = zoom;
        ViewerScroll.ChangeView(0, 0, (float)zoom, disableAnimation: true);
        UpdateZoomText(zoom);
        return zoom;
    }

    /// <summary>
    /// Zooms in or out by <paramref name="factor"/>, keeping the middle of the view in place.
    /// </summary>
    private void ZoomViewerBy(double factor)
    {
        var current = ViewerScroll.ZoomFactor;
        var zoom = Math.Clamp(current * factor, ViewerScroll.MinZoomFactor, ViewerScroll.MaxZoomFactor);

        // The middle of the view, in unzoomed page coordinates.
        var middleX = (ViewerScroll.HorizontalOffset + (ViewerScroll.ViewportWidth / 2)) / current;
        var middleY = (ViewerScroll.VerticalOffset + (ViewerScroll.ViewportHeight / 2)) / current;

        _viewerFit = ViewerFit.Free;
        UpdateFitToggles();
        ViewerScroll.ChangeView(
            Math.Max(0, (middleX * zoom) - (ViewerScroll.ViewportWidth / 2)),
            Math.Max(0, (middleY * zoom) - (ViewerScroll.ViewportHeight / 2)),
            (float)zoom);
    }

    /// <summary>
    /// Double-clicking the page zooms in 2.5 times on that spot. Double-clicking again fits the
    /// whole page.
    /// </summary>
    private void ViewerSheet_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;

        if (_viewerFit == ViewerFit.Free)
        {
            SetViewerFit(ViewerFit.Page);
            return;
        }

        var point = e.GetPosition(ViewerSheet);
        var zoom = Math.Min(ViewerScroll.MaxZoomFactor, ViewerScroll.ZoomFactor * 2.5);

        _viewerFit = ViewerFit.Free;
        UpdateFitToggles();
        ViewerScroll.ChangeView(
            Math.Max(0, ((point.X + SheetMargin) * zoom) - (ViewerScroll.ViewportWidth / 2)),
            Math.Max(0, ((point.Y + SheetMargin) * zoom) - (ViewerScroll.ViewportHeight / 2)),
            (float)zoom);
    }

    private void ViewerScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!IsViewerOpen)
            return;

        var zoom = ViewerScroll.ZoomFactor;
        UpdateZoomText(zoom);

        // Wait until a zoom or scroll gesture has finished.
        if (e.IsIntermediate)
            return;

        // A zoom the viewer didn't set came from the user (Ctrl+mouse wheel or a pinch), so
        // stop fitting the page.
        if (_viewerFit != ViewerFit.Free && Math.Abs(zoom - _viewerAppliedZoom) > 0.01)
        {
            _viewerFit = ViewerFit.Free;
            UpdateFitToggles();
        }

        _ = TryRenderViewerPageAsync(_viewerVersion, zoom);
    }

    /// <summary>
    /// Keeps fitting the page, or its width, as the window is resized.
    /// </summary>
    private void ViewerScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsViewerOpen || _viewerFit == ViewerFit.Free)
            return;

        var zoom = ApplyViewerFit();
        _ = TryRenderViewerPageAsync(_viewerVersion, zoom);
    }

    private void UpdateZoomText(double zoom)
    {
        ViewerZoomText.Text = $"{Math.Round(zoom * 100)}%";
    }

    private void UpdateFitToggles()
    {
        ViewerFitPageToggle.IsChecked = _viewerFit == ViewerFit.Page;
        ViewerFitWidthToggle.IsChecked = _viewerFit == ViewerFit.Width;
    }

    // ----- Opening the file in another app -----

    /// <summary>
    /// Opens the page's file in the default app for its type, for example the user's PDF reader.
    /// </summary>
    private async void ViewerOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_viewerItem is not { } item || string.IsNullOrEmpty(item.FilePath))
            return;

        try
        {
            var file = await OffUiStorage.GetFileAsync(item.FilePath);
            await Launcher.LaunchFileAsync(file);
        }
        catch (Exception ex)
        {
            // Say that it failed, so the button doesn't just seem to do nothing.
            Log.Error(ex, "Could not open {Path} in another application", item.FilePath);
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
        }
    }

    /// <summary>
    /// Updates the viewer's position and its "page 3 of 10" text after the list was reordered or
    /// rows were removed. If the page on show was removed, moves on to the page in its place.
    /// </summary>
    private void ReindexViewerPage()
    {
        if (_viewerItem == null)
            return;

        if (Pages.Count == 0)
        {
            CloseViewer();
            return;
        }

        var pages = Pages.ToList();
        var position = pages.IndexOf(_viewerItem);
        if (position < 0)
        {
            position = Math.Clamp(_viewerPosition, 0, pages.Count - 1);
            _viewerItem = pages[position];
        }

        _viewerPosition = position;
        UpdateViewerControls(pages);
    }
}
