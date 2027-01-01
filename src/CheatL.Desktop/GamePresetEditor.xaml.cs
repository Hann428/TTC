using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CheatL.Core;
using Microsoft.Win32;

namespace CheatL.Desktop;

public partial class GamePresetEditor : UserControl
{
    GamePresetSession? session;
    GamePresetProfile? profile;
    GamePresetChange? preview;

    public GamePresetEditor() => InitializeComponent();

    string? ChooseJson(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "JSON 文件|*.json", CheckFileExists = true };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    void Import_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseJson("选择游戏导出的 JSON 预设") is { } path) ImportFrom(path);
    }

    internal void ImportFrom(string path)
    {
        DiscardPreview();
        try
        {
            var imported = new GamePresetSession(path);
            var fields = imported.Fields(null);
            session = imported;
            profile = null;
            SourceLabel.Text = "原预设 " + imported.SourcePath;
            ProfileLabel.Text = "";
            ActivationHint.Text = "";
            ProfileButton.IsEnabled = true;
            ShowQuickActions(null);
            PresetTitleRow.Visibility = Visibility.Collapsed;
            PresetTitle.Text = "";
            ShowFields(fields);
            PresetStatus.Text = fields.Count > 0 ? $"可编辑 {fields.Count} 项。" : "此文件没有可编辑的标量字段。";
        }
        catch (Exception error) when (FileError(error))
        {
            PresetStatus.Text = "导入未完成。 " + error.Message;
        }
    }

    void Profile_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseJson("选择独立的预设字段说明") is { } path) LoadProfileFrom(path);
    }

    internal void LoadProfileFrom(string path)
    {
        if (session == null) return;
        DiscardPreview();
        try
        {
            var candidate = GamePresetProfile.Load(path);
            var fields = session.Fields(candidate);
            string? title = session.ReadTitle(candidate);
            profile = candidate;
            ProfileLabel.Text = title == null ? candidate.Name : $"{candidate.Name} · 原标题 {title}";
            ActivationHint.Text = candidate.Activation ?? "";
            PresetTitleRow.Visibility = title == null ? Visibility.Collapsed : Visibility.Visible;
            PresetTitle.Text = "";
            ShowFields(fields);
            ShowQuickActions(candidate);
            PresetStatus.Text = candidate.QuickActions.Count > 0
                ? $"已加载字段说明，可编辑 {fields.Count} 项，另有 {candidate.QuickActions.Count} 项快速派生。"
                : $"已加载字段说明，可编辑 {fields.Count} 项。";
        }
        catch (Exception error) when (FileError(error))
        {
            PresetStatus.Text = "字段说明未加载。 " + error.Message;
        }
    }

    void ShowQuickActions(GamePresetProfile? candidate)
    {
        QuickAction.SelectedItem = null;
        QuickAction.ItemsSource = null;
        QuickAction.Items.Clear();
        QuickAction.DisplayMemberPath = "Name";
        if (candidate == null || candidate.QuickActions.Count == 0)
        {
            QuickAction.IsEnabled = false;
            return;
        }
        QuickAction.ItemsSource = candidate.QuickActions;
        QuickAction.IsEnabled = true;
    }

    void QuickAction_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (session == null || profile == null) return;
        DiscardPreview();
        if (QuickAction.SelectedItem is not GamePresetQuickAction action) return;
        try
        {
            preview = session.PreviewMany(profile, action.Changes, action.Title);
            PresetDiff.Text = preview.Preview;
            ExportButton.IsEnabled = true;
            PresetStatus.Text = $"已按「{action.Name}」生成预览（{action.Changes.Count} 项改动）。核对后导出新文件。";
        }
        catch (Exception error) when (FileError(error))
        {
            PresetStatus.Text = "无法预览。 " + error.Message;
        }
    }

    void ShowFields(IReadOnlyList<GamePresetField> fields)
    {
        PresetSearch.Clear();
        PresetSearch.IsEnabled = fields.Count > 0;
        var view = CollectionViewSource.GetDefaultView(fields);
        view.Filter = item => item is GamePresetField field
            && (field.Label.Contains(PresetSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                || field.Pointer.Contains(PresetSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        PresetFields.ItemsSource = view;
        PresetFields.SelectedIndex = fields.Count > 0 ? 0 : -1;
    }

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (PresetFields?.ItemsSource is System.ComponentModel.ICollectionView view) view.Refresh();
    }

    void Field_Changed(object sender, SelectionChangedEventArgs e)
    {
        DiscardPreview();
        var field = PresetFields.SelectedItem as GamePresetField;
        TargetRow.IsEnabled = PresetPreviewButton.IsEnabled = field != null;
        FieldNote.Text = field?.Note ?? "";
        bool useSwitch = field?.IsSwitch == true;
        SwitchTarget.Visibility = useSwitch ? Visibility.Visible : Visibility.Collapsed;
        PresetTarget.Visibility = useSwitch ? Visibility.Collapsed : Visibility.Visible;
        if (useSwitch)
            SwitchTarget.SelectedIndex = bool.Parse(field!.Current) ? 1 : 0;
        else
            PresetTarget.Text = field?.Current ?? "";
    }

    void Input_Changed(object sender, RoutedEventArgs e) => DiscardPreview();

    void DiscardPreview()
    {
        if (preview != null) PresetDiff.Text = "目标已变化，请重新预览。";
        preview = null;
        if (ExportButton != null) ExportButton.IsEnabled = false;
    }

    void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (session == null || PresetFields.SelectedItem is not GamePresetField field) return;
        DiscardPreview();
        try
        {
            string value = field.IsSwitch ? (string)((ComboBoxItem)SwitchTarget.SelectedItem).Tag : PresetTarget.Text;
            preview = session.Preview(profile, field.Pointer, value, PresetTitle.Text);
            PresetDiff.Text = preview.Preview;
            ExportButton.IsEnabled = true;
            PresetStatus.Text = "预览完成。核对改动后导出新文件。";
        }
        catch (Exception error) when (FileError(error))
        {
            PresetStatus.Text = "无法预览。 " + error.Message;
        }
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        if (session == null || preview == null) return;
        var dialog = new SaveFileDialog
        {
            Title = "保存新的预设副本",
            Filter = "预设 JSON 文件|*.json",
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = false,
            CheckPathExists = true,
            InitialDirectory = Path.GetDirectoryName(session.SourcePath) ?? "",
            FileName = Path.GetFileNameWithoutExtension(session.SourcePath) + "_ttc_copy.json",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ExportTo(dialog.FileName);
    }

    internal GamePresetExportReceipt? ExportTo(string path)
    {
        if (session == null || preview == null) return null;
        try
        {
            var receipt = session.Export(preview, path);
            PresetStatus.Text = $"已生成并核对 {receipt.Path}\n请在游戏中选用该预设后核对实际效果。";
            return receipt;
        }
        catch (Exception error) when (FileError(error))
        {
            PresetStatus.Text = "导出未确认。 " + error.Message;
            return null;
        }
    }

    static bool FileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException;
}
