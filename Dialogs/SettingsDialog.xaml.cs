using Gladhen3.Models;
using Gladhen3.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;
using System;
using System.Linq;

namespace Gladhen3.Dialogs;

/// <summary>
/// The settings dialog.
/// </summary>
/// <remarks>
/// <para>
/// The code is split over several files:
/// - SettingsDialog.xaml.cs (this file): loading and saving the settings, paper size, margins and language.
/// - SettingsDialog.Codecs.cs: the image compression methods, including adding and removing plugins.
/// - SettingsDialog.OrientationModels.cs: the methods Normalize can use, including adding and removing models.
/// </para>
/// <para>
/// Most combo boxes list the values of an enum in the same order as the enum, so their
/// SelectedIndex is the enum value. The items in the XAML must keep that order.
/// </para>
/// <para>
/// Messages are shown inside this dialog, because WinUI can't open a second dialog on top of it.
/// </para>
/// </remarks>
public sealed partial class SettingsDialog : ContentDialog
{
    private readonly Microsoft.Windows.ApplicationModel.Resources.ResourceLoader _resourceLoader = new();
    private readonly nint _ownerWindow;

    /// <summary>The unit that the paper width and height are in now.</summary>
    private UnitSize _sizeUnit;

    /// <summary>The unit that the margins are in now.</summary>
    private UnitSize _marginUnit;

    /// <param name="ownerWindow">The handle of the main window. The file pickers need it.</param>
    public SettingsDialog(nint ownerWindow)
    {
        _ownerWindow = ownerWindow;
        InitializeComponent();
        LoadSettings();
    }

    /// <summary>
    /// Why the settings couldn't be saved, or null. The caller tells the user once this dialog
    /// has closed.
    /// </summary>
    public Exception? SaveFailure { get; private set; }

    // ----- Loading and saving -----

    private void LoadSettings()
    {
        var settings = AppSettings.Current;

        PaperSizeCombo.SelectedIndex = (int)settings.PaperSize;
        OrientationCombo.SelectedIndex = (int)settings.Orientation;
        MarginCombo.SelectedIndex = (int)settings.Margin;
        CompressionCombo.SelectedIndex = (int)settings.ImageCompression;
        PopulateMethods(settings.ImageCodec);
        PopulateOrientationMethods(settings.OrientationMethod);
        TextRecognitionFallbackCheck.IsChecked = settings.OrientationTextRecognitionFallback;
        SelectCurrentLanguage();

        // Set each unit before its values: changing the unit converts the values in the boxes.
        UnitCombo.SelectedIndex = (int)settings.CustomSizeUnit;
        _sizeUnit = settings.CustomSizeUnit;
        WidthBox.Value = settings.CustomWidth;
        HeightBox.Value = settings.CustomHeight;

        MarginUnitCombo.SelectedIndex = (int)settings.CustomMarginUnit;
        _marginUnit = settings.CustomMarginUnit;
        LeftMarginBox.Value = settings.CustomMarginLeft;
        RightMarginBox.Value = settings.CustomMarginRight;
        TopMarginBox.Value = settings.CustomMarginTop;
        BottomMarginBox.Value = settings.CustomMarginBottom;

        UpdateUnitLabels();
    }

    private async void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The deferral keeps the dialog open until the settings have been written.
        var deferral = args.GetDeferral();
        SaveFailure = null;

        try
        {
            // SaveAsync makes this copy the current settings only after writing it to disk, so
            // a failed save changes nothing.
            var settings = AppSettings.Current.Clone();
            ReadControlsInto(settings);
            await AppSettings.SaveAsync(settings);
            SaveLanguage();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save settings");
            SaveFailure = ex;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void ReadControlsInto(AppSettings settings)
    {
        settings.PaperSize = (PdfPaperSize)PaperSizeCombo.SelectedIndex;
        settings.Orientation = (PdfPaperOrientation)OrientationCombo.SelectedIndex;
        settings.Margin = (PdfPageMargin)MarginCombo.SelectedIndex;
        settings.ImageCompression = (PdfImageCompression)CompressionCombo.SelectedIndex;
        settings.ImageCodec = SelectedTag(MethodCombo) ?? ImageCodecs.JpegId;
        settings.OrientationMethod = SelectedOrientationMethod;
        settings.OrientationTextRecognitionFallback = TextRecognitionFallbackCheck.IsChecked == true;

        if (settings.PaperSize == PdfPaperSize.Custom)
        {
            settings.CustomSizeUnit = (UnitSize)UnitCombo.SelectedIndex;
            settings.CustomWidth = WidthBox.Value;
            settings.CustomHeight = HeightBox.Value;
        }

        if (settings.Margin == PdfPageMargin.Custom)
        {
            settings.CustomMarginUnit = (UnitSize)MarginUnitCombo.SelectedIndex;
            settings.CustomMarginLeft = LeftMarginBox.Value;
            settings.CustomMarginRight = RightMarginBox.Value;
            settings.CustomMarginTop = TopMarginBox.Value;
            settings.CustomMarginBottom = BottomMarginBox.Value;
        }
    }

    /// <summary>
    /// The Tag of the selected item, which holds the value the item stands for.
    /// </summary>
    private static string? SelectedTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    /// <summary>
    /// Selects the item with this Tag, or the first item if there is none.
    /// </summary>
    private static void SelectByTag(ComboBox combo, string tag)
    {
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == tag)
            ?? combo.Items[0];
    }

    private static void ShowMessage(InfoBar bar, InfoBarSeverity severity, string message)
    {
        bar.Severity = severity;
        bar.Message = message;
        bar.IsOpen = true;
    }

    // ----- Language -----

    // Windows stores the chosen language, not our settings file, because it must be known before
    // the first window is created. A change takes effect the next time the app starts. The
    // Windows App SDK has a property with the same name, but that one is forgotten when the app
    // closes.

    private void SelectCurrentLanguage()
    {
        // Compare only the first part of the code: Windows stores "id-ID" as "id".
        var language = LanguagePart(Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride);

        LanguageCombo.SelectedItem = LanguageCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => LanguagePart((string)item.Tag) == language)
            ?? LanguageCombo.Items[0];
    }

    private void SaveLanguage()
    {
        Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = SelectedTag(LanguageCombo) ?? string.Empty;
    }

    /// <summary>
    /// The language in a code such as "en-US", without the country: "en".
    /// </summary>
    private static string LanguagePart(string? code)
    {
        return string.IsNullOrEmpty(code) ? string.Empty : code.Split('-')[0].ToLowerInvariant();
    }

    // ----- Paper size and margins -----

    // The XAML can raise the SelectionChanged events below while the dialog is still being
    // built. The null checks are for controls that don't exist yet at that point.

    private void PaperSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomSizePanel != null)
            CustomSizePanel.Visibility = VisibleIf(PaperSizeCombo.SelectedIndex == (int)PdfPaperSize.Custom);
    }

    private void MarginCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomMarginPanel != null)
            CustomMarginPanel.Visibility = VisibleIf(MarginCombo.SelectedIndex == (int)PdfPageMargin.Custom);
    }

    private static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void UnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WidthBox == null)
            return;

        UpdateUnitLabels();

        var newUnit = (UnitSize)UnitCombo.SelectedIndex;
        ConvertValues(_sizeUnit, newUnit, WidthBox, HeightBox);
        _sizeUnit = newUnit;
    }

    private void MarginUnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LeftMarginBox == null)
            return;

        var newUnit = (UnitSize)MarginUnitCombo.SelectedIndex;
        ConvertValues(_marginUnit, newUnit, LeftMarginBox, RightMarginBox, TopMarginBox, BottomMarginBox);
        _marginUnit = newUnit;
    }

    private void UpdateUnitLabels()
    {
        var unitName = _resourceLoader.GetString((UnitSize)UnitCombo.SelectedIndex switch
        {
            UnitSize.Inch => "UnitInch",
            UnitSize.Point => "UnitPoint",
            _ => "UnitMillimetre",
        });

        if (WidthUnitLabel != null)
            WidthUnitLabel.Text = unitName;
        if (HeightUnitLabel != null)
            HeightUnitLabel.Text = unitName;
    }

    /// <summary>
    /// Converts the values in these boxes to another unit, so that they stay the same size.
    /// </summary>
    private static void ConvertValues(UnitSize from, UnitSize to, params NumberBox[] boxes)
    {
        if (from == to)
            return;

        foreach (var box in boxes)
            box.Value = box.Value * MillimetresPer(from) / MillimetresPer(to);
    }

    private static double MillimetresPer(UnitSize unit) => unit switch
    {
        UnitSize.Inch => 25.4,
        UnitSize.Point => 25.4 / 72,
        _ => 1,
    };

    private void PresetA4_Click(object sender, RoutedEventArgs e) => SetCustomSize(UnitSize.Millimetre, 210, 297);

    private void PresetLetter_Click(object sender, RoutedEventArgs e) => SetCustomSize(UnitSize.Inch, 8.5, 11);

    private void PresetA5_Click(object sender, RoutedEventArgs e) => SetCustomSize(UnitSize.Millimetre, 148, 210);

    private void Preset4x6_Click(object sender, RoutedEventArgs e) => SetCustomSize(UnitSize.Inch, 4, 6);

    private void SetCustomSize(UnitSize unit, double width, double height)
    {
        UnitCombo.SelectedIndex = (int)unit;
        WidthBox.Value = width;
        HeightBox.Value = height;
    }
}
