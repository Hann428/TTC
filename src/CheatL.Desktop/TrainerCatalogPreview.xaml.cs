using System.Windows;
using System.Windows.Controls;
using CheatL.Core.ThirdParty;

namespace CheatL.Desktop;

public partial class TrainerCatalogPreview : Window
{
    readonly TrainerCatalogIndex index;
    sealed record Choice(TrainerIndexRow Row,string Status)
    {
        public string Label => $"{Row.Target.GameTitle}   ·   {Row.Format.ToUpperInvariant()}   ·   {Status}   ·   {Row.RelativePath}";
    }

    internal TrainerIndexRow? Chosen => (Results.SelectedItem as Choice)?.Row;

    public TrainerCatalogPreview(TrainerCatalogIndex index)
    {
        InitializeComponent();
        this.index=index;
        WindowViewport.Attach(this);
        Query.TextChanged+=(_,_)=>Refresh();
        Refresh();
    }

    void Refresh()
    {
        string q=Query.Text.Trim();
        var rows=index.Rows.Where(r=>q.Length==0 || r.RelativePath.Contains(q,StringComparison.OrdinalIgnoreCase)
            || r.Target.GameTitle.Contains(q,StringComparison.OrdinalIgnoreCase)
            || r.Target.ExeName.Contains(q,StringComparison.OrdinalIgnoreCase)
            || r.Target.EngineFamily.Contains(q,StringComparison.OrdinalIgnoreCase));
        var choices=rows.Take(201).Select(r=>new Choice(r,PanelLanguage.Current["Catalog."+r.Risk])).ToArray();
        Results.ItemsSource=choices.Take(200);
        Details.Text=choices.Length==0 ? PanelLanguage.Current["Catalog.Empty"] : "";
        PreviewButton.IsEnabled=false;
    }

    void Selected(object sender,SelectionChangedEventArgs e)
    {
        var row=Chosen;
        PreviewButton.IsEnabled=row!=null && row.Risk!="blocked";
        if(row==null) { Details.Text=""; return; }
        var target=row.Target;
        string why=row.Packed ? "packed" : row.Risk;
        Details.Text=PanelLanguage.Current["Catalog."+why]+"   ·   "+
            PanelLanguage.Message("Catalog.Count",row.Entries)+"   "+target.ExeName+"   "+target.EngineFamily+
            (target.TimeDateStamp!=null?$"   {target.TimeDateStamp}/{target.ImageSize}":"")+
            Environment.NewLine+"SHA-256   "+row.Sha256;
    }

    void Preview_Click(object sender,RoutedEventArgs e)
    {
        if(Chosen is { Risk:not "blocked" }) DialogResult=true;
    }
}
