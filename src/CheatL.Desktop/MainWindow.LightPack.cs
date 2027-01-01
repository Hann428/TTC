using CheatL.Core;
using CheatL.Core.ThirdParty;
using System.IO;
using Microsoft.Win32;
using System.Windows;

namespace CheatL.Desktop;

public partial class MainWindow
{
    // Match only the current field definition. Imported hints are display and lookup data.
    FieldLinks? PackLinks(EngineAttribute field, string engine)
    {
        var hint=new CustomTableGameHint("",TableFamily(engine)){VersionFingerprint=currentGameFingerprintId ?? ""};
        var matches=customTableRows.Where(x=>x.Entry.EngineField==field.Name && x.Entry.ValueType==field.Type &&
            x.Entry.SameUnits(field) && (x.Game with {ProcessName=""}).AppliesTo(hint)).Take(2).ToArray();
        return matches is [var match] ? match.Entry.Links : null;
    }

    // A quick undo is scoped to this exact import, never to an arbitrary top history item.
    TableEditSnapshot? packUndoSnapshot;
    PackMerge? packImport;
    (string Key, PanelPreference[] Before, PanelPreference[] After)? packLayoutUndo;

    bool CanUndoPackImport() => packImport != null && packUndoSnapshot != null &&
        (packLayoutUndo is not {} saved || saved.Key==currentGameFingerprintId &&
            trainer?.LayoutSnapshot().SequenceEqual(saved.After)==true) &&
        ReferenceEquals(tableUndo.LastOrDefault(),packUndoSnapshot) && packImport.After.SequenceEqual(CaptureTableItems(true));

    void ReportPack(string message, TrainerWindow? quick, bool export = false)
    {
        TellTable(message);
        quick?.OfferPack(export, message);
    }

    void UndoPackImport()
    {
        try
        {
            CommitCustomTableEdits();
            if (!CanUndoPackImport()) { ReportPack(PanelLanguage.Current["Pack.Expired"],trainer); return; }
            if (!CanReplaceCustomTable) { ReportPack(PanelLanguage.Current["Pack.Busy"],trainer); return; }
            if (packLayoutUndo is {} saved && trainer?.AcceptLayout(saved.Key,saved.Before)!=true)
            { ReportPack(PanelLanguage.Current["Layout.Invalid"],trainer); return; }
            RestoreTableEdit(false);
            packLayoutUndo = null;
            packUndoSnapshot = null;
            packImport = null;
            ReportPack(PanelLanguage.Current["Pack.Restored"],trainer);
        }
        catch (InvalidOperationException) { ReportPack(PanelLanguage.Current["Pack.Busy"],trainer); }
    }

    async void TransferLightPack(bool export, TrainerWindow? quick = null)
    {
        Window owner = quick ?? (Window)this;
        var key=export ? "Wave18.Export" : "Wave18.Import";
        var title=PanelLanguage.Current[key];
        string filter=title+" (*.ttc-pack)|*.ttc-pack";
        try
        {
            CommitCustomTableEdits();
            if (export)
            {
                var ready=ShareReadbacks(DateTimeOffset.UtcNow);
                var links=new Dictionary<string,FieldLinks>();
                foreach (var e in ready.Entries)
                {
                    var hints=PackLinks(e.AsField(""),engineSnapshot!.Engine) ?? new();
                    if (hints.Companion.Length!=0 && !ready.Entries.Any(other=>other.EngineField==hints.Companion))
                        throw new InvalidDataException();
                    links.Add(e.EngineField!,hints);
                }
                var clean=TtcPack.FromReadbacks(ready,links);
                if (trainer != null && clean.Fingerprint.Length==64 && clean.Fingerprint==currentGameFingerprintId)
                {
                    trainer.BindPanelLayout();
                    var prefs=trainer.LayoutSnapshot().Where(p=>clean.Fields.Any(f=>f.Field==p.Field && f.Type==p.Type)).ToArray();
                    if (prefs.Length>0) clean=clean with { Layout=prefs };
                }
                var review=new LightPackReview(clean,[],true){Owner=owner};
                if (review.ShowDialog()!=true) return;
                var save=new SaveFileDialog { Filter=filter,Title=title,DefaultExt=".ttc-pack",FileName="Fields.ttc-pack" };
                if (save.ShowDialog(owner)!=true) return;
                var latest=ShareReadbacks(ready.CreatedUtc);
                if (latest.GameHint != ready.GameHint || !latest.Entries.SequenceEqual(ready.Entries))
                    throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
                review.Result.Write(save.FileName);
                ReportPack(PanelLanguage.Current["Wave18.Done"],quick,true);
            }
            else
            {
                filter+="|"+PanelLanguage.Current["Catalog.Packs"]+" (*.zip)|*.zip";
                var file=new OpenFileDialog{Filter=filter,Title=title,CheckFileExists=true};
                if (file.ShowDialog(owner)!=true) return;
                var version=currentGameFingerprintId;
                bool archive=Path.GetExtension(file.FileName).Equals(".zip",StringComparison.OrdinalIgnoreCase);
                if (archive && version is not {Length:64})
                { ReportPack(PanelLanguage.Current["Share.WrongVersion"],quick); return; }
                string selected=file.FileName;
                var pack=archive ? await Task.Run(()=>CommunityPack.Match(selected,version)) : TtcPack.Read(selected);
                if (archive && (!owner.IsVisible || currentGameFingerprintId!=version))
                { ReportPack(PanelLanguage.Current["Ttc.Stale"],quick); return; }
                if (pack.Fields.Any(f=>f.Pin!=null))
                { ReportPack(PanelLanguage.Current["Pin.OpenAtScan"],quick); return; }
                if (CustomTablePackTools.CompareVersion(pack.Hint(),version)==TableVersionStatus.Mismatch)
                { ReportPack(PanelLanguage.Current["Share.WrongVersion"],quick); return; }
                var before=CaptureTableItems(true);
                if (trainer==null || version!=pack.Fingerprint) pack=pack with {Layout=null};
                var dialog=new LightPackReview(pack,before,false){Owner=owner};
                if (dialog.ShowDialog()!=true) return;
                if (version!=currentGameFingerprintId) throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
                ApplyLightPack(dialog.Result,before,dialog.Policy);
                quick?.OfferPack(false, PanelLanguage.Current["Pack.Done"]);
            }
        }
        catch (InvalidOperationException ex)
        {
            var words = PanelLanguage.Current;
            string message = ex.Message == words["Share.NeedProof"] || ex.Message == words["Ttc.Stale"]
                ? ex.Message : words["Pack.Busy"];
            ReportPack(message,quick,export);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or FormatException or OverflowException or NotSupportedException)
        { ReportPack(PanelLanguage.Current[export ? "Wave18.Invalid" : "Layout.BadPack"],quick,export); }
    }

    void ApplyLightPack(TtcPack pack,CustomTableItem[] before,TableMergePolicy policy)
    {
        if (!CanReplaceCustomTable || !before.SequenceEqual(CaptureTableItems(true)))
            throw new InvalidOperationException(PanelLanguage.Current["Ttc.Stale"]);
        if (CustomTablePackTools.CompareVersion(pack.Hint(),currentGameFingerprintId)==TableVersionStatus.Mismatch)
            throw new InvalidOperationException(PanelLanguage.Current["Share.WrongVersion"]);
        var plan=pack.Preview(before,policy);
        (string Key, PanelPreference[] Before, PanelPreference[] After)? layout = null;
        if (pack.Layout is { Count:>0 })
        {
            if (trainer==null || pack.Fingerprint!=currentGameFingerprintId) throw new InvalidDataException();
            trainer.BindPanelLayout();
            var old=trainer.LayoutSnapshot();
            var next=TrainerPanelLayout.Merge(old,pack.Layout,policy);
            if (!old.SequenceEqual(next))
            {
                if (!trainer.AcceptLayout(pack.Fingerprint,next)) throw new InvalidDataException();
                layout=(pack.Fingerprint,old,next);
            }
        }
        if (plan.Added+plan.Changed!=0 || layout!=null)
        {
            RecordTableEdit();
            for (int i=0;i<plan.After.Count;i++)
            {
                var item=plan.After[i];
                if (i>=before.Length) customTableRows.Add(NewCustomTableRow(item.Entry,item.Game));
                else if (item!=before[i]) customTableRows[i]=NewCustomTableRow(item.Entry,item.Game);
            }
            packUndoSnapshot = tableUndo[^1];
            packImport = plan;
            packLayoutUndo = layout;
            UpdateTableGroupOptions();
            RefreshCustomTable();
        }
        TellTable(PanelLanguage.Message("Wave18.Plan",plan.Added,plan.Changed,plan.Skipped) + " " + PanelLanguage.Current["Pack.Done"]);
    }
}
