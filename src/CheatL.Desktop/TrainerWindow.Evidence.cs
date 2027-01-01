using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class TrainerWindow
{
    readonly ActionEvidenceSession actionEvidence = new();
    ActionSample? actionBefore, actionAfter;
    PlayerAction intent;
    sealed record Choice(EngineAttribute Field,string Caption);
    ActionSample? SampleNow() => operationBusy || pendingField != null || ShowingNumericCandidates ||
        snapshot?.Engine=="通用数值" ? null : ActionSample.Capture(snapshot,currentAttributeView?.Historical);

    sealed record AppliedHint(ActionSample Owner, EngineAttribute Original);
    readonly List<AppliedHint> appliedHints = [];
    AppliedHint? rescueSource, reviewing;

    void RememberAppliedHint(EngineWriteRequest write)
    {
        if (IsFullAttributes || snapshot is not { Complete:true, WatchOnly:false, GenericReadOnly:false, Players:[var player] } s ||
            player.Identity!=write.Identity || write is not { UserInitiated:true, PreparingLock:false } ||
            string.IsNullOrWhiteSpace(write.StorageBinding) || write.ExpectedValue==write.NewValue ||
            player.Fields.Where(write.MatchesField).Take(2).ToArray() is not [var matched] ||
            currentAttributeView?.Historical?.Contains(write.Field)==true) return;
        var original=matched with {Value=write.ExpectedValue};
        appliedHints.RemoveAll(h=>h.Original.Name==write.Field);
        appliedHints.Insert(0,new(new(s.ProcessId,s.StartTicks,s.Engine,player.Identity,player.Slot,[original]),original));
        if (appliedHints.Count>16) appliedHints.RemoveAt(16);
    }

    bool MarkedIneffective(string name) =>
        attributeRanks?.Fields.GetValueOrDefault(name)?.Verdict==CheatL.Assistant.EffectivenessVerdict.Ineffective;

    void RefreshRescue(EngineSnapshot? live,EnginePlayer? player,IReadOnlySet<string>? history)
    {
        if (appliedHints.Count==0 && rescueSource==null) return;
        rescueSource=null;
        if (live is not { Complete:true,WatchOnly:false,GenericReadOnly:false } || player==null)
            appliedHints.Clear();
        else
        {
            var owner = new ActionSample(live.ProcessId,live.StartTicks,live.Engine,player.Identity,player.Slot,player.Fields);
            appliedHints.RemoveAll(h=>!h.Owner.SameOwner(owner));
            foreach (var hint in appliedHints.ToArray())
            {
                var old=hint.Original;
                if (history?.Contains(old.Name)==true ||
                    player.Fields.Where(f=>f.Name==old.Name).Take(2).ToArray() is not [var current] ||
                    !TrainerRow.SameInputBinding(current,old) || current.SourceObjectId!=old.SourceObjectId ||
                    current.ReferenceObjectId!=old.ReferenceObjectId)
                { appliedHints.Remove(hint); continue; }
                if (current.ObservedSnapback || MarkedIneffective(old.Name)) rescueSource??=hint;
            }
        }
        RescueBar.Visibility=rescueSource==null ? Visibility.Collapsed : Visibility.Visible;
        if (reviewing!=null && reviewing!=rescueSource)
        {
            ResetComparison();
            EvidenceBar.Visibility=Visibility.Collapsed;
        }
    }

    IReadOnlyList<NeighborSuggestion> Suggestions(AppliedHint hint, ActionSample current) =>
        SnapbackNeighborAdvisor.Suggest(hint.Owner,hint.Original,current,MarkedIneffective(hint.Original.Name));

    void RescueEntry_Click(object sender,RoutedEventArgs e)
    {
        if (reviewing!=null) { ResetComparison(); EvidenceBar.Visibility=Visibility.Collapsed; return; }
        if (rescueSource is not { } hint || SampleNow() is not { } current)
        { Say(PanelLanguage.Current["Proof.Wait"]); return; }
        SelectOrdinaryTrainerTab(false);
        ResetComparison();
        reviewing=hint;
        EvidenceBar.Visibility=Visibility.Visible;
        ActionControls.Visibility=Visibility.Collapsed;
        PanelLanguage.Bind(ConfirmAction,ContentControl.ContentProperty,"Proof.Locate");
        PanelLanguage.Bind(ConfirmAction,System.Windows.Automation.AutomationProperties.NameProperty,"Proof.Locate");
        ShowEvidence(Suggestions(hint,current).Select(n=>new Choice(n.Field,
            FieldCaption(n.Field)+"  "+EngineValueFormat.Display(n.Field,n.Field.Value))),"Proof.RelatedHelp");
    }

    void EvidenceStatus(string key) => PanelLanguage.Bind(EvidenceHint, TextBlock.TextProperty, key);
    void ResetComparison()
    {
        reviewing=null;
        ActionControls.Visibility=Visibility.Visible;
        PanelLanguage.Bind(ConfirmAction,ContentControl.ContentProperty,"Proof.Confirm");
        PanelLanguage.Bind(ConfirmAction,System.Windows.Automation.AutomationProperties.NameProperty,"Proof.Confirm");
        actionBefore = actionAfter = null;
        EvidenceChoice.ItemsSource = null;
        EvidenceChoice.Visibility = ConfirmAction.Visibility = Visibility.Collapsed;
        CompareAction.IsEnabled = false;
        IntentChoice.IsEnabled = true;
    }

    void EvidenceRefresh(EngineSnapshot? live,EnginePlayer? player,IReadOnlySet<string>? history)
    {
        if (IsFullAttributes) return;
        RefreshRescue(live,player,history);
        if (actionBefore==null && !actionEvidence.HasEvidence && EvidenceBar.Visibility!=Visibility.Visible) return;
        var sample = player == null || live == null ? null : ActionSample.Capture(live with { Players=[player] },history);
        if (sample == null || actionBefore != null && !actionBefore.SameOwner(sample))
        {
            ResetComparison();
            EvidenceBar.Visibility = Visibility.Collapsed;
        }
        actionEvidence.Observe(sample);
    }

    void ActionEntry_Click(object sender,RoutedEventArgs e)
    {
        if (EvidenceBar.Visibility==Visibility.Visible)
        {
            ResetComparison();
            EvidenceBar.Visibility = Visibility.Collapsed;
            return;
        }
        EvidenceBar.Visibility = Visibility.Visible;
        ResetComparison();
        EvidenceStatus("Proof.Guide");
    }

    void RecordAction_Click(object sender,RoutedEventArgs e)
    {
        ResetComparison();
        if (SampleNow() is not { } current || IntentChoice.SelectedIndex<0)
        { EvidenceStatus("Proof.Wait"); return; }
        actionBefore = current;
        intent = (PlayerAction)IntentChoice.SelectedIndex;
        CompareAction.IsEnabled = true;
        IntentChoice.IsEnabled = false;
        EvidenceStatus("Proof.Ready");
    }

    string FieldCaption(EngineAttribute f)
    {
        var title = rows.FirstOrDefault(r=>r.FieldIdentifier==f.Name)?.PlayerTitle
            ?? PlayerCopy.Clean(TrainerCatalog.LocalizedTitle(f,PanelLanguage.Current.Code));
        return string.IsNullOrWhiteSpace(title) || PlayerCopy.IsTechnical(title) ? PanelLanguage.Current["Trainer.FieldName"] : title;
    }

    void ShowEvidence(IEnumerable<Choice> choices, string hint)
    {
        var items = choices.ToArray();
        EvidenceChoice.ItemsSource = items;
        EvidenceChoice.Visibility = ConfirmAction.Visibility = items.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        EvidenceChoice.SelectedIndex = items.Length==0 ? -1 : 0;
        EvidenceStatus(items.Length==0 ? "Proof.NoMatch" : hint);
    }

    void CompareAction_Click(object sender,RoutedEventArgs e)
    {
        if (actionBefore==null || SampleNow() is not { } current || !actionBefore.SameOwner(current))
        { ResetComparison(); EvidenceStatus("Proof.Wait"); return; }
        actionAfter = current;
        var comparison = ActionDeltaVerifier.Compare(actionBefore,current,intent);
        ShowEvidence(comparison.Candidates.Select(c=>new Choice(c.Field,FieldCaption(c.Field)+"  "+
            EngineValueFormat.Display(c.Field,c.Before)+" → "+EngineValueFormat.Display(c.Field,c.Field.Value))),"Proof.Choose");
    }

    bool LocateEvidence(EngineAttribute field)
    {
        var row = rows.FirstOrDefault(r=>r.CurrentlyDiscovered && r.Modes.Any(m=>TrainerRow.SameInputBinding(field,m.Field)));
        if (row==null || row.IsIneffective || row.IsSuperseded) return false;
        if (!TrainerRow.SameInputBinding(row.Mode.Field,field))
        {
            if (row.On || row.Pending || row.HasDraft) return false;
            row.Mode = row.Modes.First(m=>TrainerRow.SameInputBinding(m.Field,field));
        }
        if (!Features.Items.Contains(row))
        {
            SetFieldLookup(row.PlayerTitle);
            RefreshPresentation(true);
        }
        if (!Features.Items.Contains(row)) return false;
        if (row.Section!=null) row.Section.Expanded = true;
        Features.SelectedItem = row;
        Features.ScrollIntoView(row);
        return true;
    }

    void ConfirmAction_Click(object sender,RoutedEventArgs e)
    {
        if (EvidenceChoice.SelectedItem is not Choice choice || SampleNow() is not { } current)
        { ResetComparison(); EvidenceStatus("Proof.Wait"); return; }
        if (reviewing is { } hint)
        {
            var valid=Suggestions(hint,current).Any(n=>TrainerRow.SameInputBinding(n.Field,choice.Field)
                && n.Field.Value==choice.Field.Value);
            ResetComparison();
            EvidenceBar.Visibility=Visibility.Collapsed;
            Say(PanelLanguage.Current[valid && LocateEvidence(choice.Field) ? "Proof.Located" : "Proof.NoMatch"]);
            return;
        }
        if (actionBefore==null || actionAfter==null ||
            !rows.Any(r=>r.CurrentlyDiscovered && !r.IsIneffective && !r.IsSuperseded &&
                r.Modes.Any(m=>TrainerRow.SameInputBinding(m.Field,choice.Field))) ||
            !actionEvidence.Confirm(actionBefore,actionAfter,intent,choice.Field,current))
        { ResetComparison(); EvidenceStatus("Proof.Wait"); return; }
        RefreshPresentation(true);
        bool located = LocateEvidence(choice.Field);
        ResetComparison();
        if (!located) { EvidenceStatus("Proof.Wait"); return; }
        EvidenceBar.Visibility = Visibility.Collapsed;
        PanelLanguage.Bind(Feedback,TextBlock.TextProperty,"Proof.Verified");
    }
}
