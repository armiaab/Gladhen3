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

// The image compression methods: JPEG, lossless, and codec plugins that the user adds as DLLs.
public sealed partial class SettingsDialog
{
    /// <summary>The selected plugin, or null if a built-in method is selected.</summary>
    private ImageCodecInfo? SelectedPlugin => (MethodCombo.SelectedItem as ComboBoxItem)?.DataContext as ImageCodecInfo;

    private void CompressionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Without compression, images are kept as they are, so there is no method to choose.
        // MethodCombo doesn't exist yet while the dialog is being built.
        if (MethodCombo != null)
            MethodCombo.IsEnabled = CompressionCombo.SelectedIndex != (int)PdfImageCompression.None;
    }

    /// <summary>
    /// Fills the method list with the built-in methods and the installed plugins.
    /// </summary>
    private void PopulateMethods(string selectedId)
    {
        MethodCombo.Items.Clear();
        MethodCombo.Items.Add(new ComboBoxItem { Content = _resourceLoader.GetString("SettingsMethodJpeg"), Tag = ImageCodecs.JpegId });
        MethodCombo.Items.Add(new ComboBoxItem { Content = _resourceLoader.GetString("SettingsMethodLossless"), Tag = ImageCodecs.LosslessId });

        foreach (var plugin in ListPlugins(selectedId))
        {
            var item = new ComboBoxItem
            {
                Content = plugin.LoadFailure == null
                    ? string.Format(_resourceLoader.GetString("SettingsMethodPluginFormat"), plugin.Name)
                    : string.Format(_resourceLoader.GetString("SettingsMethodUnavailableFormat"), plugin.FileName),
                Tag = plugin.Id,
                DataContext = plugin,
            };
            ToolTipService.SetToolTip(item, plugin.Filter == null ? plugin.FileName : $"{plugin.FileName} ({plugin.Filter})");
            MethodCombo.Items.Add(item);
        }

        SelectByTag(MethodCombo, selectedId);
    }

    /// <summary>
    /// The installed plugins. If the chosen plugin's file is gone, it is still listed, marked as
    /// not found, so that the user can see what happened.
    /// </summary>
    private static List<ImageCodecInfo> ListPlugins(string selectedId)
    {
        var plugins = new List<ImageCodecInfo>();
        try
        {
            plugins.AddRange(ImageCodecs.ListPlugins());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not read the codec folder {Path}", ImageCodecs.PluginDirectory);
        }

        if (ImageCodecs.IsPlugin(selectedId) && !plugins.Exists(plugin => plugin.Id == selectedId))
        {
            var fileName = selectedId[ImageCodecs.PluginPrefix.Length..];
            plugins.Add(new ImageCodecInfo(selectedId, fileName, null, null, CodecFailureReason.NotFound));
        }

        return plugins;
    }

    private void MethodCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var plugin = SelectedPlugin;
        RemoveCodecButton.IsEnabled = plugin != null;

        if (plugin?.LoadFailure is { } failure)
        {
            ShowMessage(CodecInfoBar, InfoBarSeverity.Warning, string.Format(
                _resourceLoader.GetString("SettingsCodecUnusable"), plugin.FileName, CodecText.Reason(_resourceLoader, failure)));
        }
        else if (CodecInfoBar.Severity == InfoBarSeverity.Warning)
        {
            // The warning was about the method that was selected before.
            CodecInfoBar.IsOpen = false;
        }
    }

    private async void AddCodec_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { ViewMode = PickerViewMode.List, SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".dll");
        InitializeWithWindow.Initialize(picker, _ownerWindow);

        var fileName = string.Empty;

        void ShowFailure(CodecFailureReason reason) => ShowMessage(CodecInfoBar, InfoBarSeverity.Error, string.Format(
            _resourceLoader.GetString("SettingsCodecAddFailed"), fileName, CodecText.Reason(_resourceLoader, reason)));

        try
        {
            var file = await picker.PickSingleFileAsync();
            if (file == null)
                return;

            fileName = file.Name;
            AddCodecButton.IsEnabled = false;

            var installed = await Task.Run(() => ImageCodecs.Install(file.Path));

            PopulateMethods(installed.Id);
            ShowMessage(CodecInfoBar, InfoBarSeverity.Success, string.Format(_resourceLoader.GetString("SettingsCodecAdded"), installed.Name));
        }
        catch (CodecException ex)
        {
            Log.Warning(ex, "Codec plugin {File} refused ({Reason})", fileName, ex.Reason);
            ShowFailure(ex.Reason);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not add codec plugin {File}", fileName);
            ShowFailure(CodecFailureReason.Unknown);
        }
        finally
        {
            AddCodecButton.IsEnabled = true;
        }
    }

    private async void RemoveCodec_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPlugin is not { } plugin)
            return;

        var name = plugin.Name ?? plugin.FileName;

        void ShowFailure(CodecFailureReason reason) => ShowMessage(CodecInfoBar, InfoBarSeverity.Error, string.Format(
            _resourceLoader.GetString("SettingsCodecRemoveFailed"), name, CodecText.Reason(_resourceLoader, reason)));

        try
        {
            ImageCodecs.Uninstall(plugin.Id);

            // The file is gone even if the user cancels this dialog, so if the saved settings
            // use the plugin, change them now.
            if (AppSettings.Current.ImageCodec == plugin.Id)
                await AppSettings.UpdateAsync(settings => settings.ImageCodec = ImageCodecs.JpegId);

            PopulateMethods(ImageCodecs.JpegId);
            ShowMessage(CodecInfoBar, InfoBarSeverity.Success, string.Format(_resourceLoader.GetString("SettingsCodecRemoved"), name));
        }
        catch (CodecException ex)
        {
            Log.Warning(ex, "Codec plugin {File} not removed ({Reason})", plugin.FileName, ex.Reason);
            ShowFailure(ex.Reason);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not remove codec plugin {File}", plugin.FileName);
            ShowFailure(CodecFailureReason.Unknown);
        }
    }
}
