using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CheatL.Core;
using CheatL.Core.SaveFiles;

namespace CheatL.Desktop;

public partial class SaveEditorPanel : UserControl
{
    readonly TreeView structure = new();
    readonly TabControl views = new();
    readonly TabItem fieldView = new();
    readonly TabItem structureView = new() { IsEnabled = false };
    readonly TabItem diffView = new() { IsEnabled = false };
    readonly TabItem backupView = new();
    SaveFieldNode? structureRoot;

    public SaveEditorPanel()
    {
        InitializeComponent();
        BuildReviewViews();
        SetFormatHelp();
        PreviewKeyDown += (_, e) =>
        {
            if (!e.Handled && HandleSaveKey(e.Key, Keyboard.Modifiers, e.OriginalSource, e.IsRepeat)) e.Handled = true;
        };
        AttachResetMenu(SaveFields, "");
        AttachResetMenu(DataTableFields, "table-");
        EnableFreeColumnResize(SaveFields);
        EnableFreeColumnResize(DataTableFields);
        UpdateEditorMode();
    }

    // Star-sized columns keep initial layout fitted to any viewport without horizontal overflow,
    // but block users from dragging columns wider once neighbors hit MinWidth.
    // Switching columns to their current pixel widths on header-gripper drag unlocks unrestricted widening + horizontal scroll.
    static void EnableFreeColumnResize(DataGrid grid)
    {
        grid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not Thumb thumb) return;
            DependencyObject? cur = thumb;
            while (cur != null && cur is not DataGridColumnHeader)
                cur = VisualTreeHelper.GetParent(cur);
            if (cur is not DataGridColumnHeader) return;
            foreach (var col in grid.Columns)
            {
                if (col.Width.IsStar && col.ActualWidth > 0)
                    col.Width = new DataGridLength(col.ActualWidth, DataGridLengthUnitType.Pixel);
            }
        }), handledEventsToo: true);
    }

    void AttachResetMenu(DataGrid grid, string prefix)
    {
        var menu = new ContextMenu();
        var one = new MenuItem();
        var all = new MenuItem();
        PanelLanguage.Bind(one, HeaderedItemsControl.HeaderProperty, "Draft.ResetOne");
        PanelLanguage.Bind(all, HeaderedItemsControl.HeaderProperty, "Draft.ResetAll");
        one.Click += (_, _) => Command?.Invoke(prefix + "reset-one");
        all.Click += (_, _) => Command?.Invoke(prefix + "reset-all");
        menu.Items.Add(one);
        menu.Items.Add(all);
        if (grid == SaveFields)
        {
            var batch = new MenuItem();
            PanelLanguage.Bind(batch, HeaderedItemsControl.HeaderProperty, "Main.BatchApply");
            PanelLanguage.Bind(batch, ToolTipProperty, "Save.FilterFields");
            var operand = new TextBox { MinWidth = 128, MaxLength = 128, Margin = new Thickness(4) };
            PanelLanguage.Bind(operand, AutomationProperties.NameProperty, "GameCfg.TargetValue");
            batch.Items.Add(new MenuItem { Header = operand, StaysOpenOnClick = true });
            foreach (var (symbol, operation) in new[] { ("=", "set"), ("×", "multiply"), ("+", "add") })
            {
                var item = new MenuItem();
                PanelLanguage.Bind(item, HeaderedItemsControl.HeaderProperty, "Save.BatchName", symbol + " N");
                item.Click += (_, _) => BatchRequested?.Invoke(operation, operand.Text);
                batch.Items.Add(item);
            }
            batch.SubmenuOpened += (_, _) => { operand.Clear(); operand.Focus(); };
            menu.Opened += (_, _) => batch.IsEnabled = grid.SelectedItem != null;
            menu.Items.Add(batch);
        }
        grid.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(grid, source) is DataGridRow row)
                grid.SelectedItem = row.Item;
        };
        menu.Opened += (_, _) => one.IsEnabled = grid.SelectedItem != null;
        grid.ContextMenu = menu;
    }

    internal event Action<string>? Command;
    internal event Action<string, string>? BatchRequested;
    internal event Action<object>? ApplyRow;
    internal event Action<string>? FileDropped;

    void SaveEditor_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
            e.Effects = DragDropEffects.Copy;
        else
            e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    void SaveEditor_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths && !string.IsNullOrWhiteSpace(paths[0]))
        {
            e.Handled = true;
            FileDropped?.Invoke(paths[0]);
        }
    }

    internal bool HandleSaveKey(Key key, ModifierKeys modifiers, object source, bool repeat)
    {
        if (!IsEnabled || SaveEditorMode.IsDropDownOpen || SaveFieldStatus.IsDropDownOpen) return false;
        bool table = SaveEditorMode.SelectedIndex == 1;
        var search = table ? DataTableSearch : SaveFieldFilter;
        if (modifiers == ModifierKeys.None && key == Key.F5 && !repeat && !table)
        {
            Command?.Invoke("reload");
            return true;
        }
        if (modifiers == ModifierKeys.Control && key is Key.Z or Key.Y && source is not TextBoxBase)
        {
            var button = key == Key.Z ? UndoDraft : RedoDraft;
            if (!repeat && button.IsEnabled && HistoryBar.Visibility == Visibility.Visible)
                RunHistory((string)button.Tag);
            return true;
        }
        if (key == Key.F && modifiers == ModifierKeys.Control)
        {
            if (!table) views.SelectedItem = fieldView;
            search.BringIntoView();
            search.Focus();
            search.SelectAll();
            return true;
        }
        if (modifiers != ModifierKeys.None) return false;
        if (key == Key.Escape && search.Text.Length != 0 &&
            (source == search || (!table && SaveFields.IsKeyboardFocusWithin)))
        {
            search.Clear();
            return true;
        }
        // Only a draft editor owns Enter. Leave IME composition, check boxes and grid navigation alone.
        if (key != Key.Enter || table || views.SelectedItem != fieldView ||
            source is not TextBox { IsEnabled: true, IsReadOnly: false, DataContext: { } item } box ||
            ItemsControl.ContainerFromElement(SaveFields, box) is not DataGridRow row ||
            !ReferenceEquals(row.Item, item)) return false;
        if (!repeat)
        {
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            ApplyRow?.Invoke(item);
        }
        return true;
    }
    internal event Action? FilterChanged;
    internal event Action? BackupSelected;
    internal event Action? StructureSelected;
    internal event Action? TableFilterChanged;
    internal event Action? TableSortChanged;
    internal event Action? TableRowSelected;
    internal event Action? TableBackupSelected;
    internal event Action? TableCandidateSelected;
    internal event Action? SaveCandidateSelected;
    internal SaveFieldNode? SelectedStructure { get; private set; }
    internal bool StructureAvailable => structureView.IsEnabled;
    internal bool ShowingDiff => views.SelectedItem == diffView;
    internal Button CompareBackupButton { get; } = new()
    {
        Tag = "preview-restore", IsEnabled = false, Margin = new(0, 0, 0, 5)
    };
    internal Button PromoteBinaryDiffButton { get; } = new()
    {
        Tag = "binary-promote-diff", IsEnabled = false, Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 5)
    };

    internal Button SlotLocate { get; } = new()
    {
        Tag="slot-locate", Visibility=Visibility.Collapsed, HorizontalAlignment=HorizontalAlignment.Left, Margin=new(0,0,0,5)
    };

    internal TextBox SlotSearch { get; } = new() { Width=150, MaxLength=256, Margin=new(4,0,8,4) };
    internal CheckBox SlotNumeric { get; } = new() { Margin=new(0,0,10,4), VerticalAlignment=VerticalAlignment.Center };
    readonly WrapPanel slotFilters = new() { Visibility=Visibility.Collapsed };

    internal void FocusDraft(object row, bool editable)
    {
        SaveFields.ScrollIntoView(row);
        if (!editable) return;
        var column = SaveFields.Columns[^1];
        SaveFields.ScrollIntoView(row, column);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!ReferenceEquals(SaveFields.SelectedItem, row) || !SaveFields.IsVisible) return;
            if (column.GetCellContent(row) is ContentPresenter presenter)
            {
                presenter.ApplyTemplate();
                if (VisualTreeHelper.GetChildrenCount(presenter) > 0 &&
                    VisualTreeHelper.GetChild(presenter, 0) is TextBox { IsEnabled: true } box)
                { box.Focus(); box.SelectAll(); }
            }
        });
    }

    internal void ShowSlotNavigation(bool enabled, bool canLocate = true)
    {
        slotFilters.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled)
        {
            if (SaveDiff.Items.Filter != null) SaveDiff.Items.Filter = null;
            SlotNumeric.IsChecked = false;
            SlotSearch.Clear();
        }
        SlotLocate.Visibility=enabled && canLocate?Visibility.Visible:Visibility.Collapsed;
        PanelLanguage.Bind(SaveDiff.Columns[3],DataGridColumn.HeaderProperty,enabled?"Wave18.Current":"Save.Old");
        PanelLanguage.Bind(SaveDiff.Columns[4],DataGridColumn.HeaderProperty,enabled?"Wave18.Other":"Save.New");
    }

    internal void SlotFields() => views.SelectedItem=fieldView;

    void BuildReviewViews()
    {
        PanelLanguage.Bind(fieldView, TabItem.HeaderProperty, "Save.FieldView");
        PanelLanguage.Bind(structureView, TabItem.HeaderProperty, "Save.StructureView");
        PanelLanguage.Bind(diffView, TabItem.HeaderProperty, "Save.CompareView");
        PanelLanguage.Bind(backupView, TabItem.HeaderProperty, "Save.BackupHistory");
        PanelLanguage.Bind(CompareBackupButton, Button.ContentProperty, "Save.RestoreDiff");
        PanelLanguage.Bind(PromoteBinaryDiffButton, Button.ContentProperty, "Save.PromoteBinaryDiff");
        PromoteBinaryDiffButton.Style = (Style)Resources["SaveActionPrimaryButton"];
        PromoteBinaryDiffButton.Click += Command_Click;
        var fieldPanel = (DockPanel)SaveFields.Parent;
        var content = (Border)fieldPanel.Parent;
        content.Child = null;
        fieldView.Content = fieldPanel;
        views.SetResourceReference(BackgroundProperty, "ThemeSurface");
        views.SetResourceReference(BorderBrushProperty, "ThemeLine");

        PanelLanguage.Bind(structure, AutomationProperties.NameProperty, "Save.TreeName");
        structure.SetResourceReference(BackgroundProperty, "ThemeSurface");
        structure.SetResourceReference(BorderBrushProperty, "ThemeLine");
        VirtualizingPanel.SetIsVirtualizing(structure, true);
        VirtualizingPanel.SetVirtualizationMode(structure, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(structure, true);
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        label.SetBinding(TextBlock.TextProperty, new MultiBinding
        {
            Bindings = { new Binding(nameof(SaveFieldNode.DisplayKey)), new Binding(nameof(SaveFieldNode.ValueType)),
                new Binding(nameof(SaveFieldNode.RawValue)) },
            StringFormat = "{0}  ·  {1}  {2}"
        });
        label.SetBinding(ToolTipProperty, new MultiBinding
        {
            Bindings = { new Binding(nameof(SaveFieldNode.Path)), new Binding(nameof(SaveFieldNode.RawValue)) },
            StringFormat = "{0}\n{1}"
        });
        structure.ItemTemplate = new HierarchicalDataTemplate(typeof(SaveFieldNode))
        {
            ItemsSource = new Binding(nameof(SaveFieldNode.Children)),
            VisualTree = label
        };
        var nodeStyle = new Style(typeof(TreeViewItem), structure.TryFindResource(typeof(TreeViewItem)) as Style);
        var rootNode = new DataTrigger { Binding = new Binding(nameof(SaveFieldNode.Path)), Value = "" };
        rootNode.Setters.Add(new Setter(TreeViewItem.IsExpandedProperty, true));
        nodeStyle.Triggers.Add(rootNode);
        structure.ItemContainerStyle = nodeStyle;
        structure.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is not SaveFieldNode node) return;
            SelectedStructure = node;
            StructureSelected?.Invoke();
        };
        var locate = new Button { HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 5) };
        PanelLanguage.Bind(locate, Button.ContentProperty, "Save.ViewFields");
        locate.Click += (_, _) =>
        {
            views.SelectedItem = fieldView;
            StructureSelected?.Invoke();
        };
        var treePanel = new DockPanel();
        DockPanel.SetDock(locate, Dock.Top);
        treePanel.Children.Add(locate);
        treePanel.Children.Add(structure);
        structureView.Content = treePanel;

        ((Panel)SaveDiff.Parent).Children.Remove(SaveDiff);
        SaveDiff.MaxHeight = double.PositiveInfinity;
        SaveDiff.Margin = new Thickness(0);
        SaveDiff.SetResourceReference(BackgroundProperty,"ThemeSurface");
        SaveDiff.HeadersVisibility=DataGridHeadersVisibility.Column;
        SaveDiff.MinColumnWidth=84;
        SaveDiff.ColumnHeaderStyle = SaveFields.ColumnHeaderStyle;
        SaveDiff.Columns.Clear();
        SaveDiff.Columns.Add(ReviewColumn("Save.Change", "Change", 0.65));
        SaveDiff.Columns.Add(ReviewColumn("Save.FieldName", "Field", 1.15));
        SaveDiff.Columns.Add(ReviewColumn("Save.Path", "Path", 1.8));
        SaveDiff.Columns.Add(ReviewColumn("Save.Old", "Before", 1.5));
        SaveDiff.Columns.Add(ReviewColumn("Save.New", "After", 1.5));
        var diffPanel = new DockPanel();
        DockPanel.SetDock(PromoteBinaryDiffButton, Dock.Top);
        diffPanel.Children.Add(PromoteBinaryDiffButton);
        PanelLanguage.Bind(SlotLocate,Button.ContentProperty,"Wave18.Find");
        SlotLocate.Click+=Command_Click;
        var pathLabel = new Label { Target = SlotSearch, Padding = new(0,3,2,0) };
        pathLabel.SetResourceReference(ForegroundProperty,"ThemeText");
        SlotNumeric.SetResourceReference(ForegroundProperty,"ThemeText");
        PanelLanguage.Bind(pathLabel, ContentControl.ContentProperty, "Gap.Path");
        PanelLanguage.Bind(SlotSearch, AutomationProperties.NameProperty, "Gap.Path");
        PanelLanguage.Bind(SlotNumeric, ContentControl.ContentProperty, "Gap.Numbers");
        PanelLanguage.Bind(SlotNumeric, AutomationProperties.NameProperty, "Gap.Numbers");
        void ApplyFilter(object? sender, RoutedEventArgs e)
        {
            if (slotFilters.Visibility != Visibility.Visible) return;
            CollectionViewSource.GetDefaultView(SaveDiff.ItemsSource)?.Refresh();
            if (SaveDiff.Items.Count != 0 && SaveDiff.SelectedIndex < 0) SaveDiff.SelectedIndex = 0;
        }
        SlotSearch.TextChanged += ApplyFilter;
        SlotNumeric.Checked += ApplyFilter;
        SlotNumeric.Unchecked += ApplyFilter;
        SaveDiff.MouseDoubleClick += (_, e) =>
        {
            if (SlotLocate.IsVisible && e.OriginalSource is DependencyObject origin &&
                ItemsControl.ContainerFromElement(SaveDiff,origin) is DataGridRow)
                SlotLocate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        slotFilters.Children.Add(pathLabel);
        slotFilters.Children.Add(SlotSearch);
        slotFilters.Children.Add(SlotNumeric);
        slotFilters.Children.Add(SlotLocate);
        DockPanel.SetDock(slotFilters,Dock.Top);
        diffPanel.Children.Add(slotFilters);
        diffPanel.Children.Add(SaveDiff);
        diffView.Content = diffPanel;

        var history = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            CanUserDeleteRows = false, SelectionMode = DataGridSelectionMode.Single,
            SelectionUnit = DataGridSelectionUnit.FullRow, ColumnHeaderStyle = SaveFields.ColumnHeaderStyle
        };
        PanelLanguage.Bind(history, AutomationProperties.NameProperty, "Save.Restorable");
        history.Columns.Add(ReviewColumn("Save.BackupTime", "Created", 1.4));
        history.Columns.Add(ReviewColumn("SHA-256", "Fingerprint", 2));
        history.Columns.Add(ReviewColumn("Save.Verification", "Verification", 1.4));
        history.Columns.Add(ReviewColumn("Save.BackupPath", "BackupPath", 3));
        history.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(ItemsControl.ItemsSource)) { Source = SaveBackupHistory });
        history.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(Selector.SelectedItem))
        {
            Source = SaveBackupHistory, Mode = BindingMode.TwoWay
        });
        CompareBackupButton.Click += Command_Click;
        var backupPanel = new DockPanel();
        DockPanel.SetDock(CompareBackupButton, Dock.Top);
        backupPanel.Children.Add(CompareBackupButton);
        backupPanel.Children.Add(history);
        backupView.Content = backupPanel;

        views.Items.Add(fieldView);
        views.Items.Add(structureView);
        views.Items.Add(diffView);
        views.Items.Add(backupView);
        views.SelectedItem = fieldView;
        content.Child = views;
    }

    static DataGridTextColumn ReviewColumn(string header, string property, double width)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding(property)));
        var column = new DataGridTextColumn
        {
            Binding = new Binding(property),
            Width = new DataGridLength(width, DataGridLengthUnitType.Star),
            ElementStyle = style
        };
        if (header == "SHA-256") column.Header = header;
        else PanelLanguage.Bind(column, DataGridColumn.HeaderProperty, header);
        return column;
    }

    internal void ShowStructure(SaveDocument? document)
    {
        ShowStructureNodes(document != null && (document.BinaryInspection != null || GameConfigReview.SupportsStructure(document.Format)) ? document.Fields : []);
    }

    internal void ShowStructureNodes(IReadOnlyList<SaveFieldNode> fields)
    {
        SelectedStructure = null;
        structureRoot = fields.Count > 0
            ? new("", "全部字段", SaveFormatBadge.Text, "", false, "", fields) : null;
        structure.ItemsSource = structureRoot is { } root ? new[] { root } : null;
        structureView.IsEnabled = structureRoot != null;
        views.SelectedItem = fieldView;
        StructureSelected?.Invoke();
    }

    internal async Task<bool> LocateField(SaveFieldNode field)
    {
        var path = new List<SaveFieldNode>();
        if (structureRoot == null || !FindField(structureRoot, field, path)) return false;
        views.SelectedItem = structureView;
        ItemsControl owner = structure;
        foreach (var node in path)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            owner.ApplyTemplate();
            structure.UpdateLayout();
            int index = 0;
            while (index < owner.Items.Count && !ReferenceEquals(owner.Items[index], node)) index++;
            if (index == owner.Items.Count) return false;
            if (owner.ItemContainerGenerator.ContainerFromIndex(index) == null)
            {
                ItemsHost(owner, owner)?.BringIndexIntoViewPublic(index);
                structure.UpdateLayout();
            }
            if (owner.ItemContainerGenerator.ContainerFromIndex(index) is not TreeViewItem item) return false;
            if (ReferenceEquals(node, field))
            {
                item.IsSelected = true;
                item.BringIntoView();
                return true;
            }
            item.IsExpanded = true;
            owner = item;
        }
        return false;
    }

    static bool FindField(SaveFieldNode node, SaveFieldNode field, List<SaveFieldNode> path)
    {
        path.Add(node);
        if (ReferenceEquals(node, field)) return true;
        // Walk branches without allocating a predicate and a closure per leaf.
        for (int i = 0; i < node.Children.Count; i++)
            if (FindField(node.Children[i], field, path)) return true;
        path.RemoveAt(path.Count - 1);
        return false;
    }

    static VirtualizingPanel? ItemsHost(DependencyObject visual, ItemsControl owner)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
        {
            var child = VisualTreeHelper.GetChild(visual, index);
            if (child is VirtualizingPanel panel && ItemsControl.GetItemsOwner(panel) == owner) return panel;
            if (child is not ItemsControl && ItemsHost(child, owner) is { } nested) return nested;
        }
        return null;
    }

    internal void ShowDiff(System.Collections.IEnumerable? rows, bool openView = false)
    {
        ShowSlotNavigation(false);
        SaveDiff.ItemsSource = rows;
        diffView.IsEnabled = rows != null;
        SaveDiff.Visibility = rows == null ? Visibility.Collapsed : Visibility.Visible;
        if (rows != null && openView) views.SelectedItem = diffView;
        if (rows == null && views.SelectedItem == diffView) views.SelectedItem = fieldView;
    }

    (int Editable, int Pending, int ReadOnly)? fieldTotals;

    void UpdateFieldTotals()
    {
        if (fieldTotals is not { } totals) return;
        if (SaveFieldStatus.SelectedIndex == 3)
        {
            int visible = SaveFields.Items.Count;
            if (visible == 0)
                PanelLanguage.Bind(SaveFieldStats, TextBlock.TextProperty, "Save.CoreEmpty", totals.Pending);
            else
                PanelLanguage.Bind(SaveFieldStats, TextBlock.TextProperty, "Save.CoreStats", visible, totals.Pending);
            return;
        }
        PanelLanguage.Bind(SaveFieldStats, TextBlock.TextProperty, "Save.Stats", totals.Editable, totals.Pending, totals.ReadOnly);
    }

    internal const int LargeThreshold = 5000;

    internal void ShowRecovery(string? key)
    {
        SaveHelpBar.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
        SaveReloadTip.Visibility = key == null ? Visibility.Visible : Visibility.Collapsed;
        if (key != null) PanelLanguage.Bind(SaveHelpText, TextBlock.TextProperty, key);
    }

    internal void SetFieldEditState(int editable, int pending, int readOnly, bool busy, int hiddenPending = 0, string? activeTargetLabel = null)
    {
        if (fieldTotals is not { } last || last.Editable != editable || last.ReadOnly != readOnly)
        {
            if (editable + readOnly > LargeThreshold && editable != 0)
                PanelLanguage.Bind(SaveKeyGuide, TextBlock.TextProperty, "Save.LargeList", editable + readOnly);
            else PanelLanguage.Bind(SaveKeyGuide, TextBlock.TextProperty, "Save.Keys");
        }
        fieldTotals = (editable,pending,readOnly);
        UpdateFieldTotals();
        bool hasPending = !busy && pending != 0;
        SaveQuickWriteButton.IsEnabled = hasPending;
        SavePreviewButton.IsEnabled = hasPending;
        SaveReadyBar.Visibility = pending > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (pending == 0) PanelLanguage.Bind(SaveIdleCount, TextBlock.TextProperty, "Save.PendingBannerCount", 0);
        SavePendingBanner.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveStickyWriteButton.IsEnabled = hasPending;
        if (pending > 0)
        {
            if (hiddenPending > 0 || !string.IsNullOrWhiteSpace(activeTargetLabel))
            {
                string targetPart = string.IsNullOrWhiteSpace(activeTargetLabel) ? "" : $"{activeTargetLabel} · ";
                string hiddenPart = hiddenPending > 0 ? $"（含 {hiddenPending} 项被当前筛选隐藏）" : "";
                SavePendingBannerText.Text = $"{targetPart}{PanelLanguage.Message("Save.PendingBannerCount", pending)}{hiddenPart}";
            }
            else
            {
                PanelLanguage.Bind(SavePendingBannerText, TextBlock.TextProperty, "Save.PendingBannerCount", pending);
            }
            PanelLanguage.Bind(SaveQuickWriteButton, Button.ContentProperty, "Save.QuickWriteCount", pending);
            PanelLanguage.Bind(SaveStickyWriteButton, Button.ContentProperty, "Save.QuickWriteCount", pending);
            SaveQuickWriteButton.BorderThickness = new Thickness(2);
            SaveQuickWriteButton.BorderBrush = (System.Windows.Media.Brush)FindResource("ThemeWarn");
        }
        else
        {
            PanelLanguage.Bind(SaveQuickWriteButton, Button.ContentProperty, "Save.QuickWrite");
            PanelLanguage.Bind(SaveStickyWriteButton, Button.ContentProperty, "Save.QuickWrite");
            SaveQuickWriteButton.BorderThickness = new Thickness(1);
            SaveQuickWriteButton.SetResourceReference(Button.BorderBrushProperty, "ThemeAccentBorder");
        }
    }

    internal static string ExplainType(string type, bool writable)
    {
        string key = !writable ? "Save.TypeReadOnly" : type.ToLowerInvariant() switch
        {
            "bool" or "boolean" => "Save.TypeBool",
            "byte" or "sbyte" or "short" or "long" or "integer" => "Save.TypeInteger",
            "double" or "single" or "real" or "decimal" => "Save.TypeDecimal",
            "number" => "Save.TypeNumber",
            "string" or "text" => "Save.TypeText",
            var t when t.StartsWith("float",StringComparison.Ordinal) => "Save.TypeDecimal",
            var t when t.StartsWith("int",StringComparison.Ordinal) || t.StartsWith("uint",StringComparison.Ordinal)
                => "Save.TypeInteger",
            _ => "Save.TypeOther"
        };
        return PanelLanguage.Current[key];
    }

    internal void SetFormatHelp(SaveFormat? format = null, bool readOnly = false, bool encrypted = false)
    {
        string key = encrypted ? "Save.EncryptedBannerDesc" : readOnly ? "Save.TypeReadOnly" : format switch
        {
            null => "Save.FormatClosed",
            SaveFormat.Compressed => "Save.FormatCompressed",
            SaveFormat.Sqlite => "Save.FormatDatabase",
            _ => "Save.FormatReady"
        };
        PanelLanguage.Bind(SaveFormatBadge,ToolTipProperty,key);
        PanelLanguage.Bind(SaveFormatBadge,AutomationProperties.HelpTextProperty,key);
        PanelLanguage.Bind(SaveFormatPill,ToolTipProperty,key);
    }

    internal void ShowNoTables(bool empty)
    {
        NoTablesHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        DataTableFields.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ShowBridge(string? key, int index = 0, int count = 0)
    {
        SaveBridgeBar.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
        if (key == null) return;
        BridgeNext.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 0)
        {
            views.SelectedItem = fieldView;
            PanelLanguage.Bind(BridgeHint, TextBlock.TextProperty, "Bridge.Summary", index, count, new PanelLanguage.Fragment(key));
        }
        else PanelLanguage.Bind(BridgeHint, TextBlock.TextProperty, key);
    }

    internal void ShowBinaryGuidance(bool show, bool encrypted = false)
    {
        if (show)
        {
            PanelLanguage.Bind(BinaryBannerTitle, TextBlock.TextProperty, encrypted ? "Save.EncryptedBannerTitle" : "Save.BinaryBannerTitle");
            PanelLanguage.Bind(BinaryBannerDesc, TextBlock.TextProperty, encrypted ? "Save.EncryptedBannerDesc" : "Save.BinaryBannerDesc");
            var binaryOnly = encrypted ? Visibility.Collapsed : Visibility.Visible;
            BinaryStepValuesRow.Visibility = binaryOnly;
            BinaryStepDiffRow.Visibility = binaryOnly;
            BinaryStepMoreLabel.Visibility = binaryOnly;
            BinaryLoadSchemaButton.Visibility = binaryOnly;
            BinaryGoScanButton.Visibility = binaryOnly;
            BinaryExpandToolsButton.Visibility = binaryOnly;
        }
        BinaryGuidanceBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SaveFields.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    readonly record struct HistoryState(int Count, bool Undo, bool Redo, bool Restore, bool Busy);
    HistoryState saveHistory, tableHistory;

    internal void SetHistory(bool table, int count, bool undo, bool redo, bool restore, bool busy = false)
    {
        var next = new HistoryState(count, undo, redo, restore, busy);
        if (table) tableHistory = next;
        else saveHistory = next;
        if (table == (SaveEditorMode.SelectedIndex == 1)) ShowHistory(table);
    }

    void ShowHistory(bool table)
    {
        var state = table ? tableHistory : saveHistory;
        HistoryBar.Visibility = state is { Count: 0, Undo: false, Redo: false, Restore: false }
            ? Visibility.Collapsed : Visibility.Visible;
        PanelLanguage.Bind(HistoryCount, TextBlock.TextProperty, "Wave22.Count", state.Count);
        if (table) HistoryCount.ClearValue(ToolTipProperty);
        else PanelLanguage.Bind(HistoryCount, ToolTipProperty, "Wave22.CountHelp");
        UndoDraft.IsEnabled = state.Undo && !state.Busy;
        RedoDraft.IsEnabled = state.Redo && !state.Busy;
        RestoreOpening.IsEnabled = state.Restore && !state.Busy;
        RestoreOpening.Visibility = state.Restore ? Visibility.Visible : Visibility.Collapsed;
    }

    void History_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { IsEnabled:true, Tag:string action }) RunHistory(action);
    }

    void RunHistory(string action) =>
        Command?.Invoke((SaveEditorMode.SelectedIndex == 1 ? "table-" : "") + action);

    void Command_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag }) Command?.Invoke(tag);
    }

    void SaveReviewExtent_Changed(object sender, SizeChangedEventArgs e)
    {
        if (SaveHeader == null || SaveFooter == null) return;
        // Keep enough room for the review tabs, toolbar, optional binary banner, header and several table rows.
        double bannerExtra = BinaryGuidanceBanner is { Visibility: Visibility.Visible }
            ? Math.Max(72, Math.Ceiling(BinaryGuidanceBanner.ActualHeight) + 12)
            : 0;
        double minimumReviewHeight = 290 + bannerExtra + (SaveBridgeBar is { Visibility: Visibility.Visible } ? SaveBridgeBar.ActualHeight + 8 : 0);
        SaveReviewSurface.MinHeight = Math.Ceiling(SaveHeader.ActualHeight + SaveHeader.Margin.Bottom
            + SaveFooter.ActualHeight + minimumReviewHeight);
    }

    void FieldFilter_Changed(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SaveFieldFilter.Text);
        if (SaveFieldFilterPlaceholder != null)
            SaveFieldFilterPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (SaveFieldFilterClear != null)
            SaveFieldFilterClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        RefreshVisibleFields();
    }

    void RefreshVisibleFields()
    {
        FilterChanged?.Invoke();
        UpdateFieldTotals();
    }

    void FieldFilterClear_Click(object sender, RoutedEventArgs e)
    {
        SaveFieldFilter.Clear();
        SaveFieldFilter.Focus();
    }
    void RawCluesToggle_Changed(object sender, RoutedEventArgs e) => RefreshVisibleFields();
    void FieldStatus_Changed(object sender, SelectionChangedEventArgs e) => RefreshVisibleFields();
    void BackupSelection_Changed(object sender, SelectionChangedEventArgs e) => BackupSelected?.Invoke();
    void EditorMode_Changed(object sender, SelectionChangedEventArgs e)
        => UpdateEditorMode();

    void UpdateEditorMode()
    {
        if (SaveReviewScroll == null || DataTableSurface == null) return;
        bool table = SaveEditorMode.SelectedIndex == 1;
        // Keep the save mode's visual/automation tree stable, including its single review TabControl.
        if (table && !SaveModeHost.Children.Contains(DataTableSurface)) SaveModeHost.Children.Add(DataTableSurface);
        if (!table) SaveModeHost.Children.Remove(DataTableSurface);
        SaveFormatPill.Visibility = SaveSummary.Visibility = table ? Visibility.Collapsed : Visibility.Visible;
        SaveReviewScroll.Visibility = table ? Visibility.Collapsed : Visibility.Visible;
        DataTableSurface.Visibility = table ? Visibility.Visible : Visibility.Collapsed;
        ShowHistory(table);
    }
    void TableFilter_Changed(object sender, TextChangedEventArgs e) => TableFilterChanged?.Invoke();
    void TableNumeric_Changed(object sender, RoutedEventArgs e) => TableFilterChanged?.Invoke();
    void TableRecordFilter_Changed(object sender, SelectionChangedEventArgs e) => TableFilterChanged?.Invoke();
    void TableSortMode_Changed(object sender, SelectionChangedEventArgs e) => TableSortChanged?.Invoke();
    void TableRowSelection_Changed(object sender, SelectionChangedEventArgs e) => TableRowSelected?.Invoke();
    void TableBackup_Changed(object sender, SelectionChangedEventArgs e) => TableBackupSelected?.Invoke();
    void TableCandidate_Changed(object sender, SelectionChangedEventArgs e) => TableCandidateSelected?.Invoke();
    void SaveCandidate_Changed(object sender, SelectionChangedEventArgs e) => SaveCandidateSelected?.Invoke();
}
