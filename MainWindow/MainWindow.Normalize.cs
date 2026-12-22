using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Gladhen3;

// Normalize: rotates sideways and upside-down pages so that they are the right way up.
//
// OrientationDetector works out the right rotation of each page in the background. Each page is
// rotated as soon as its result arrives. The user can go on editing meanwhile: a page that was
// removed or rotated by hand after the check started is left alone.
public sealed partial class MainWindow
{
    /// <summary>
    /// One run of Normalize: the pages it checks, and what it found.
    /// </summary>
    private sealed class NormalizeRun(List<PageToCheck> pages) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        public List<PageToCheck> Pages { get; } = pages;

        /// <summary>Every result, stored by the background threads as soon as it is known.</summary>
        public ConcurrentDictionary<PageToCheck, OrientationFinding> Found { get; } = new();

        /// <summary>
        /// The results that have been applied to the list. Only used on the UI thread. If the
        /// user stops the run, this can hold fewer results than <see cref="Found"/>.
        /// </summary>
        public Dictionary<PageToCheck, OrientationFinding> Applied { get; } = [];

        public CancellationToken CancellationToken => _cancellation.Token;

        public bool IsStopped => _cancellation.IsCancellationRequested;

        public void Stop() => _cancellation.Cancel();

        public void Dispose() => _cancellation.Dispose();
    }

    /// <summary>
    /// Stores each result in <see cref="NormalizeRun.Found"/> before passing it on.
    /// </summary>
    /// <remarks>
    /// <paramref name="next"/> delivers its reports to the UI thread later, so some can still be
    /// on their way when the check ends. Storing the results here makes sure none are missed.
    /// </remarks>
    private sealed class FindingRecorder(
        NormalizeRun run,
        IProgress<(PageToCheck Page, OrientationFinding Finding)> next) : IProgress<(PageToCheck Page, OrientationFinding Finding)>
    {
        public void Report((PageToCheck Page, OrientationFinding Finding) value)
        {
            run.Found[value.Page] = value.Finding;
            next.Report(value);
        }
    }

    /// <summary>How many pages had each outcome.</summary>
    private readonly record struct NormalizeSummary(int Rotated, int AlreadyUpright, int Undecided, int NotChecked, int Failed);

    /// <summary>The run in progress, or null.</summary>
    private NormalizeRun? _normalizeRun;

    /// <summary>
    /// The pages whose orientation the last run couldn't work out. The "Select them" link
    /// selects these.
    /// </summary>
    private List<DocumentItem> _undecidedPages = [];

    /// <summary>True once the "Select them" link hides itself when the status text changes.</summary>
    private bool _hidesReviewLinkOnStatusChange;

    /// <summary>
    /// The pages to normalize: the right-clicked page or the page in the viewer, if there is
    /// one, then the pages the user selected, and otherwise every page.
    /// </summary>
    private List<DocumentItem> GetPagesToNormalize(DocumentItem? menuPage)
    {
        if (menuPage != null || IsViewerOpen)
            return GetCommandTargets(menuPage);

        var chosen = GetDeliberateSelection();
        return chosen.Count > 0 ? chosen : [.. Pages];
    }

    private async Task NormalizeAsync(List<DocumentItem> targets)
    {
        if (_normalizeRun != null)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNormalizeBusy");
            return;
        }

        // Blank pages have no right way up.
        var pages = targets
            .Where(item => item.Type is DocumentType.PdfPage or DocumentType.Image)
            .Select(PageToCheck.Of)
            .ToList();
        if (pages.Count == 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString(Pages.Count > 0 ? "StatusNormalizeNothing" : "StatusNoPagesYet");
            return;
        }

        // The whole run is one undo step, recorded before the first page is rotated.
        RecordUndo();
        var undoStep = _undo[^1];

        using var run = new NormalizeRun(pages);
        var modelFailure = await CheckPagesAsync(run);

        if (!run.IsStopped)
            ApplyRemainingResults(run);

        var summary = Summarize(run.Applied);
        if (summary.Rotated == 0)
            RemoveUnusedUndoStep(undoStep);

        Log.Information("Normalize: {Handled}/{Count} checked, {Summary}{Stopped}; {Evidence}",
            run.Applied.Count, pages.Count, summary, run.IsStopped ? ", stopped" : "",
            string.Join(", ", run.Applied.Values.GroupBy(f => f.Evidence).Select(g => $"{g.Key}={g.Count()}")));

        if (modelFailure != null)
        {
            StatusTextBlock.Text = _resourceLoader.GetString("StatusNormalizeModelFailed");
            await ShowDialogAsync(
                _resourceLoader.GetString("DialogTitleModelUnavailable"),
                string.Format(_resourceLoader.GetString("DialogContentModelUnavailable"), Dialogs.OrientationModelText.Reason(_resourceLoader, modelFailure)));
            return;
        }

        // The link is hidden whenever the status text changes, so set the text first.
        StatusTextBlock.Text = DescribeResult(summary, run);
        OfferToSelectUndecidedPages(run);

        if (summary.NotChecked > 0)
            await OfferTextRecognitionAsync(summary.NotChecked);
    }

    /// <summary>
    /// Checks the pages in the background, and rotates each one as its result arrives.
    /// </summary>
    /// <returns>Why the orientation model couldn't be used, or null if there was no such problem.</returns>
    private async Task<OrientationModelException?> CheckPagesAsync(NormalizeRun run)
    {
        // Progress runs this on the UI thread, because it is created there.
        var progress = new Progress<(PageToCheck Page, OrientationFinding Finding)>(report =>
        {
            if (run.IsStopped)
                return;

            run.Applied[report.Page] = report.Finding;
            ApplyRotation(report.Page, report.Finding);
            StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusNormalizing"), run.Applied.Count, run.Pages.Count);
        });

        var settings = AppSettings.Current;
        var options = new OrientationOptions(settings.OrientationMethod, settings.OrientationTextRecognitionFallback);

        _normalizeRun = run;
        NormalizeStopButton.Visibility = Visibility.Visible;
        SetBusy(true);
        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusNormalizing"), 0, run.Pages.Count);
        Log.Information("Normalize: checking {Count} page(s)", run.Pages.Count);

        try
        {
            await Task.Run(
                () => OrientationDetector.DetectAsync(run.Pages, options, new FindingRecorder(run, progress), run.CancellationToken),
                run.CancellationToken);
            return null;
        }
        catch (OperationCanceledException)
        {
            // The user stopped it. The caller sees that from run.IsStopped.
            return null;
        }
        catch (OrientationModelException ex)
        {
            Log.Warning(ex, "Normalize: the orientation model {Method} could not be used ({Reason})", options.Method, ex.Reason);
            return ex;
        }
        finally
        {
            NormalizeStopButton.Visibility = Visibility.Collapsed;
            SetBusy(false);
            _normalizeRun = null;
        }
    }

    /// <summary>
    /// Applies the results that were found but whose progress report hasn't arrived yet.
    /// </summary>
    private void ApplyRemainingResults(NormalizeRun run)
    {
        foreach (var (page, finding) in run.Found)
        {
            if (run.Applied.TryAdd(page, finding))
                ApplyRotation(page, finding);
        }
    }

    /// <summary>
    /// Rotates a page as found, unless it was removed or rotated since the check started.
    /// </summary>
    private void ApplyRotation(PageToCheck page, OrientationFinding finding)
    {
        if (finding.Turn is not { } rotation)
            return;

        var item = page.Item;
        if (item.Rotation == page.Rotation && _documentItems.Contains(item))
            item.Rotation = rotation;
    }

    /// <summary>
    /// Removes the undo step recorded for a run that didn't rotate anything, unless the user has
    /// made another change since.
    /// </summary>
    private void RemoveUnusedUndoStep(ListState undoStep)
    {
        if (_undo.Count == 0 || !ReferenceEquals(_undo[^1], undoStep))
            return;

        _undo.RemoveAt(_undo.Count - 1);
        UpdateUndoState();
    }

    /// <summary>
    /// Stops the run, if there is one. Pages that were already rotated stay rotated.
    /// </summary>
    private void StopNormalize()
    {
        _normalizeRun?.Stop();
    }

    private void NormalizeStop_Click(object sender, RoutedEventArgs e)
    {
        StopNormalize();
    }

    // ----- Reporting the result -----

    /// <summary>
    /// Counts the pages by outcome.
    /// </summary>
    /// <remarks>
    /// A page that the user rotated by hand during the run doesn't count as rotated.
    /// </remarks>
    private static NormalizeSummary Summarize(Dictionary<PageToCheck, OrientationFinding> applied)
    {
        int CountEvidence(OrientationEvidence evidence) => applied.Values.Count(finding => finding.Evidence == evidence);

        return new NormalizeSummary(
            Rotated: applied.Count(result => result.Value.Turn is { } rotation
                && rotation != result.Key.Rotation
                && rotation == result.Key.Item.Rotation),
            AlreadyUpright: applied.Count(result => result.Value.Turn == result.Key.Rotation),
            Undecided: CountEvidence(OrientationEvidence.Undecided),
            NotChecked: CountEvidence(OrientationEvidence.NoRecognizer),
            Failed: CountEvidence(OrientationEvidence.Failed));
    }

    /// <summary>
    /// The status text, such as "3 turned upright, 37 already upright". Outcomes that no page
    /// had are left out.
    /// </summary>
    private string DescribeResult(NormalizeSummary summary, NormalizeRun run)
    {
        var parts = new List<string>();
        void AddPart(int count, string key)
        {
            if (count > 0)
                parts.Add(string.Format(_resourceLoader.GetString(key), count));
        }

        AddPart(summary.Rotated, "NormalizeTurned");
        AddPart(summary.AlreadyUpright, "NormalizeAlreadyUpright");
        AddPart(summary.Undecided, "NormalizeLeftAlone");
        AddPart(summary.NotChecked, "NormalizeNotChecked");
        AddPart(summary.Failed, "NormalizeFailed");
        var description = string.Join(", ", parts);

        if (!run.IsStopped)
            return string.Format(_resourceLoader.GetString("StatusNormalized"), description);

        if (run.Applied.Count == 0)
            return _resourceLoader.GetString("StatusNormalizeStoppedEarly");

        return string.Format(_resourceLoader.GetString("StatusNormalizeStopped"), run.Applied.Count, run.Pages.Count, description);
    }

    /// <summary>
    /// Shows the "Select them" link if there are pages without a clear orientation. The viewer
    /// shows only one page, so there the link isn't needed.
    /// </summary>
    private void OfferToSelectUndecidedPages(NormalizeRun run)
    {
        var undecided = run.Applied.Where(result => result.Value.Turn == null).Select(result => result.Key.Item);
        _undecidedPages = InListOrder(undecided);
        if (_undecidedPages.Count == 0 || IsViewerOpen)
            return;

        // The link belongs to the status text beside it, so it goes away when that changes.
        if (!_hidesReviewLinkOnStatusChange)
        {
            StatusTextBlock.RegisterPropertyChangedCallback(
                TextBlock.TextProperty,
                (_, _) => NormalizeReviewButton.Visibility = Visibility.Collapsed);
            _hidesReviewLinkOnStatusChange = true;
        }

        NormalizeReviewButton.Visibility = Visibility.Visible;
    }

    private void NormalizeReview_Click(object sender, RoutedEventArgs e)
    {
        var pages = _undecidedPages.Where(_documentItems.Contains).ToList();
        if (pages.Count == 0)
            return;

        var view = ActiveView;
        view.SelectedItems.Clear();
        foreach (var page in pages)
            view.SelectedItems.Add(page);
        view.ScrollIntoView(pages[0]);

        StatusTextBlock.Text = string.Format(_resourceLoader.GetString("StatusSelectedPages"), pages.Count);
    }

    /// <summary>
    /// Explains that pages weren't checked because Windows has no text recognition installed,
    /// and offers to open the language settings.
    /// </summary>
    /// <remarks>
    /// Windows installs text recognition with a language, but not every language has it.
    /// Indonesian, for example, doesn't.
    /// </remarks>
    private async Task OfferTextRecognitionAsync(int pageCount)
    {
        var dialog = new ContentDialog
        {
            Title = _resourceLoader.GetString("DialogTitleNoTextRecognition"),
            Content = string.Format(_resourceLoader.GetString("DialogContentNoTextRecognition"), pageCount),
            PrimaryButtonText = _resourceLoader.GetString("DialogButtonOpenLanguageSettings"),
            CloseButtonText = _resourceLoader.GetString("DialogButtonOK"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };

        if (await Dialogs.DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary)
            await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:regionlanguage"));
    }
}
