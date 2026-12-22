using Gladhen3.Models;
using Microsoft.UI.Xaml;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Gladhen3;

// Undo and redo.
//
// Every undo step is a copy of the whole list as it was before a change: which rows it had, in
// which order, and the values that can be edited (rotation and section names).
public sealed partial class MainWindow
{
    /// <summary>The list at one moment. The three arrays have one entry per row.</summary>
    private sealed record ListState(DocumentItem[] Items, int[] Rotations, string[] SectionNames);

    /// <summary>
    /// How many steps are kept. Each one keeps its rows in memory, including their thumbnails.
    /// </summary>
    private const int MaxUndoSteps = 20;

    private readonly List<ListState> _undo = [];
    private readonly List<ListState> _redo = [];

    private ListState CaptureState()
    {
        return new ListState(
            [.. _documentItems],
            [.. _documentItems.Select(item => item.Rotation)],
            [.. _documentItems.Select(item => item.SectionName)]);
    }

    /// <summary>
    /// Records the list as it is now as an undo step. Call this before changing the list.
    /// </summary>
    private void RecordUndo()
    {
        PushUndo(CaptureState());
    }

    private void PushUndo(ListState state)
    {
        _undo.Add(state);
        if (_undo.Count > MaxUndoSteps)
            _undo.RemoveAt(0);

        _redo.Clear();
        UpdateUndoState();
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        await RestoreLastStateAsync(_undo, _redo, "StatusUndone", "StatusNothingToUndo");
    }

    private async void Redo_Click(object sender, RoutedEventArgs e)
    {
        await RestoreLastStateAsync(_redo, _undo, "StatusRedone", "StatusNothingToRedo");
    }

    /// <summary>
    /// Takes the last state from one history and restores it, after saving the current list to
    /// the other history.
    /// </summary>
    /// <param name="doneKey">The resource name of the message shown when it worked.</param>
    /// <param name="emptyKey">The resource name of the message shown when there is nothing to restore.</param>
    private async Task RestoreLastStateAsync(List<ListState> from, List<ListState> to, string doneKey, string emptyKey)
    {
        // Otherwise Normalize could go on rotating pages after the list is restored.
        StopNormalize();

        if (from.Count == 0)
        {
            StatusTextBlock.Text = _resourceLoader.GetString(emptyKey);
            return;
        }

        var state = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(CaptureState());

        try
        {
            await RestoreAsync(state);
            await RefreshViewerAsync();
            StatusTextBlock.Text = _resourceLoader.GetString(doneKey);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not restore the page list");
            StatusTextBlock.Text = _resourceLoader.GetString("StatusUnexpectedError");
        }

        UpdateUndoState();
    }

    private async Task RestoreAsync(ListState state)
    {
        for (var i = 0; i < state.Items.Length; i++)
        {
            var item = state.Items[i];
            item.Rotation = state.Rotations[i];
            if (item.Type == DocumentType.SectionBreak)
                item.SectionName = state.SectionNames[i];
        }

        // With the same rows, only the order can differ, and reordering keeps the selection.
        var hasSameRows = state.Items.Length == _documentItems.Count && state.Items.ToHashSet().SetEquals(_documentItems);
        if (hasSameRows)
        {
            ReorderRows(state.Items);
        }
        else
        {
            _documentItems.Clear();
            await AddItemsInBatchesAsync(state.Items);
        }

        UpdateUIState();
    }

    /// <summary>
    /// Enables the undo and redo commands when there is something to undo or redo.
    /// </summary>
    private void UpdateUndoState()
    {
        if (!_isInitialized)
            return;

        UndoButton.IsEnabled = _undo.Count > 0;
        UndoMenuItem.IsEnabled = _undo.Count > 0;
        RedoMenuItem.IsEnabled = _redo.Count > 0;
    }
}
