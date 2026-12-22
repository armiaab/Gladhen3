using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using WinRT.Interop;

namespace Gladhen3;

/// <summary>
/// The app's only window: the list of pages, and everything done to it.
/// </summary>
/// <remarks>
/// <para>
/// The code is split over several files:
/// - MainWindow.xaml.cs (this file): window setup, the toolbar state, grid and list views,
///   the Settings/About/Log menu items, and small helpers used everywhere.
/// - MainWindow.AddingFiles.cs: adding files from the pickers, drag and drop, and other launches.
/// - MainWindow.Saving.cs: saving the list as a PDF.
/// - MainWindow.SavingSections.cs: saving a split list as several PDFs.
/// - MainWindow.SourceCopies.cs: keeping a copy of a source PDF that is saved over.
/// - MainWindow.SizeEstimate.cs: the estimated output size shown at the bottom.
/// - MainWindow.Selection.cs: selecting pages and select mode.
/// - MainWindow.Reordering.cs: sorting, and moving pages with the mouse or the keyboard.
/// - MainWindow.Pages.cs: page commands (rotate, duplicate, remove and so on).
/// - MainWindow.Undo.cs: undo and redo.
/// - MainWindow.Sections.cs: splitting the list into sections.
/// - MainWindow.Viewer.cs: the full-window page viewer.
/// - MainWindow.Normalize.cs: turning sideways or upside-down pages the right way up.
/// </para>
/// <para>
/// Event handlers that are <c>async void</c> catch every exception at the top level and show an
/// error message instead. An exception that escapes an async void method can't be caught by
/// anyone and closes the app.
/// </para>
/// </remarks>
public sealed partial class MainWindow : Window
{
    /// <summary>
    /// Every row in the list, in order: pages, and the dividers between sections.
    /// </summary>
    private readonly ObservableCollection<DocumentItem> _documentItems = [];

    private readonly Microsoft.Windows.ApplicationModel.Resources.ResourceLoader _resourceLoader = new();

    /// <summary>True when pages are shown as a grid of thumbnails, false for the list view.</summary>
    private bool _isGridView = true;

    /// <summary>True in select mode, where every page has a check box. See MainWindow.Selection.cs.</summary>
    private bool _isSelectMode;

    /// <summary>
    /// False until the constructor has finished. Event handlers that XAML raises while the
    /// window is still being built check this and do nothing.
    /// </summary>
    private bool _isInitialized;

    /// <summary>
    /// How many operations are showing the progress bar. A save and Normalize can run at the
    /// same time, and the bar stays until both are done.
    /// </summary>
    private int _busyCount;

    /// <summary>The value of <see cref="Pages"/>, or null after the list has changed.</summary>
    private List<DocumentItem>? _pagesCache;

    /// <summary>The rows that are pages, without the section dividers.</summary>
    private IReadOnlyList<DocumentItem> Pages => _pagesCache ??= _documentItems.Where(IsPage).ToList();

    /// <summary>The grid or the list, whichever is being shown.</summary>
    private ListViewBase ActiveView => _isGridView ? DocumentGridView : DocumentListView;

    public MainWindow()
    {
        InitializeComponent();

        // DocumentItem (in Models) can't read the app's resource strings, so it is given its
        // label formats here, before any page is loaded.
        DocumentItem.DisplayNameFormat = _resourceLoader.GetString("PageDisplayNameFormat");
        DocumentItem.PageInfoFormat = _resourceLoader.GetString("PageInfoFormat");

        if (AppLog.InitializationFailure != null)
            ((FrameworkElement)Content).Loaded += ReportLoggingFailure;

        // Draw our own title bar (AppTitleBar in the XAML) instead of the standard one.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        SetWindowIcon();

        DocumentGridView.ItemsSource = _documentItems;
        DocumentListView.ItemsSource = _documentItems;

        // Every change to the list refreshes the size estimate, wherever the change came from.
        // See MainWindow.SizeEstimate.cs.
        _documentItems.CollectionChanged += DocumentItems_CollectionChanged;

        _isInitialized = true;
        ClearOriginals();
        StatusTextBlock.Text = _resourceLoader.GetString("StatusReady");
        UpdateUIState();
    }

    /// <summary>
    /// Opens the window and starts loading <paramref name="paths"/>, the files the app was
    /// started with (for example from Explorer's context menu).
    /// </summary>
    public MainWindow(IEnumerable<string> paths) : this()
    {
        if (paths?.Any() == true)
        {
            var fileNames = paths.Select(Path.GetFileName).Take(3).ToList();
            StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusLoadingNamedFiles"), string.Join(", ", fileNames));
            InitialLoad = LoadDocumentsAsync(paths);
        }
    }

    /// <summary>
    /// The loading of the files the app was started with. Already completed if there were none.
    /// </summary>
    /// <remarks>
    /// Files sent later by another launch wait for this, so that their pages come after these.
    /// </remarks>
    public Task InitialLoad { get; } = Task.CompletedTask;

    private void SetWindowIcon()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);

            appWindow.SetIcon("Assets/Square44x44Logo.png");
        }
        catch (COMException ex)
        {
            // Only the window's icon is affected, so carry on without it.
            Log.Warning(ex, "Failed to set window icon");
        }
    }

    /// <summary>
    /// Brings the toolbar, the page counts and the empty-list message up to date with the list.
    /// </summary>
    private void UpdateUIState()
    {
        if (!_isInitialized)
            return;

        RefreshSections();

        // Section dividers are rows but not pages, so a list holding only a divider is empty.
        var hasPages = Pages.Count > 0;
        FadeTo(EmptyStatePanel, hasPages ? 0 : 1);

        // Inserted blank pages are counted as PDF pages.
        var imageCount = _documentItems.Count(item => item.Type == DocumentType.Image);
        var pdfPageCount = _documentItems.Count(item => item.Type is DocumentType.PdfPage or DocumentType.BlankPage);
        ItemCountTextBlock.Text = DescribeContents(imageCount, pdfPageCount);

        SaveButton.IsEnabled = hasPages && !_isSaving;
        RotateLeftButton.IsEnabled = hasPages;
        RotateRightButton.IsEnabled = hasPages;
        NormalizeButton.IsEnabled = hasPages;
        DuplicateButton.IsEnabled = hasPages;
        RemovePagesButton.IsEnabled = hasPages;
        UpdateUndoState();
        UpdateSelectionInfo();
    }

    /// <summary>
    /// The page count shown under the title. It is split into images and PDF pages only when
    /// the list has both.
    /// </summary>
    private string DescribeContents(int imageCount, int pdfPageCount)
    {
        if (imageCount == 0 && pdfPageCount == 0)
            return string.Empty;

        if (pdfPageCount == 0)
            return string.Format(_resourceLoader.GetString("ItemCountImagesOnly"), imageCount);

        if (imageCount == 0)
            return string.Format(_resourceLoader.GetString("ItemCountPagesOnly"), pdfPageCount);

        return string.Format(_resourceLoader.GetString("ItemCountFormat"), imageCount + pdfPageCount, imageCount, pdfPageCount);
    }

    // ----- Grid view and list view -----

    private void GridViewToggle_Checked(object sender, RoutedEventArgs e)
    {
        _isGridView = true;
        UpdateViewToggle();
    }

    /// <summary>
    /// The two toggles work like radio buttons: clicking the one that is already on keeps it on.
    /// </summary>
    private void GridViewToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_isGridView && GridViewToggle != null)
            GridViewToggle.IsChecked = true;
    }

    private void ListViewToggle_Checked(object sender, RoutedEventArgs e)
    {
        _isGridView = false;
        UpdateViewToggle();
    }

    private void ListViewToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (!_isGridView && ListViewToggle != null)
            ListViewToggle.IsChecked = true;
    }

    private void SwitchToGridView_Click(object sender, RoutedEventArgs e)
    {
        _isGridView = true;
        UpdateViewToggle();
    }

    private void SwitchToListView_Click(object sender, RoutedEventArgs e)
    {
        _isGridView = false;
        UpdateViewToggle();
    }

    /// <summary>
    /// Shows the grid or the list, according to <see cref="_isGridView"/>, and sets the toggles to match.
    /// </summary>
    private void UpdateViewToggle()
    {
        if (!_isInitialized)
            return;

        if (GridViewToggle != null && ListViewToggle != null)
        {
            // Setting IsChecked here must not run the Checked handlers again.
            GridViewToggle.Checked -= GridViewToggle_Checked;
            ListViewToggle.Checked -= ListViewToggle_Checked;

            GridViewToggle.IsChecked = _isGridView;
            ListViewToggle.IsChecked = !_isGridView;

            GridViewToggle.Checked += GridViewToggle_Checked;
            ListViewToggle.Checked += ListViewToggle_Checked;
        }

        // The view being shown takes over the other view's selection.
        ListViewBase shown = _isGridView ? DocumentGridView : DocumentListView;
        ListViewBase hidden = _isGridView ? DocumentListView : DocumentGridView;
        if (!shown.SelectedItems.SequenceEqual(hidden.SelectedItems))
        {
            shown.SelectedItems.Clear();
            foreach (var item in hidden.SelectedItems)
                shown.SelectedItems.Add(item);
        }

        DocumentGridView.Visibility = _isGridView ? Visibility.Visible : Visibility.Collapsed;
        DocumentListView.Visibility = _isGridView ? Visibility.Collapsed : Visibility.Visible;
        UpdateSelectionInfo();
    }

    /// <summary>
    /// Double-clicking a page opens it in the viewer.
    /// </summary>
    private async void DocumentView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // In select mode a click toggles the check box instead.
        if (_isSelectMode)
            return;

        if (ItemFromVisual(e.OriginalSource) is { } item && IsPage(item))
            await TryOpenViewerAsync(item);
    }

    /// <summary>
    /// Opens a page in the viewer. Shows an error message if that fails.
    /// </summary>
    private async Task TryOpenViewerAsync(DocumentItem item)
    {
        try
        {
            await OpenViewerAsync(item);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error opening the viewer");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
        }
    }

    // ----- Menu items -----

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.SettingsDialog(WindowNative.GetWindowHandle(this))
        {
            XamlRoot = Content.XamlRoot,
        };

        if (await Dialogs.DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;

        if (dialog.SaveFailure != null)
        {
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleError"),
                _resourceLoader.GetString("DialogContentSettingsNotSaved"));
            return;
        }

        StatusTextBlock.Text = _resourceLoader.GetString("StatusSettingsSaved");

        // Compression and paper size change the size of the output.
        ScheduleEstimate();
    }

    private async void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Dialogs.AboutDialog
        {
            XamlRoot = Content.XamlRoot,
        };
        await Dialogs.DialogHost.ShowAsync(dialog);
    }

    /// <summary>
    /// Opens the folder with the app's log files in Explorer.
    /// </summary>
    private async void LogButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            FileService.OpenLogDirectory();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not open the log directory");
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleOpenLogsFailed"),
                _resourceLoader.GetString("DialogContentOpenLogsFailed"));
        }
    }

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        Log.Information("Application closed");
        _estimateTimer?.Stop();
        _estimateCancellation?.Cancel();
        ClearOriginals();
        App.Cleanup();
        AppLog.Shutdown();
    }

    /// <summary>
    /// Tells the user, once the window has loaded, that log files can't be written.
    /// </summary>
    private async void ReportLoggingFailure(object sender, RoutedEventArgs e)
    {
        ((FrameworkElement)Content).Loaded -= ReportLoggingFailure;

        await ShowDialogAsync(
            _resourceLoader.GetString("DialogTitleLoggingFailed"),
            string.Format(_resourceLoader.GetString("DialogContentLoggingFailed"), AppLog.Directory));
    }

    // ----- Helpers used by the other MainWindow files -----

    private static bool IsPage(DocumentItem item) => item.Type != DocumentType.SectionBreak;

    /// <summary>
    /// Shows the progress bar while an operation runs. Call it with true at the start and with
    /// false at the end.
    /// </summary>
    private void SetBusy(bool busy)
    {
        _busyCount = Math.Max(0, _busyCount + (busy ? 1 : -1));
        BusyBar.Visibility = _busyCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Shows a message with an OK button.
    /// </summary>
    /// <remarks>
    /// All dialogs go through DialogHost, which shows them one at a time. WinUI allows only one
    /// open dialog per window, and opening a second one throws an exception.
    /// </remarks>
    private async Task ShowDialogAsync(string title, object content)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = _resourceLoader.GetString("DialogButtonOK"),
            XamlRoot = Content.XamlRoot,
        };
        await Dialogs.DialogHost.ShowAsync(dialog);
    }

    /// <summary>
    /// Joins file names, one per line, for a message. Only the first 10 are listed, followed by
    /// "and N more".
    /// </summary>
    private string FormatNameList(IReadOnlyList<string> names)
    {
        const int MaxShown = 10;

        var shown = string.Join(Environment.NewLine, names.Take(MaxShown));
        if (names.Count <= MaxShown)
            return shown;

        return shown + Environment.NewLine + string.Format(_resourceLoader.GetString("NameListMoreFormat"), names.Count - MaxShown);
    }

    /// <summary>
    /// The fades currently running, by element, with the opacity each one is heading for.
    /// </summary>
    private static readonly Dictionary<UIElement, (Storyboard Storyboard, double Target)> RunningFades = [];

    /// <summary>
    /// Fades an element in or out. Once faded out, it is also collapsed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Collapsing matters for the empty-list message: it lies on top of the page list and
    /// accepts dropped files, so while merely invisible it would still catch drops.
    /// </para>
    /// <para>
    /// A fade that is still running decides what happens, not the element's current opacity.
    /// Undo, for example, can ask for a fade-in just after a fade-out started, while the opacity
    /// still reads 1. Checking the opacity would skip the fade-in and let the fade-out hide the
    /// element.
    /// </para>
    /// </remarks>
    private static void FadeTo(UIElement element, double opacity, double milliseconds = 150)
    {
        var fadingIn = opacity > 0;

        if (RunningFades.TryGetValue(element, out var running))
        {
            if (running.Target == opacity)
                return;

            running.Storyboard.Stop();
            RunningFades.Remove(element);
        }
        else
        {
            if (fadingIn && element.Visibility == Visibility.Visible && element.Opacity == opacity)
                return;

            if (!fadingIn && element.Visibility == Visibility.Collapsed)
                return;
        }

        if (fadingIn)
            element.Visibility = Visibility.Visible;

        var animation = new DoubleAnimation
        {
            To = opacity,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, element);
        Storyboard.SetTargetProperty(animation, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (RunningFades.TryGetValue(element, out var current) && current.Storyboard == storyboard)
                RunningFades.Remove(element);

            if (!fadingIn && element.Opacity <= 0.01)
                element.Visibility = Visibility.Collapsed;
        };

        RunningFades[element] = (storyboard, opacity);
        storyboard.Begin();
    }
}
