using System.Globalization;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class MainWindow
{
    // Keep the overview on screen while the existing selected-object flow
    // reads one linked component. Only the fresh selected field has actions.
    sealed record TrainerSourceView(int ProcessId, long StartTicks, EnginePlayer Overview, string OverviewFilter,
        string OverviewId, string SourceId, EngineAttribute Link, IReadOnlySet<string> OverviewEditors)
    {
        public string SourceIdentity => $"{StartTicks}:godot4:{SourceId}";
        public bool Matches(EngineSnapshot? snapshot) => snapshot != null
            && snapshot.ProcessId == ProcessId && snapshot.StartTicks == StartTicks;
    }

    TrainerSourceView? trainerSourceView;

    void RememberTrainerSource(EngineSnapshot snapshot, EnginePlayer player, EngineAttribute link, ulong sourceId)
    {
        trainerSourceView = null;
        string identityPrefix = $"{snapshot.StartTicks}:godot4:";
        if (!player.Identity.StartsWith(identityPrefix, StringComparison.Ordinal)
            || !ulong.TryParse(player.Identity[identityPrefix.Length..], out ulong overviewId)
            || overviewId == 0 || overviewId == sourceId || !link.Name.StartsWith("player.", StringComparison.Ordinal))
            return;
        var fields = player.Fields.Where(field => TrainerCatalog.CanShowInQuickPanel(snapshot, field)).ToArray();
        var editors = fields.Where(field => TrainerCatalog.CanApply(snapshot, field))
            .Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        trainerSourceView = new(snapshot.ProcessId, snapshot.StartTicks, player with { Fields = fields },
            EngineObjectFilter.Text, overviewId.ToString(CultureInfo.InvariantCulture),
            sourceId.ToString(CultureInfo.InvariantCulture), link, editors);
    }

    bool ReturnForInlineEditor(TrainerAction action, EnginePlayer? selected)
    {
        if (trainerSourceView is not { } view || !view.Matches(engineSnapshot)
            || EngineObjectFilter.Text != view.SourceId || selected?.Identity != view.SourceIdentity
            || action.OwnerIdentity != view.SourceIdentity || action.Target != view.OverviewId
            || !view.OverviewEditors.Contains(action.Field) || !CanReturnToEngineObject
            || engineObjectBack[^1] != (view.OverviewFilter, view.Overview.Identity))
            return false;
        ReturnToEngineObject();
        return true;
    }

    (EngineSnapshot Snapshot, EnginePlayer Player, IReadOnlySet<string> Historical, TrainerInlineSource Source)? InlineTrainerView(
        EngineSnapshot? snapshot, EnginePlayer? selected)
    {
        if (trainerSourceView is not { } view) return null;
        bool atSource = EngineObjectFilter.Text == view.SourceId;
        bool returning = EngineObjectFilter.Text == view.OverviewFilter;
        if (snapshot == null || !view.Matches(snapshot) || (!atSource && !returning)
            || returning && snapshot is { Complete: true } && selected != null
            || atSource && selected != null && selected.Identity != view.SourceIdentity)
        {
            trainerSourceView = null;
            return null;
        }

        EngineAttribute? live = atSource && snapshot is { Complete: true, WatchOnly: false }
            && selected?.Identity == view.SourceIdentity
            // The probe names these projections player.<source field>.
            ? selected.Fields.FirstOrDefault(field => field.Name == view.Link.Name["player.".Length..]
                && field.Type == view.Link.Type && TrainerCatalog.CanShowInQuickPanel(snapshot, field))
            : null;
        var historical = new HashSet<string>(StringComparer.Ordinal);
        var fields = new List<EngineAttribute>(view.Overview.Fields.Count);
        foreach (var field in view.Overview.Fields)
        {
            if (live != null && field.Name == view.Link.Name)
            {
                fields.Add(live with { Label = field.Label, Meaning = field.Meaning, Group = field.Group,
                    EvidenceRank = field.EvidenceRank });
                continue;
            }
            if (field.Name == live?.Name) continue;
            historical.Add(field.Name);
            string? editorSource = field.Name == view.Link.Name ? view.SourceId
                : view.OverviewEditors.Contains(field.Name) && (field.Type != "Bool" || atSource && selected?.Identity == view.SourceIdentity)
                    ? view.OverviewId : null;
            fields.Add(field with { CanTrialWrite = false, CanLock = false, CanConfirmEffect = false,
                StorageBinding = null, LiveLockTarget = false, ShowInQuickPanel = true,
                SourceObjectId = editorSource,
                Group = editorSource != null && field.Group.Length == 0 ? "其它已识别" : field.Group,
                WriteUnavailableReason = "上次实读，正在切换或等待刷新。" });
        }

        var overview = view.Overview with
        {
            Identity = atSource && selected?.Identity == view.SourceIdentity ? view.SourceIdentity : view.Overview.Identity,
            Fields = fields,
            DisplayName = view.Overview.DisplayName + (live != null ? "" : " · 正在重新读取")
        };
        return (snapshot with { Complete = true, LockStatus = live != null ? snapshot.LockStatus : null,
            SingleTrialAvailable = live != null && snapshot.SingleTrialAvailable,
            ExperimentalLockAvailable = live != null && snapshot.ExperimentalLockAvailable }, overview, historical,
            new(view.Overview.Identity, view.Link.Name, live?.Name));
    }
}
