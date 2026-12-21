using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Serilog;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Gladhen3;

// The estimated size of the output PDF, shown at the bottom of the window, and the page counts of
// the sections.
//
// Estimating compresses a few sample images, which takes a moment, so it runs on a background
// thread, half a second after the list last changed. A newer estimate cancels an older one
// that is still running.
public sealed partial class MainWindow
{
    /// <summary>How long the list has to stay unchanged before an estimate starts.</summary>
    private static readonly TimeSpan EstimateDelay = TimeSpan.FromMilliseconds(500);

    private DispatcherTimer? _estimateTimer;

    /// <summary>Cancels the estimate that is running, if any.</summary>
    private CancellationTokenSource? _estimateCancellation;

    // Changes to the list often come in bursts: a whole file's pages, or a bulk edit. The work
    // below scans the whole list, so doing it once per changed row would be slow for long lists.
    // Instead, it runs once, after the burst. These remember what happened in the meantime.
    private bool _refreshQueued;
    private bool _rowsAddedOrRemoved;
    private bool _rowsMoved;

    private void DocumentItems_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // The cached list of pages (see Pages in MainWindow.Sections.cs) is out of date.
        _pagesCache = null;

        if (e.Action == NotifyCollectionChangedAction.Move)
            _rowsMoved = true;
        else
            _rowsAddedOrRemoved = true;

        if (_refreshQueued)
            return;

        // Run once the current burst of changes is over. If that can't be queued, run now.
        _refreshQueued = DispatcherQueue.TryEnqueue(RefreshAfterListChanged);
        if (!_refreshQueued)
            RefreshAfterListChanged();
    }

    private void RefreshAfterListChanged()
    {
        _refreshQueued = false;

        // Only the sections' page counts are updated here. Adding and naming section dividers is
        // left to RefreshSections, which the code that changed the list calls once it has
        // finished. A section's name depends on all the other sections, so naming them partway
        // through a change would number them wrongly.
        UpdateSectionSummaries();

        // Moving pages only changes the sizes when a page moves into another section.
        var estimate = _rowsAddedOrRemoved || (_rowsMoved && HasSections);
        _rowsAddedOrRemoved = false;
        _rowsMoved = false;

        if (estimate)
            ScheduleEstimate();
    }

    /// <summary>
    /// Shows "estimating" and starts the timer for a new estimate, cancelling any estimate
    /// still running.
    /// </summary>
    private void ScheduleEstimate()
    {
        if (!_isInitialized)
            return;

        _estimateCancellation?.Cancel();

        if (Pages.Count == 0)
        {
            _estimateTimer?.Stop();
            FadeTo(EstimatePanel, 0);
            OutputCountText.Visibility = Visibility.Collapsed;
            return;
        }

        EstimateProgress.IsActive = true;
        EstimateProgress.Visibility = Visibility.Visible;
        EstimateIcon.Visibility = Visibility.Collapsed;
        EstimatedSizeText.Text = _resourceLoader.GetString("EstimatedSizeWorking");
        FadeTo(EstimatePanel, 1);

        if (_estimateTimer == null)
        {
            _estimateTimer = new DispatcherTimer { Interval = EstimateDelay };
            _estimateTimer.Tick += EstimateTimer_Tick;
        }

        // Restarting the timer pushes the estimate back while changes keep coming.
        _estimateTimer.Stop();
        _estimateTimer.Start();
    }

    private async void EstimateTimer_Tick(object? sender, object e)
    {
        _estimateTimer?.Stop();
        await RunEstimateAsync();
    }

    /// <summary>
    /// Estimates every section's size in one go, so that the section sizes and the total agree.
    /// Never throws.
    /// </summary>
    private async Task RunEstimateAsync()
    {
        var sections = PdfSection.Split(_documentItems);
        var nonEmptySections = sections.Where(section => !section.IsEmpty).ToList();
        if (nonEmptySections.Count == 0)
            return;

        // Copies, so the user can keep editing the list while the estimate runs.
        var snapshots = nonEmptySections.Select(section => (IReadOnlyList<DocumentItem>)SnapshotItems(section.Items)).ToList();
        var settings = AppSettings.Current;

        var cancellation = new CancellationTokenSource();
        _estimateCancellation = cancellation;
        var token = cancellation.Token;

        try
        {
            var sizes = await Task.Run(() => PdfService.EstimateSectionSizes(snapshots, settings, token), token);
            if (token.IsCancellationRequested)
                return;

            long total = 0;
            for (var i = 0; i < nonEmptySections.Count && i < sizes.Count; i++)
            {
                total += sizes[i];

                if (nonEmptySections[i].BreakItem is { } divider)
                    divider.SectionEstimate = FormatEstimate(sizes[i]);
            }

            EstimateProgress.IsActive = false;
            EstimateProgress.Visibility = Visibility.Collapsed;
            EstimateIcon.Visibility = Visibility.Visible;
            EstimatedSizeText.Text = FormatEstimate(total);

            // With several output files, also say how many.
            var severalFiles = nonEmptySections.Count > 1;
            OutputCountText.Text = severalFiles
                ? string.Format(_resourceLoader.GetString("OutputFileCount"), nonEmptySections.Count)
                : string.Empty;
            OutputCountText.Visibility = severalFiles ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // A newer estimate replaced this one.
        }
        catch (Exception ex)
        {
            // The estimate is only a guide. If it fails, hide it rather than bother the user.
            Log.Warning(ex, "Could not estimate output size");
            if (!token.IsCancellationRequested)
                FadeTo(EstimatePanel, 0);
        }
        finally
        {
            if (ReferenceEquals(_estimateCancellation, cancellation))
            {
                _estimateCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private string FormatEstimate(long bytes)
    {
        return string.Format(
            _resourceLoader.GetString("EstimatedSizeFormat"),
            DocumentService.FormatFileSize((ulong)Math.Max(0, bytes)));
    }
}
