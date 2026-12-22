using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Gladhen3.Dialogs;

// The methods Normalize can use to tell which way up a page is: the built-in model, models that
// the user adds as ONNX files, and Windows text recognition.
public sealed partial class SettingsDialog
{
    /// <summary>The selected model, or null if a built-in method is selected.</summary>
    private OrientationModelInfo? SelectedModel => (OrientationMethodCombo.SelectedItem as ComboBoxItem)?.DataContext as OrientationModelInfo;

    private string SelectedOrientationMethod => SelectedTag(OrientationMethodCombo) ?? OrientationModels.BuiltInId;

    /// <summary>
    /// Fills the method list with the built-in model, the added models and text recognition.
    /// </summary>
    private void PopulateOrientationMethods(string selectedId)
    {
        OrientationMethodCombo.Items.Clear();
        OrientationMethodCombo.Items.Add(new ComboBoxItem { Content = _resourceLoader.GetString("SettingsOrientationBuiltIn"), Tag = OrientationModels.BuiltInId });

        foreach (var model in ListModels(selectedId))
        {
            var item = new ComboBoxItem
            {
                Content = model.LoadFailure == null
                    ? string.Format(_resourceLoader.GetString("SettingsOrientationModelFormat"), model.Name)
                    : string.Format(_resourceLoader.GetString("SettingsOrientationUnavailableFormat"), model.FileName),
                Tag = model.Id,
                DataContext = model,
            };
            ToolTipService.SetToolTip(item, model.FileName);
            OrientationMethodCombo.Items.Add(item);
        }

        OrientationMethodCombo.Items.Add(new ComboBoxItem
        {
            Content = _resourceLoader.GetString(TextRecognitionOrientation.IsAvailable
                ? "SettingsOrientationTextRecognition"
                : "SettingsOrientationTextRecognitionMissing"),
            Tag = OrientationModels.TextRecognitionId,
        });

        SelectByTag(OrientationMethodCombo, selectedId);
    }

    /// <summary>
    /// The added models. If the chosen model's file is gone, it is still listed, marked as not
    /// found, so that the user can see what happened.
    /// </summary>
    private static List<OrientationModelInfo> ListModels(string selectedId)
    {
        var models = new List<OrientationModelInfo>();
        try
        {
            models.AddRange(OrientationModels.List());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not read the model folder {Path}", OrientationModels.ModelDirectory);
        }

        if (OrientationModels.IsModel(selectedId) && !models.Exists(model => model.Id == selectedId))
        {
            var fileName = selectedId[OrientationModels.ModelPrefix.Length..];
            models.Add(new OrientationModelInfo(selectedId, fileName, null, OrientationModelFailureReason.NotFound));
        }

        return models;
    }

    private void OrientationMethodCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var model = SelectedModel;
        RemoveModelButton.IsEnabled = model != null;

        // Text recognition can't be the fallback when it is already the chosen method.
        TextRecognitionFallbackCheck.IsEnabled = SelectedOrientationMethod != OrientationModels.TextRecognitionId;

        if (model?.LoadFailure is { } failure)
        {
            ShowMessage(ModelInfoBar, InfoBarSeverity.Warning, string.Format(
                _resourceLoader.GetString("SettingsModelUnusable"), model.FileName, OrientationModelText.Reason(_resourceLoader, failure)));
        }
        else if (ModelInfoBar.Severity == InfoBarSeverity.Warning)
        {
            // The warning was about the method that was selected before.
            ModelInfoBar.IsOpen = false;
        }
    }

    private async void AddModel_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { ViewMode = PickerViewMode.List, SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".onnx");
        InitializeWithWindow.Initialize(picker, _ownerWindow);

        var fileName = string.Empty;

        void ShowFailure(string reason) => ShowMessage(ModelInfoBar, InfoBarSeverity.Error, string.Format(
            _resourceLoader.GetString("SettingsModelAddFailed"), fileName, reason));

        try
        {
            var file = await picker.PickSingleFileAsync();
            if (file == null)
                return;

            fileName = file.Name;

            // Installing a model tries it on sample pages, which can take a few seconds.
            AddModelButton.IsEnabled = false;
            ModelProgress.IsActive = true;
            ModelProgress.Visibility = Visibility.Visible;
            ShowMessage(ModelInfoBar, InfoBarSeverity.Informational, string.Format(_resourceLoader.GetString("SettingsModelChecking"), fileName));

            var installed = await Task.Run(() => OrientationModels.InstallAsync(file.Path));

            PopulateOrientationMethods(installed.Id);
            ShowMessage(ModelInfoBar, InfoBarSeverity.Success, string.Format(_resourceLoader.GetString("SettingsModelAdded"), installed.Name));
        }
        catch (OrientationModelException ex)
        {
            Log.Warning(ex, "Orientation model {File} refused ({Reason})", fileName, ex.Reason);
            ShowFailure(OrientationModelText.Reason(_resourceLoader, ex));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not add orientation model {File}", fileName);
            ShowFailure(OrientationModelText.Reason(_resourceLoader, OrientationModelFailureReason.Unknown));
        }
        finally
        {
            AddModelButton.IsEnabled = true;
            ModelProgress.IsActive = false;
            ModelProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async void RemoveModel_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedModel is not { } model)
            return;

        var name = model.Name ?? model.FileName;

        void ShowFailure(string reason) => ShowMessage(ModelInfoBar, InfoBarSeverity.Error, string.Format(
            _resourceLoader.GetString("SettingsModelRemoveFailed"), name, reason));

        try
        {
            OrientationModels.Uninstall(model.Id);

            // The file is gone even if the user cancels this dialog, so if the saved settings
            // use the model, change them now.
            if (AppSettings.Current.OrientationMethod == model.Id)
                await AppSettings.UpdateAsync(settings => settings.OrientationMethod = OrientationModels.BuiltInId);

            PopulateOrientationMethods(OrientationModels.BuiltInId);
            ShowMessage(ModelInfoBar, InfoBarSeverity.Success, string.Format(_resourceLoader.GetString("SettingsModelRemoved"), name));
        }
        catch (OrientationModelException ex)
        {
            Log.Warning(ex, "Orientation model {File} not removed ({Reason})", model.FileName, ex.Reason);
            ShowFailure(OrientationModelText.Reason(_resourceLoader, ex));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not remove orientation model {File}", model.FileName);
            ShowFailure(OrientationModelText.Reason(_resourceLoader, OrientationModelFailureReason.Unknown));
        }
    }
}
