using CheatL.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace CheatL.Desktop;

public partial class TrainerWindow
{
    internal Func<string?>? LayoutKey { get; set; }
    internal string? LayoutRoot { get; set; }
    TrainerPanelLayout? panelStore;
    string? layoutId;
    Dictionary<string,PanelPreference> preferences = new(StringComparer.Ordinal);

    internal void BindPanelLayout()
    {
        if (IsFullAttributes || LayoutKey == null) return;
        var key = LayoutKey();
        if (key == layoutId) return;
        layoutId = key;
        panelStore = null;
        preferences.Clear();
        rowOrder.Clear();
        foreach (var row in rows) row.ClearPreference();
        if (key is not { Length:64 } || !key.All(char.IsAsciiHexDigit) || LayoutRoot == null) return;
        panelStore = new TrainerPanelLayout(LayoutRoot, key);
        var saved = panelStore.Load(out bool recovered);
        if (recovered) Say(PanelLanguage.Current["Layout.Recovery"]);
        ApplyLayout(saved);
    }

    void ApplyLayout(PanelPreference[] saved)
    {
        preferences=saved.ToDictionary(p=>p.Field,StringComparer.Ordinal);
        rowOrder.Clear();
        foreach (var row in rows)
        {
            row.ClearPreference();
            ReadPreference(row, true);
        }
        rowOrder.Clear();
        var ordered=rows.Where(r=>r.PanelOrder>=0).OrderBy(r=>r.PanelOrder).ToArray();
        rowOrder.AddRange(ordered.Select(r=>r.Key));
        // Keep section ordering under the normal presentation policy.
        for (int i=0;i<rowOrder.Count;i++)
        {
            int index=rows.IndexOf(ordered[i]);
            if (index!=i) rows.Move(index,i);
        }
    }

    void ReadPreference(TrainerRow row, bool restoring=false)
    {
        if (preferences.TryGetValue(row.FieldIdentifier,out var item) && row.Mode.Field.Type==item.Type)
        {
            row.SetPreference(item);
            if (!restoring && item.Order>=0 && !rowOrder.Contains(row.Key))
            {
                int index = rows.Count(r=>r.PanelOrder>=0 && r.PanelOrder<=item.Order);
                rowOrder.Insert(Math.Min(index,rowOrder.Count),row.Key);
            }
        }
    }

    internal PanelPreference[] LayoutSnapshot() => preferences.Values.OrderBy(p=>p.Field,StringComparer.Ordinal).ToArray();

    internal bool AcceptLayout(string? key, PanelPreference[] items)
    {
        if (key == null || key != layoutId || key != LayoutKey?.Invoke() || panelStore == null) return false;
        try { panelStore.Save(items); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { Say(PanelLanguage.Current["Layout.Invalid"]); return false; }
        ApplyLayout(items);
        RefreshPresentation(true);
        UpdateFullPins();
        return true;
    }

    void RememberLayout(bool manualOrder=false)
    {
        if (IsFullAttributes || panelStore==null || layoutId!=LayoutKey?.Invoke()) return;
        var next = new Dictionary<string,PanelPreference>(preferences,StringComparer.Ordinal);
        for (int i=0;i<rows.Count;i++)
        {
            var row=rows[i];
            var p = new PanelPreference(row.FieldIdentifier,row.Mode.Field.Type,row.Pinned,row.PanelHidden,
                manualOrder ? i : row.PanelOrder,row.PanelAlias);
            if (!TrainerPanelLayout.Valid(p)) continue;
            if (p is {Pinned:false, Hidden:false, Order:-1, Alias:""}) next.Remove(p.Field);
            else next[p.Field]=p;
        }
        try
        {
            panelStore.Save(next.Values);
            preferences=next;
            if (manualOrder)
                for(int i=0;i<rows.Count;i++) rows[i].PanelOrder=i;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { Say(PanelLanguage.Current["Layout.Invalid"]); }
    }

    internal event Action<string, string>? FieldRenamed;
    bool finishingInlineRename;

    internal void BeginInlineRename(TrainerRow row)
    {
        if (!rows.Contains(row)) return;
        foreach (var other in rows)
            if (!ReferenceEquals(other, row) && other.IsRenaming) other.EndRename();
        row.BeginRename();
    }

    internal bool RenameRow(TrainerRow row, string rawAlias)
    {
        if (!rows.Contains(row)) return false;
        string alias = (rawAlias ?? "").Trim();
        var proposed = new PanelPreference(row.FieldIdentifier, row.Mode.Field.Type, row.Pinned,
            row.PanelHidden, row.PanelOrder, alias);
        if (!TrainerPanelLayout.Valid(proposed))
        {
            Say(PanelLanguage.Current["Layout.Invalid"]);
            return false;
        }
        row.SetPreference(proposed);
        RefreshPresentation(true);
        RememberLayout();
        (quickWindow ?? this).FieldRenamed?.Invoke(row.FieldIdentifier, alias);
        Say(alias.Length > 0 ? $"已重命名为「{alias}」。" : "已恢复默认名称。");
        return true;
    }

    void Rename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrainerRow row)
            BeginInlineRename(row);
    }

    void QuickFieldTitle_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.DataContext is TrainerRow row)
        {
            e.Handled = true;
            BeginInlineRename(row);
        }
    }

    void InlineRename_VisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox box && box.Visibility == Visibility.Visible)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (box.Visibility == Visibility.Visible)
                {
                    box.Focus();
                    box.SelectAll();
                }
            });
        }
    }

    void InlineRename_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: TrainerRow row } box) return;
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            CommitInlineRename(row, box.Text);
        }
        else if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            finishingInlineRename = true;
            try { row.EndRename(); }
            finally { finishingInlineRename = false; }
        }
    }

    void InlineRename_LostFocus(object sender, RoutedEventArgs e)
    {
        if (finishingInlineRename || sender is not TextBox { DataContext: TrainerRow row } box || !row.IsRenaming) return;
        CommitInlineRename(row, box.Text);
    }

    void CommitInlineRename(TrainerRow row, string rawText)
    {
        if (finishingInlineRename) return;
        finishingInlineRename = true;
        try
        {
            row.EndRename();
            string trimmed = (rawText ?? "").Trim();
            if (trimmed == row.PlayerTitle && (row.PanelAlias.Length > 0 || trimmed.Length > 0))
            {
                // Unchanged text — no-op unless user explicitly kept default
                if (trimmed == row.PanelAlias || (row.PanelAlias.Length == 0 && trimmed == PlayerCopy.Clean(row.DisplayTitle)))
                    return;
            }
            RenameRow(row, trimmed);
        }
        finally { finishingInlineRename = false; }
    }

    void SavePreference_Click(object sender,RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: TrainerRow row, Parent: WrapPanel panel } || !rows.Contains(row)) return;
        string alias = panel.Children.OfType<TextBox>().Single().Text.Trim();
        var proposed = new PanelPreference(row.FieldIdentifier,row.Mode.Field.Type,row.Pinned,
            panel.Children.OfType<CheckBox>().Single().IsChecked==true,row.PanelOrder, alias);
        if (!TrainerPanelLayout.Valid(proposed)) { Say(PanelLanguage.Current["Layout.Invalid"]); return; }
        bool aliasChanged = !string.Equals(row.PanelAlias, alias, StringComparison.Ordinal);
        row.SetPreference(proposed);
        RefreshPresentation(true);
        RememberLayout();
        if (aliasChanged) (quickWindow ?? this).FieldRenamed?.Invoke(row.FieldIdentifier, alias);
    }
}
