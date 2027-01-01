using System.IO;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using System.Windows;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    string AssistantTarget()=>numericTrainer is {} numeric ? (numeric.Memory.IsAlive ? NumericOwner(numeric.Memory) : "none")
        : engineSnapshot is {} snapshot?$"{snapshot.ProcessId}:{snapshot.StartTicks}:{(EnginePlayers.SelectedItem as PlayerChoice)?.Identity}":scanner is {} current?$"{current.Memory.ProcessId}:{current.Memory.StartTicks}":"none";

    AssistantContext? AssistantScanCandidates()
    {
        if (numericTrainer is not {} numeric || !numeric.Memory.IsAlive ||
            trainer is not { WindowState: not WindowState.Minimized } panel) return null;
        string owner = NumericOwner(numeric.Memory);
        var evidence = panel.VisibleNumericCandidateEvidence(owner);
        if (evidence.Count == 0) return null;
        bool confirmed = profileGameplayConfirmed && profileToken == $"{numeric.Memory.ProcessId}:{numeric.Memory.StartTicks}";
        var gameplay = TrainerCatalog.Gameplay(gameProfile.Gameplay, confirmed);
        var context = CandidateReviewContext(owner, evidence, gameplay);
        return context == null ? null : context with
        {
            Prior = profileToken == $"{numeric.Memory.ProcessId}:{numeric.Memory.StartTicks}"
                ? PriorContext(gameProfile.Engine, confirmed ? gameProfile.Gameplay : "") : null
        };
    }

    static AssistantContext? CandidateReviewContext(string owner, IReadOnlyList<ObservedNumberGroup> evidence,
        TrainerGameplay gameplay = TrainerGameplay.General)
    {
        var eligible = evidence.Where(group => group.EvidenceRank > 0
            && group.Alternatives.Any(number => number.EvidenceRank > 0)).ToArray();
        if (eligible.Length == 0) return null;

        // Rank 1 supports direction only. Ranks 2 and 3 match a current before/after pair.
        static bool HasPair(ObservedNumber number) =>
            number.EvidenceRank >= 2 && !string.IsNullOrWhiteSpace(number.LastChange);
        static bool HasPairedGroup(ObservedNumberGroup group) =>
            group.EvidenceRank >= 2 && group.Alternatives.Any(HasPair);

        const int maximumReviewGroups = 8;
        var positions = Enumerable.Range(0, eligible.Length);
        // Two paired groups suffice to establish that ownership is ambiguous.
        // Reserve those rows, then retain the display order of the included groups.
        var pairedPositions = positions.Where(index => HasPairedGroup(eligible[index])).Take(2).ToArray();
        var previewed = positions.Where(index => !pairedPositions.Contains(index))
            .Take(maximumReviewGroups - pairedPositions.Length).Concat(pairedPositions)
            .Order().Select(index => eligible[index]).ToArray();
        var paired = previewed.Where(HasPairedGroup).Take(2).ToArray();
        var (observationChoice, nextObservation) = paired switch
        {
            [] => (CandidateObservation.RecordChange, "当前保留样本只有变化方向或缺少可靠前后值。记录同一对象在一次动作前后的画面数值。"),
            [var group] when group.TransitionMatches == 1
                && group.Alternatives.Where(HasPair).Select(number => number.Kind).Distinct().Skip(1).Any()
                => (CandidateObservation.CompareTypes, "当前保留样本中只有一处具备成对线索。用同一组前后值和单位区分该处的存储类型，对象归属仍待核对。"),
            [var group] when group.TransitionMatches == 1 && group.PercentMatchCount > 1
                => (CandidateObservation.VerifyOwner, "当前保留样本中同一候选已吻合两组不同的画面前后值。下一步核对对象归属和游戏效果。"),
            [var group] when group.TransitionMatches == 1
                => (CandidateObservation.VerifyOwner, "当前保留样本有一组成对线索。核对该位置是否属于当前对象，并区分实际存储与显示缓存。"),
            _ => (CandidateObservation.VerifyOwner, "当前保留样本中多个位置具备成对线索。优先核对当前对象的实际存储归属。")
        };

        var candidates = previewed
            .Select((group, index) => new
            {
                Candidate = index + 1,
                MatchingLocations = group.TransitionMatches,
                Interpretations = group.Alternatives.Where(number => number.EvidenceRank > 0).Select(number => new
                {
                    Type = number.Kind.ToString(), number.Value, number.LastChange, number.Evidence,
                    PercentMatch = number.PercentMatch is { } match ? new
                    {
                        DisplayBefore = match.Before, DisplayAfter = match.After,
                        Matches0To100 = match.Direct, Matches0To1 = match.Ratio, DisplayRoundedUp = match.Rounded,
                        match.MatchedPairs,
                        SuppliedCapacities = match.Capacities is { } capacities ? new { capacities.Before, capacities.After } : null
                    } : null
                }).ToArray()
            }).ToArray();
        bool includesPercentMatch = candidates.Any(candidate => candidate.Interpretations.Any(number => number.PercentMatch != null));
        bool includesSuppliedCapacity = candidates.Any(candidate =>
            candidate.Interpretations.Any(number => number.PercentMatch?.SuppliedCapacities != null));
        return new(owner, JsonSerializer.Serialize(new
        {
            Gameplay = gameplay == TrainerGameplay.General ? "待判断" : TrainerCatalog.GameplayLabel(gameplay),
            MatchScope = "retained_samples",
            Evidence = "筛选或方向事件只提供变化线索。字段含义、对象归属和游戏效果均待核对。编号只对应本次预览。"
                + "MatchingLocations 只统计当前保留且可实读样本中的匹配位置。未采样或已回收的位置仍可能吻合。"
                + (eligible.Length > previewed.Length
                    ? "组数包含当前页可带入的全部候选。本次最多附八组，优先保留判断下一步所需的成对证据，入选组按快捷窗顺序编号。"
                    : "")
                + (includesPercentMatch
                    ? "Value 是最新原始存储读数，LastChange 是用于核对的原始采样。原始值继续变化时，画面整数百分比可能保持不变。"
                        + "PercentMatch 的画面值以百分比计，数值可能同时吻合多种表示。"
                        + "MatchedPairs 统计同一候选同一类型吻合的不同前后值。"
                        + (includesSuppliedCapacity ? "SuppliedCapacities 是用户输入的前后容量，用于换算存储量。" : "")
                    : ""),
            EvidenceGroups = eligible.Length,
            ObservationChoice = JsonNamingPolicy.SnakeCaseLower.ConvertName(observationChoice.ToString()),
            NextObservation = nextObservation,
            Candidates = candidates
        }, new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        }), LocalOnly: true)
        {
            RecommendedObservation = observationChoice,
            Advisory = BuildAdvisoryContext(previewed, eligible.Length > 5),
            // Kept locally. List order and the latest raw value can change without retiring the matched samples.
            CandidateEvidenceStamp = JsonSerializer.Serialize(eligible.Where(HasPairedGroup)
                .OrderBy(group => group.Id, StringComparer.Ordinal)
                .Select(group => new
                {
                    group.Id, group.TransitionMatches, group.PercentMatchCount,
                    Interpretations = group.Alternatives.Where(HasPair).OrderBy(number => number.Id, StringComparer.Ordinal)
                        .ThenBy(number => number.Kind)
                        .Select(number => new
                        {
                            number.Id, number.Kind, number.Binding, number.LastChange,
                            number.PercentMatch,
                            BeforeCapacity = number.PercentMatch?.Capacities?.Before,
                            AfterCapacity = number.PercentMatch?.Capacities?.After
                        })
                }))
        };
    }
    AssistantContext? AssistantField()
    {
        if(engineSnapshot is not {Complete:true} snapshot || EngineFields.SelectedItem is not EngineFieldRow row)return null;
        var field=snapshot.Players.FirstOrDefault(p=>p.Identity==displayedIdentity)?.Fields.FirstOrDefault(f=>f.Name==row.Name);
        if(field==null)return null;
        return new(AssistantTarget(),JsonSerializer.Serialize(new{snapshot.Engine,snapshot.Rule,field.Name,field.Type,field.Value,field.Label,field.SourceName,field.EditScale,field.EditUnit,field.EditScope,Note=field.Note[..Math.Min(field.Note.Length,500)],ObservedAt=engineSampleTime.ToString("o"),Evidence="实读字段；含义及游戏效果不因此确认"},new JsonSerializerOptions{WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))
        {
            Prior = PriorContext(snapshot.Engine,
                profileGameplayConfirmed && profileToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}" ? gameProfile.Gameplay : "",
                field.Name, field.SourceName)
        };
    }
    AssistantContext? AssistantDiagnostics()
    {
        var events=engineDiagnostics.Events.TakeLast(6).Select(e=>new{e.Kind,e.Code,e.Field,e.Type,e.Before,e.Target,e.Observed,At=e.AtUtc.ToString("o")}).ToArray();
        if(events.Length==0)return null;
        return new(AssistantTarget(),JsonSerializer.Serialize(new{Engine=engineSnapshot?.Engine??"未读取",Events=events,Evidence="最多6条选定诊断的数值与错误码；不包含地址、路径或完整转储"},new JsonSerializerOptions{WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
    }

    AssistantContext AssistantTableContext()
    {
        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        string? profileRef = string.IsNullOrWhiteSpace(gameProfile.Reference) ? null : gameProfile.Reference;
        if (ReadTableEngine() is { } sample)
        {
            var snapshot = sample.Snapshot;
            var allFields = sample.Player.Fields;
            var allHints = snapshot.FieldNameHints ?? [];
            string BuildEnginePayload(int fieldTake, int hintTake) => JsonSerializer.Serialize(new
            {
                Mode = "attached_engine",
                sample.Game.ProcessName,
                Engine = snapshot.Engine,
                EngineFamilyHint = sample.Game.EngineFamily,
                Rule = snapshot.Rule,
                GameProfile = profileRef,
                Fields = allFields.Take(fieldTake).Select(f => new
                {
                    f.Name, f.Label, f.Type, f.Value, f.EditScope, f.Group, f.CanTrialWrite
                }).ToArray(),
                FieldNameHints = allHints.Take(hintTake).Select(h => new { h.Name, h.Label }).ToArray(),
                Boundary = "仅限从上述真实已发现字段中选取 engine_field，不得凭空虚构偏移或地址。"
            }, jsonOptions);

            int fieldCount = Math.Min(allFields.Count, 40);
            int hintCount = Math.Min(allHints.Count, 24);
            string payload = BuildEnginePayload(fieldCount, hintCount);
            while (payload.Length > 11500 && (fieldCount > 5 || hintCount > 0))
            {
                if (hintCount > 0) hintCount = Math.Max(0, hintCount / 2);
                else fieldCount = Math.Max(5, fieldCount / 2);
                payload = BuildEnginePayload(fieldCount, hintCount);
            }
            return new(AssistantTarget(), payload.Length <= 11500 ? payload : BuildEnginePayload(0, 0), LocalOnly: false)
            {
                Prior = PriorContext(snapshot.Engine,
                    profileGameplayConfirmed && profileToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}" ? gameProfile.Gameplay : "")
            };
        }
        if ((CurrentNeighborhood(scanner) != null ? scanner : numericTrainer) is { Memory.IsAlive: true } numeric)
        {
            var (_, numbers) = numeric.ReadConfirmedNumbers();
            var hint = ReadTableTargetScope(numeric);
            var structure = CurrentObservationStructure(numeric);
            var neighborSlots = structure?.Neighbors.Take(16)
                .Select(n => new { n.RelativeOffset, Kind = n.Kind.ToString(), n.Value }).ToArray();
            var staticLeads = structure?.PointerLeads.Take(4)
                .Select(l => new { l.Expression, l.Displacement, l.PointerWidthBytes }).ToArray();
            string payload = JsonSerializer.Serialize(new
            {
                Mode = "attached_native_scan",
                hint.ProcessName,
                Engine = "通用扫描（无具名字段）",
                EngineFamilyHint = hint.EngineFamily,
                GameProfile = profileRef,
                Neighborhood = CurrentNeighborhood(numeric),
                L0LayoutHint = string.IsNullOrWhiteSpace(observationL0?.SummaryHint) ? null : observationL0.SummaryHint,
                StrideHint = lastStrideReport is null ? null : new { lastStrideReport.StrideBytes, UnitCount = lastStrideReport.Units.Count, lastStrideReport.AutoDetected },
                TargetField = structure is null ? null : new { structure.FieldName, Kind = structure.TargetKind.ToString(), structure.PointerWidthBytes },
                NeighborhoodSlots = neighborSlots,
                StaticPointerLeads = staticLeads,
                ConfirmedNumbers = numbers.Take(24).Select(n => new { n.Name, Kind = n.Kind.ToString(), n.Value, n.CanApply }).ToArray(),
                FieldNameHints = quickFieldNameHints.Take(24).Select(h => new { h.Name, h.Label }).ToArray(),
                Boundary = "纯原生或未获具名字段时不得编造绝对内存地址；请结合 NeighborhoodSlots 的相对偏移与类型关系用 binding_kind=\"session_address\" 与 session_only=true 生成待查找槽位。"
            }, jsonOptions);
            return new(AssistantTarget(), payload.Length <= 11500 ? payload : JsonSerializer.Serialize(new
            {
                Mode = "attached_native_scan",
                Neighborhood = CurrentNeighborhood(numeric),
                NeighborhoodSlots = neighborSlots?.Take(8).ToArray(),
                StaticPointerLeads = staticLeads?.Take(2).ToArray(),
                Boundary = "可见资料超过预算；请基于上述精选邻域槽位生成待人工核对的 session_address 草案。"
            }, jsonOptions));
        }
        string offlinePayload = JsonSerializer.Serialize(new
        {
            Mode = "unattached_conversational",
            ProcessName = "",
            EngineFamilyHint = "generic",
            GameProfile = profileRef,
            Boundary = "当前未连接任何游戏进程；请根据用户指定的游戏与公开引擎结构生成标注「AI草案·待核对」的 cheatl.ttc_table/1 草案，严禁编造内存地址。"
        }, jsonOptions);
        return new(AssistantTarget(), offlinePayload);
    }
    void InitializeAssistant(bool offline)
    {
        string settingsPath = Path.Combine(UserDataPaths.Root, "AI", "settings.json");
        var settings = new AiSettingsStore(settingsPath);
        var screen = new ScreenPreferencesStore(Path.Combine(Path.GetDirectoryName(settingsPath)!, "screen-translation.json"));
        if (!offline)
        {
            settings.RecoverCorruptSettings();
            screen.RecoverCorruptSettings();
        }
        AiPanel.Initialize(settings,AssistantField,AssistantDiagnostics,!offline);
        AiPanel.CandidateContext=AssistantScanCandidates;
        AiPanel.TableContext=AssistantTableContext;
        AiPanel.ImportTtcPack=pack=>PreviewAndImportCustomTablePacks([new("AI生成.ttc.json", pack)]);
        TranslationPanel.Initialize(settings,screen,offline);
        TranslationPanel.ResolveConnection=AiPanel.ConnectionForTranslation;
        AiPanel.ProfileContext=()=>new(AssistantTarget(),gameProfile.Reference);
        AiPanel.CurrentProfile=()=>gameProfile;
        AiPanel.BindToolControl(assistantToolDispatcher, RecordAssistantConfirmedExperience);
        Closed+=(_,_)=>profileCancellation?.Cancel();
        AiPanel.ObserveTarget(AssistantTarget());
    }
}
