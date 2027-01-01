using CheatL.Core;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using CheatL.Core.DataTables;

namespace CheatL.Desktop;

// Keep the full label in the accessible name when the quick window reaches minimum width.
internal sealed class NarrowSourceLine : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width && width < 118;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

// Explicit binding sources also work on columns, context menus and detached trainer windows.
internal sealed class PanelLanguage : INotifyPropertyChanged
{
    internal static readonly PanelLanguage Current = new();
    readonly Dictionary<string, FrozenDictionary<string, string>> catalogs = new(StringComparer.Ordinal);
    public string Code { get; private set; } = UiLanguageService.DefaultCode;
    public string this[string key] =>
        Catalog(Code).TryGetValue(key, out var val) ? val
        : Catalog(UiLanguageService.DefaultCode).TryGetValue(key, out var fallback) ? fallback
        : key;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal IReadOnlyDictionary<string, string> Catalog(string code)
    {
        code = UiLanguageService.NormalizeCode(code);
        if (catalogs.TryGetValue(code, out var existing)) return existing;
        string name = $"CheatL.Desktop.Localization.{code}.json";
        using var stream = typeof(PanelLanguage).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing UI catalog {name}");
        using var document = JsonDocument.Parse(stream);
        var entries = document.RootElement.EnumerateObject().ToDictionary(p => p.Name,
            p => !string.IsNullOrWhiteSpace(p.Value.GetString()) ? p.Value.GetString()!
                : throw new InvalidOperationException($"Empty UI text {code}/{p.Name}"), StringComparer.Ordinal);
        var shell = UiLanguageService.Get(code);
        entries.Add("Guide.QuickTitle", shell.GuideQuickTitle);
        entries.Add("Guide.TrainerExportTitle", shell.GuideTrainerExportTitle);
        entries.Add("Guide.CePatchTitle", shell.GuideCePatchTitle);
        entries.Add("Guide.ApiTitle", shell.GuideApiTitle);
        entries.Add("Guide.SaveTitle", shell.GuideSaveTitle);
        entries.Add("Guide.FeedbackTitle", shell.GuideFeedbackTitle);
        entries.Add("Guide.CopyDiag", shell.GuideCopyDiag);
        entries.Add("Guide.ExportDiag", shell.GuideExportDiag);
        entries.Add("Guide.TutorialBtn", shell.GuideTutorialBtn);
        return catalogs[code] = entries.ToFrozenDictionary(StringComparer.Ordinal);
    }

    internal void Select(string code)
    {
        code = UiLanguageService.NormalizeCode(code);
        if (code == Code) return;
        _ = Catalog(code);
        Code = code;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Code)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
    }

    internal static void Bind(DependencyObject target, DependencyProperty property, string key, params object?[] values)
    {
        if (key == "Trainer.Matched" && values is [_,_,"通用排序"])
            values[2]=new Fragment("Quick.StandardOrder");
        var old = BindingOperations.GetBinding(target, property);
        if (old is UiTextExtension existing && existing.Key == key &&
            (values.Length == 0 ? old.Converter == null : old.Converter is MessageFormatter f && f.SameArguments(values))) return;
        var binding = new UiTextExtension(key);
        if (values.Length > 0) binding.Converter = new MessageFormatter(values);
        BindingOperations.SetBinding(target, property, binding);
    }

    // Some captions contain another localized fragment as well as a user-supplied value.
    internal sealed record Fragment(string Key, params object?[] Arguments)
    {
        public void BindTo(DependencyObject target, DependencyProperty property) => Bind(target, property, Key, Arguments);
        public string Render() => Arguments.Length == 0 ? Current[Key] : Format(Current[Key], Arguments);
    }

    internal static string Message(string key, params object?[] values) => Format(Current[key], values);

    static string Format(string format, object?[] values) =>
        string.Format(CultureInfo.GetCultureInfo(Current.Code), format,
            values.Select(v => v is Fragment f ? f.Render() : v).ToArray());

    sealed class MessageFormatter(object?[] values) : IValueConverter
    {
        internal bool SameArguments(object?[] next) => values.SequenceEqual(next);

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Format((string)value, values);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}

public sealed class UiTextExtension : Binding
{
    internal string Key { get; }

    public UiTextExtension(string key) : base($"[{key}]")
    {
        Key = key;
        Source = PanelLanguage.Current;
        Mode = BindingMode.OneWay;
    }
}

// Both the localized format and the row's value can change while a template is displayed.
public sealed class UiFormatExtension : MultiBinding
{
    public UiFormatExtension(string key, string property)
    {
        Mode = BindingMode.OneWay;
        Bindings.Add(new UiTextExtension(key));
        Bindings.Add(new Binding(property) { Mode = BindingMode.OneWay });
        Converter = Formatter.Instance;
    }

    sealed class Formatter : IMultiValueConverter
    {
        internal static readonly Formatter Instance = new();
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values is [string format, var value] && value != DependencyProperty.UnsetValue
                ? string.Format(CultureInfo.GetCultureInfo(PanelLanguage.Current.Code), format, value) : "";
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

// Retain the candidate object for path checks, localizing only its presentation.
public sealed class TableCandidateCaptionExtension : MultiBinding
{
    public TableCandidateCaptionExtension()
    {
        Mode = BindingMode.OneWay;
        Bindings.Add(new UiTextExtension("Data.Doc"));
        Bindings.Add(new Binding());
        Converter = Formatter.Instance;
    }

    internal static object FormatName(GameDataTableFormat format) => format switch
    {
        GameDataTableFormat.SectionKeyValue => new PanelLanguage.Fragment("Data.KV"),
        GameDataTableFormat.IdNames => new PanelLanguage.Fragment("Data.Ids"),
        _ => format.ToString().ToUpperInvariant()
    };

    sealed class Formatter : IMultiValueConverter
    {
        internal static readonly Formatter Instance = new();
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values is [string, GameDataTableCandidate item]
                ? PanelLanguage.Message("Data.Doc", item.RelativePath, FormatName(item.Format), item.EncodingName,
                    item.RecordCount, item.FieldCount) : "";
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

// These bindings are used only for the trainer's finite action/status captions.
// Field names, user text and engine evidence never enter this lookup.
public sealed class TrainerCaptionExtension : MultiBinding
{
    static readonly Lazy<FrozenDictionary<string, string>> Keys = new(() =>
        new[] { "Trainer.Enable", "Trainer.Disable", "Trainer.Apply", "Trainer.Unlock", "Trainer.CancelLock",
            "Trainer.LockOn", "Trainer.LockOff", "Trainer.LocateSource", "Trainer.CheckingState", "Trainer.Rechecking",
            "Trainer.Resuming", "Trainer.Locked", "Trainer.StopState", "Trainer.Prepared", "Table.Lock", "Trainer.ReadOnly" }
            .ToFrozenDictionary(k => PanelLanguage.Current.Catalog(UiLanguageService.DefaultCode)[k], k => k, StringComparer.Ordinal));

    public TrainerCaptionExtension(string caption) : this(caption, "") { }

    public TrainerCaptionExtension(string caption, string title)
    {
        Mode = BindingMode.OneWay;
        Bindings.Add(new Binding(nameof(PanelLanguage.Code)) { Source = PanelLanguage.Current });
        Bindings.Add(new Binding(caption));
        if (title.Length > 0) Bindings.Add(new Binding(title));
        ConverterParameter = caption;
        Converter = CaptionConverter.Instance;
    }

    sealed class CaptionConverter : IMultiValueConverter
    {
        internal static readonly CaptionConverter Instance = new();
        static readonly string UnspecifiedNote = new EngineAttribute("", "", "").Note;
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[1] is not string caption) return "";
            // Translate status text at display time. Group identity and numeric input stay unchanged.
            if (parameter is "Name.Title")
                return caption switch
                {
                    TrainerRow.TentativeApplyCategory => PanelLanguage.Current["Quick.TentativeEditable"],
                    TrainerRow.ThirdPartyCategory => PanelLanguage.Current["Quick.GroupImported"],
                    "常用" => PanelLanguage.Current["Trainer.Favorites"],
                    "最近应用" => PanelLanguage.Current["Trainer.Recent"],
                    "已验有效" => PanelLanguage.Current["Trainer.Good"],
                    "当前选中对象" => PanelLanguage.Current["Quick.GroupSelected"],
                    "核心状态" => PanelLanguage.Current["Quick.GroupCore"],
                    "主要" => PanelLanguage.Current["Quick.GroupMain"],
                    "次要" => PanelLanguage.Current["Quick.GroupSecondary"],
                    "其它已识别" => PanelLanguage.Current["Quick.GroupOther"],
                    "公会奖励价格" => PanelLanguage.Current["Quick.GroupRewards"],
                    "怪物配置" => PanelLanguage.Current["Quick.GroupEnemies"],
                    "待判断" => PanelLanguage.Current["Quick.GroupUnknown"],
                    _ => caption
                };
            if (parameter is nameof(TrainerRow.MeaningAdvice))
                return caption == "语义待确认" || caption == UnspecifiedNote ? PanelLanguage.Current["Quick.CheckMeaning"] : caption;
            if (parameter is nameof(TrainerRow.NumericReadout))
            {
                if (caption.StartsWith("实读 ", StringComparison.Ordinal))
                    return PanelLanguage.Message("Quick.Reading", caption["实读 ".Length..]);
                if (caption.StartsWith("上次实读 ", StringComparison.Ordinal))
                    return PanelLanguage.Message("Quick.LastValue", caption["上次实读 ".Length..]);
                return caption;
            }
            string label = Keys.Value.TryGetValue(caption, out var key) ? PanelLanguage.Current[key] : caption;
            return values is [_, _, string title] ? string.Format(PanelLanguage.Current["Trainer.ActionFor"], label, title) : label;
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

// Presentation only. Original names remain available to search, identity checks and tooltips.
internal static class PlayerCopy
{
    static readonly string[] Technical =
    [
        "IL2CPP", "RTTI", "Singleton", "WatchOnly", "StorageBinding", "vtable", "pointer", "offset",
        "k__BackingField", "0x", "::", "mono.", "native:", "内存守卫", "底层类型", "活体背包", "结构守卫"
    ];
    internal static bool IsTechnical(string? s) =>
        s!=null && Technical.Any(t => s.Contains(t, StringComparison.OrdinalIgnoreCase));

    internal static string Clean(string text,string fallback="Quick.Unknown") =>
        string.IsNullOrWhiteSpace(text) || IsTechnical(text) ? PanelLanguage.Current[fallback] : text;

    internal static string TypeName(string valueType)
    {
        string type = valueType.ToLowerInvariant();
        if (type.StartsWith("int") || type.StartsWith("uint") || type is "byte" or "sbyte")
            return PanelLanguage.Current["Quick.Whole"];
        if (type.StartsWith("float") || type is "single" or "double" or "decimal")
            return PanelLanguage.Current["Quick.Fraction"];
        return type is "bool" or "boolean" ? PanelLanguage.Current["Trainer.Switch"] : Clean(valueType);
    }

    internal static string Field(EngineFieldRow row, string part)
    {
        var lang = PanelLanguage.Current;
        var field = row.Field;
        if (part=="valuehint") return field.EditScale==1 ? row.DisplayValue : row.DisplayValue+" · "+lang["Scale.Hint"];
        if (part=="detail" && field.EditScale!=1) return lang["Scale.Hint"];
        if (part=="detail") return row.DisplayName + " · " + field.Type + "\n" + field.Note;
        if (part=="type") return TypeName(field.Type);
        if (part=="guess")
        {
            var title = TrainerCatalog.LocalizedTitle(field,lang.Code);
            return Clean(title);
        }
        if (!IsTechnical(row.DisplayName) && !row.Name.Contains('.') && row.DisplayName.Length<=42)
            return row.DisplayName;
        if (field.SourceName.Length is > 0 and <=42 && !field.SourceName.Contains('.') && !IsTechnical(field.SourceName))
            return field.SourceName;
        return lang[TrainerWindow.IsInventoryTopology(field) ? "Quick.MainItem" : "Quick.MainValue"];
    }
}

public sealed class PlayerFieldExtension : MultiBinding
{
    public PlayerFieldExtension(string part)
    {
        Mode=BindingMode.OneWay;
        Bindings.Add(new Binding("."));
        Bindings.Add(new Binding(nameof(PanelLanguage.Code)) { Source=PanelLanguage.Current });
        Converter=new Render(part);
    }

    sealed class Render(string part) : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
            => values[0] is EngineFieldRow row ? PlayerCopy.Field(row,part) : "";
        public object[] ConvertBack(object value,Type[] targetTypes,object parameter,CultureInfo culture)
            => throw new NotSupportedException();
    }
}
