using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class LightPackReview : Window
{
    readonly IReadOnlyList<CustomTableItem> local;
    readonly string locale=PanelLanguage.Current.Code;
    internal TtcPack Result {get;private set;}
    internal TableMergePolicy Policy => (TableMergePolicy)Strategy.SelectedIndex;
    sealed class Preview(PackDefinition item,CustomTableEntry? previous,string language)
    {
        public string Code=>item.Field;
        static string Unit(double factor,string unit) => $"× {factor:G} {unit}".TrimEnd();
        public bool DifferentUnits => previous != null &&
            (previous.EditScale != item.EditScale || previous.EditUnit != item.EditUnit);
        public string Scale => (DifferentUnits ? Unit(previous!.EditScale,previous.EditUnit) + " → " : "") +
            Unit(item.EditScale,item.EditUnit);
        public string Local {get;}=previous?.Label ?? "—";
        public string Name {get;set;}=item.Label;
        public string Linked {get;set;}=item.Links?.Companion ?? "";
        public string Save {get;set;}=item.Links?.SaveKey ?? "";
        public string Official {get;set;}=item.Links?.Official?.GetValueOrDefault(language) ?? "";
        public PackDefinition ToField()
        {
            var names=new Dictionary<string,string>(item.Links?.Official ?? new Dictionary<string,string>());
            if (Official.Length>0) names[language]=Official; else names.Remove(language);
            return item with {Label=Name,Links=new(Linked,Save,names)};
        }
    }

    internal LightPackReview(TtcPack pack,IReadOnlyList<CustomTableItem> before,bool export)
    {
        local=before;
        Result=pack;
        InitializeComponent();
        var words=PanelLanguage.Current;
        Confirm.Content=Title=words[export ? "Wave18.Export" : "Wave18.Import"];
        Caution.Text=words[export ? "Wave18.Privacy" : "Wave18.Safe"];
        Rows.IsReadOnly=!export;
        if (export) Rows.Columns[0].Visibility=Strategy.Visibility=Visibility.Collapsed;
        else Identifier.Visibility=Visibility.Collapsed;
        var previews=pack.Fields.Select(f=>new Preview(f,
            export ? null : before.FirstOrDefault(e=>e.Entry.EngineField==f.Field)?.Entry,locale)).ToArray();
        Rows.ItemsSource=previews;
        int overlap=pack.Fields.Count(f=>before.Any(e=>e.Entry.EngineField==f.Field));
        if (export || overlap==0) Conflicts.Visibility=Visibility.Collapsed;
        else Conflicts.Text=PanelLanguage.Message("Pack.Conflict",overlap,previews.Count(x=>x.DifferentUnits));
        if (pack.Layout is { Count: >0 }) IncludeLayout.Visibility=Visibility.Visible;
        Strategy.SelectedIndex=0;
    }

    void LayoutChanged(object sender, RoutedEventArgs e) => RefreshPlan();
    void Refresh(object sender,SelectionChangedEventArgs e) => RefreshPlan();

    void RefreshPlan()
    {
        try
        {
            var plan=Result.Preview(local,Policy);
            Summary.Text=!Rows.IsReadOnly ? PanelLanguage.Message("Wave18.Shared",Result.Fields.Count) : PanelLanguage.Message("Wave18.Plan",plan.Added,plan.Changed,plan.Skipped);
            Confirm.IsEnabled=plan.Changed+plan.Added>0 || IncludeLayout.IsChecked==true;
        }
        catch(Exception error) when (error is InvalidDataException or ArgumentException) { Invalid(); }
    }

    void Invalid(){ Summary.Text=PanelLanguage.Current["Wave18.Invalid"];Confirm.IsEnabled=!Rows.IsReadOnly; }

    void Accept(object sender,RoutedEventArgs args)
    {
        if (!Rows.IsReadOnly)
        {
            if (!Rows.CommitEdit(DataGridEditingUnit.Cell,true) || !Rows.CommitEdit(DataGridEditingUnit.Row,true)) return;
            try { Result=TtcPack.Decode((Result with {Fields=Rows.Items.Cast<Preview>().Select(x=>x.ToField()).ToArray()}).Encode()); }
            catch(InvalidDataException) {Invalid();return;}
        }
        if (IncludeLayout.IsChecked!=true) Result=Result with { Layout=null };
        DialogResult=true;
    }
}
