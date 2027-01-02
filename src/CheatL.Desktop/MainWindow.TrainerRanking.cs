using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CheatL.Assistant;
using CheatL.Core;
using CheatL.Core.GamePacks;

namespace CheatL.Desktop;

internal sealed record TrainerRankDetails(int Score, string Label, bool Changed, EffectivenessVerdict Verdict, string Explanation,
    string? SuggestedGroup = null, AttributeActionPolicy? SuggestedPolicy = null, string? PolicyAdviceNote = null,
    string? SuggestedTargetHint = null, bool BoundCurrentResource = false, bool SkipLocalAdvisor = false,
    string? OfficialTitle = null, string? OfficialLanguage = null, bool LocalModelTranslated = false);
internal sealed record TrainerRankSnapshot(string GenreLabel, IReadOnlyDictionary<string, TrainerRankDetails> Fields);

public partial class MainWindow
{
    readonly L0PriorStore trainerPriorStore = new(conceptLabel: id => FeatureVocabulary.Concepts.GetValueOrDefault(id)?.Label);
    readonly EffectivenessFeedbackStore trainerFeedback = new();
    readonly Dictionary<RankObservationKey, RankObservation> trainerRankObservations = new();
    readonly HashSet<(int ProcessId, long StartTicks, string Identity, string StorageBinding)> recordedSnapbackBindings = new();
    L0RankingSnapshot? trainerRankingPriors;
    DateTimeOffset trainerPriorCheckedAt;
    bool trainerPriorLoading;
    bool trainerFeedbackReady;
    (int ProcessId, long StartTicks, string Owner) trainerObservationOwner;
    (int ProcessId, long StartTicks, string Engine, TrainerGameplay GameplayHint, bool Complete, bool WatchOnly,
        bool GenericReadOnly, bool SingleTrialAvailable, bool ExperimentalLockAvailable,
        string PlayerIdentity, IReadOnlyList<EngineAttribute> Fields, string Description, string GameKey,
        bool FeedbackReady, GameGenreLookupResult? PreStageGenre,
        L0RankingSnapshot? Prior, GamePackIndex? PackIndex,
        Func<EngineSnapshot, EnginePlayer, EngineAttribute, string?>? SessionTranslation,
        TrainerRankSnapshot Result)? trainerLastRanks;
    (int ProcessId, long StartTicks, string Key)? trainerLocalGameKey;
    (int ProcessId, long StartTicks)? trainerTranslationScope;
    LocalTrainerTranslator? trainerTranslator;
    LocalFieldAdvisor? trainerFieldAdvisor;
    LocalPanelJudgeAdvisor? trainerPanelJudge;
    LocalGuidedDiscoveryAdvisor? trainerGuidedAdvisor;
    GuidedDiscoveryPlan? activeGuidedDiscoveryPlan;
    (int ProcessId, long StartTicks, string ModelTag)? guidedDiscoveryScope;
    bool guidedDiscoveryInFlight;
    EngineGuidedDiscoveryHints? pendingGuidedDiscoveryHints;
    int localExperienceBoostVersion;
    (string Fingerprint, string Engine, int Version, IReadOnlyDictionary<string, StructuralExperienceBoost> Map)? localExperienceBoostCache;

    void InvalidateLocalExperienceBoostCache()
    {
        localExperienceBoostVersion++;
        localExperienceBoostCache = null;
        trainerLastRanks = null;
    }

    IReadOnlyDictionary<string, StructuralExperienceBoost> GetCachedLocalExperienceBoosts(string? fingerprintId, string engine)
    {
        if (trainerOffline || string.IsNullOrWhiteSpace(engine))
            return System.Collections.Immutable.ImmutableDictionary<string, StructuralExperienceBoost>.Empty;
        string fp = fingerprintId ?? "";
        if (localExperienceBoostCache is { } hit
            && hit.Version == localExperienceBoostVersion
            && string.Equals(hit.Fingerprint, fp, StringComparison.Ordinal)
            && string.Equals(hit.Engine, engine, StringComparison.Ordinal))
            return hit.Map;
        var loaded = localExperienceStore.QueryStructuralBoostMap(fp.Length == 0 ? null : fp, engine);
        localExperienceBoostCache = (fp, engine, localExperienceBoostVersion, loaded);
        return loaded;
    }

    // An optional local session translation can change the view label only.
    internal Func<EngineSnapshot, EnginePlayer, EngineAttribute, string?>? TrainerSessionTranslation { get; set; }

    // Only the active session can supply the installation root. Never search an unrelated
    // save/table folder or block the dispatcher on directory and archive I/O.
    sealed record NameScope(int ProcessId, long StartTicks, string Executable, string Language);
    NameScope? trainerNameScope;
    GameLocalizationResolver trainerNames = GameLocalizationResolver.Empty;
    Task trainerNameLoad = Task.CompletedTask;

    GameLocalizationResolver NamesForTrainer(EngineSnapshot snapshot)
    {
        if (closing || scanner?.Memory is not { } m || snapshot.ProcessId != m.ProcessId
            || snapshot.StartTicks != m.StartTicks || string.IsNullOrWhiteSpace(m.ExecutablePath))
        {
            if (trainerNameScope != null)
            {
                trainerNameScope = null;
                trainerLastRanks = null;
                trainerNames = GameLocalizationResolver.Empty;
            }
            return GameLocalizationResolver.Empty;
        }
        var language = PanelLanguage.Current.Code;
        if (trainerNameScope is { } current && current.ProcessId == m.ProcessId && current.StartTicks == m.StartTicks
            && current.Executable == m.ExecutablePath && current.Language == language) return trainerNames;
        trainerLastRanks = null;
        trainerNames = GameLocalizationResolver.Empty;
        trainerNameScope = new(m.ProcessId, m.StartTicks, m.ExecutablePath, language);
        trainerNameLoad = LoadTrainerNames(trainerNameScope);
        return trainerNames;
    }

    async Task LoadTrainerNames(NameScope scope)
    {
        await Task.Yield();
        if (closing || !ReferenceEquals(trainerNameScope, scope)) return;
        var loaded = await Task.Run(() => GameLocalizationResolver.ForExecutable(scope.Executable, scope.Language));
        if (closing || !ReferenceEquals(trainerNameScope, scope) || scanner?.Memory is not { } memory
            || memory.ProcessId != scope.ProcessId || memory.StartTicks != scope.StartTicks
            || memory.ExecutablePath != scope.Executable || PanelLanguage.Current.Code != scope.Language)
        {
            if (ReferenceEquals(trainerNameScope, scope)) trainerNameScope = null;
            return;
        }
        trainerNames = loaded;
        if (loaded.Count == 0) return;
        trainerLastRanks = null;
        if (trainer != null && engineSnapshot?.ProcessId == scope.ProcessId && engineSnapshot.StartTicks == scope.StartTicks)
            RefreshTrainer();
    }

    TrainerRankSnapshot RankTrainerFields(EngineSnapshot snapshot, EnginePlayer player)
    {
        var names = NamesForTrainer(snapshot);
        if (!trainerOffline) RefreshTrainerPriors();
        bool sameProfile = profileToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}";
        string description = sameProfile && profileGameplayConfirmed ? gameProfile.Gameplay : "";
        var (gameKey, stableGame) = TrainerFeedbackGame(snapshot, sameProfile);
        var activePackIndex = ActiveGamePackIndexFor(snapshot);
        if (trainerLastRanks is { } cached
            && cached.ProcessId == snapshot.ProcessId && cached.StartTicks == snapshot.StartTicks
            && cached.Engine == snapshot.Engine && cached.GameplayHint == snapshot.GameplayHint
            && cached.Complete == snapshot.Complete && cached.WatchOnly == snapshot.WatchOnly
            && cached.GenericReadOnly == snapshot.GenericReadOnly
            && cached.SingleTrialAvailable == snapshot.SingleTrialAvailable
            && cached.ExperimentalLockAvailable == snapshot.ExperimentalLockAvailable
            && cached.PlayerIdentity == player.Identity
            && ReferenceEquals(cached.Fields, player.Fields)
            && cached.Description == description && cached.GameKey == gameKey
            && cached.FeedbackReady == trainerFeedbackReady
            && cached.PreStageGenre == preStageGenre
            && ReferenceEquals(cached.Prior, trainerRankingPriors)
            && ReferenceEquals(cached.PackIndex, activePackIndex)
            && ReferenceEquals(cached.SessionTranslation, TrainerSessionTranslation)) return cached.Result;

        var owner = (snapshot.ProcessId, snapshot.StartTicks, player.Identity);
        if (trainerObservationOwner != owner)
        {
            trainerRankObservations.Clear();
            trainerObservationOwner = owner;
        }
        // Eagerly bind disk-cached local AI translators before ScoreTrainerAttributes so reopening/tier-switch renders cached labels on frame 1.
        if (!trainerOffline && TrainerSessionTranslation == null && snapshot is { Complete: true, WatchOnly: false })
        {
            var translationScope = (snapshot.ProcessId, snapshot.StartTicks);
            if (trainerTranslationScope != translationScope)
            {
                ResetTrainerTranslations();
                trainerTranslator = new();
                trainerFieldAdvisor = new();
                trainerPanelJudge = new();
                trainerGuidedAdvisor = new();
                trainerTranslationScope = translationScope;
            }
        }
        var active = GatherTrainerChanges(snapshot, player);
        var snapshotRanks = ScoreTrainerAttributes(snapshot, player, player.Fields, active, description, sameProfile, gameKey, stableGame, recordFeedback: true, names);
        trainerLastRanks = (snapshot.ProcessId, snapshot.StartTicks, snapshot.Engine, snapshot.GameplayHint,
            snapshot.Complete, snapshot.WatchOnly, snapshot.GenericReadOnly, snapshot.SingleTrialAvailable,
            snapshot.ExperimentalLockAvailable, player.Identity, player.Fields, description, gameKey,
            trainerFeedbackReady, preStageGenre, trainerRankingPriors, activePackIndex, TrainerSessionTranslation,
            snapshotRanks);
        return snapshotRanks;
    }

    TrainerRankSnapshot EvaluateAttributesReadOnly(EngineSnapshot snapshot, EnginePlayer player, IEnumerable<EngineAttribute> candidateFields)
    {
        bool sameProfile = profileToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}";
        string description = sameProfile && profileGameplayConfirmed ? gameProfile.Gameplay : "";
        var (gameKey, stableGame) = TrainerFeedbackGame(snapshot, sameProfile);
        return ScoreTrainerAttributes(snapshot, player, candidateFields.ToArray(), [], description, sameProfile, gameKey, stableGame, recordFeedback: false);
    }

    static EngineFieldNameHint[] RankFieldNameHints(EngineFieldNameHint[] declarations, string engine,
        string description, TrainerGameplay gameplay, L0RankingSnapshot? prior)
    {
        if (prior?.Status != L0PriorStatus.Available) prior = null;
        var fields = declarations.Select(hint =>
        {
            var field = DescribeTrainerField(new(hint.Name, "", "", hint.Label, CanLock: false), engine, prior);
            int priority = EngineFieldNames.MetadataHintPriority(hint.Name);
            var semantics = TrustedTrainerSemantics(field.Semantics);
            bool noise = priority == 3 || EngineFieldNames.IsPresentationHintNoise(hint.Name)
                || semantics?.RoleTier == "noise" || field.Topology?.IsNoise == true;
            return (Hint: hint, Field: field, Priority: priority, Semantics: semantics, Noise: noise);
        }).ToArray();
        var genre = SelectTrainerGenre(fields.Where(item => !item.Noise).Select(item => item.Field).ToArray(),
            prior, description, gameplay, preStage: null, out _);
        string genreKey = AttributeRankingEngine.GenreKey(genre);
        string legacyGenre = AttributeRankingEngine.LegacyGenre(genre);
        return fields.Select(item =>
        {
            var field = item.Field;
            string token = field.FieldToken;
            bool timeScale = token is "timescale" or "gametimescale" or "simulationtimescale";
            bool core = item.Priority == 0 || EngineFieldNames.IsCurrentHealth(token) || EngineFieldNames.IsMoney(token)
                || timeScale || token is "ammo" or "ammunition" or "ammocount" or "roundsleft"
                or "speed" or "movespeed" or "movementspeed";
            bool primary = item.Priority == 1 || TrainerCatalog.IsRecognizedGameplayKey(token);
            string role = item.Noise ? "noise" : item.Semantics?.RoleTier ?? (core ? "core" : primary ? "primary" : "");
            string concept = item.Semantics?.ConceptId is { Length: > 0 } id ? id : field.Symbol?.ConceptId ?? "";
            var priority = prior?.GenrePriority(genreKey, concept);
            var pattern = prior?.LegacyPattern(engine, legacyGenre, concept);
            int priorWeight = pattern == null ? 0 : (int)Math.Min(8, Math.Log2(1d + pattern.MaterialCount));
            double topology = field.Topology?.PriorityBoost ?? 0;
            // A declared class name can match an L0 topology prior. It never proves a player instance,
            // storage, a current value or a change, and there is no feedback for an unobserved field.
            var rank = AttributeRankingEngine.Score(field.Field, genre, new(item.Noise ? "" : token, "", "", role,
                item.Noise ? 0 : item.Semantics?.Confidence ?? 0, item.Noise ? Math.Min(0, topology) : topology,
                item.Noise ? 0 : priority?.Weight ?? 0, 0, item.Noise ? 0 : priorWeight, 0, false));
            string? translation = item.Semantics?.ZhLabel ?? (IsTrainerLabel(field.Symbol?.Label) ? field.Symbol!.Label : null);
            if (translation == null && !IsTrainerLabel(item.Hint.Label))
                translation = timeScale ? "游戏倍速" : token switch
                {
                    "ammo" or "ammunition" => "弹药",
                    "ammocount" => "弹药数量",
                    _ => null
                };
            string label = TrainerFieldLabel(field, translation);
            if (!IsTrainerLabel(label)) label = "含义待判断";
            else if (!label.StartsWith("推测：", StringComparison.Ordinal)) label = "推测：" + label;
            bool matchedPrior = item.Semantics != null || field.Topology != null || field.Symbol != null || priority != null || pattern != null;
            string basis = item.Noise ? "界面、配置或其他非玩法线索降权"
                : core || primary ? "玩法字段名" : "字段名";
            if (matchedPrior) basis += " · L0 静态先验";
            string reason = $"未实读 · {basis} · {rank.Score} 分（{rank.Explain()}）";
            if (item.Hint.Reason.Length != 0) reason += " · " + item.Hint.Reason;
            return (Rank: rank.Score, Hint: item.Hint with { Label = label, Reason = reason });
        }).OrderByDescending(item => item.Rank).Select(item => item.Hint).ToArray();
    }

    string currentResolvedGenreKey = "";

    static TrainerSubGenre SelectTrainerGenre(IReadOnlyList<RankingField> fields, L0RankingSnapshot? prior,
        string description, TrainerGameplay gameplay, GameGenreLookupResult? preStage, out string genrePrefix)
    {
        var genre = AttributeRankingEngine.FromDescription(description);
        if (genre != TrainerSubGenre.General)
        {
            genrePrefix = "资料推断：";
            return genre;
        }
        if (preStage != null)
        {
            var pre = AttributeRankingEngine.GenreFromKey(preStage.GenreKey);
            if (pre != TrainerSubGenre.General)
            {
                genrePrefix = string.IsNullOrWhiteSpace(preStage.SourceTag) ? "对照表：" : preStage.SourceTag + "：";
                return pre;
            }
        }
        genre = InferTrainerGenre(fields, prior);
        if (genre != TrainerSubGenre.General)
        {
            genrePrefix = "自动推断：";
            return genre;
        }
        genrePrefix = "自动推断：";
        return gameplay switch
        {
            TrainerGameplay.DrivingSurvival => TrainerSubGenre.DrivingSurvival,
            TrainerGameplay.Combat => TrainerSubGenre.ActionCombat,
            TrainerGameplay.Story => TrainerSubGenre.StoryNarrative,
            TrainerGameplay.Growth => TrainerSubGenre.LifeSimGrowth,
            TrainerGameplay.Construction => TrainerSubGenre.CityBuilder,
            _ => TrainerSubGenre.General
        };
    }

    TrainerRankSnapshot ScoreTrainerAttributes(EngineSnapshot snapshot, EnginePlayer player, IReadOnlyList<EngineAttribute> sourceFields,
        HashSet<RankObservationKey> active, string description, bool sameProfile, string gameKey, bool stableGame, bool recordFeedback, GameLocalizationResolver? names = null)
    {
        string engine = PriorContext(snapshot.Engine, "").EngineFamily;
        var fields = sourceFields.Select(field => DescribeTrainerField(field, engine, trainerRankingPriors)).ToArray();
        var genre = SelectTrainerGenre(fields, trainerRankingPriors, description, snapshot.GameplayHint, preStageGenre, out string genrePrefix);
        string genreKey = AttributeRankingEngine.GenreKey(genre);
        string resolvedGenreKey = genre == TrainerSubGenre.General ? "" : genreKey;
        if (recordFeedback) currentResolvedGenreKey = resolvedGenreKey;
        string legacyGenre = AttributeRankingEngine.LegacyGenre(genre);
        var scopeCoherence = AnalyzeDictionaryScopeCoherence(fields);
        var ownerCohesion = AnalyzeOwnerCohesionAndPlausibility(snapshot, fields, active);
        var stickySource = AnalyzeDirectStickySourceWeights(snapshot, fields);
        var activePackIndex = ActiveGamePackIndexFor(snapshot);
        string activePackContext = activePackIndex != null ? currentGamePackContext : "";
        var localExpBoosts = GetCachedLocalExperienceBoosts(currentGameFingerprintId, engine);
        var positiveMoneyTokens = new HashSet<string>(StringComparer.Ordinal);
        var positiveMoneyOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cand in fields)
        {
            if (cand.Field.Type != "Bool" && EngineFieldNames.IsMoney(cand.FieldToken)
                && TrainerCatalog.CanApply(snapshot, cand.Field)
                && double.TryParse(cand.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mv)
                && double.IsFinite(mv) && mv > 0d)
            {
                positiveMoneyTokens.Add(cand.FieldToken);
                if (cand.OwnerToken.Length > 0) positiveMoneyOwners.Add(cand.OwnerToken);
            }
        }
        var result = new Dictionary<string, TrainerRankDetails>(StringComparer.Ordinal);
        foreach (var item in fields)
        {
            var field = item.Field;
            var feedbackKey = TrainerFeedbackKey(item, gameKey, stableGame, engine, genreKey);
            if (recordFeedback && !trainerOffline && field.ObservedSnapback && !string.IsNullOrEmpty(field.StorageBinding)
                && recordedSnapbackBindings.Add((snapshot.ProcessId, snapshot.StartTicks, player.Identity, field.StorageBinding))
                && trainerFeedback.CanRecord(feedbackKey))
            {
                try
                {
                    if (trainerFeedback.GetAdvice(feedbackKey)?.Verdict != EffectivenessVerdict.Ineffective)
                        trainerFeedback.Toggle(feedbackKey, EffectivenessVerdict.Ineffective, "reverted");
                    trainerFeedbackReady = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException) { }
            }
            var feedback = !trainerFeedbackReady ? null : trainerFeedback.GetAdvice(feedbackKey);
            bool changed = active.Contains(ObservationKey(field));
            var priority = trainerRankingPriors?.GenrePriority(genreKey, item.ConceptId);
            var pattern = trainerRankingPriors?.LegacyPattern(engine, legacyGenre, item.ConceptId);
            int priorWeight = pattern == null ? 0 : (int)Math.Min(8, Math.Log2(1d + pattern.MaterialCount));
            var trustedSemantics = TrustedTrainerSemantics(item.Semantics);
            bool demotedTemplate = scopeCoherence.DemotedTemplates.Contains(field.Name);
            bool demotedSnapback = field.ObservedSnapback;
            bool isInitialSeedConfig = IsInitialSeedConfigToken(item.FieldToken);
            bool isNonGameplayMeta = TrainerCatalog.IsNonGameplayMetadataToken(item.FieldToken);
            bool demotedScope = demotedTemplate || demotedSnapback || isInitialSeedConfig || isNonGameplayMeta || field.EditScope is "派生缓存" or "配置（高级）";
            string? knownGroup = !demotedScope && !snapshot.WatchOnly && feedback?.Verdict != EffectivenessVerdict.Ineffective
                && trustedSemantics?.RoleTier != "noise" && item.Topology?.IsNoise != true && TrainerCatalog.CanApply(snapshot, field)
                ? TrainerCatalog.RecognizedFieldTier(field) : null;
            bool missingResourceEvidence = (EngineFieldNames.ResourceClueForPath(field.Name) ?? EngineFieldNames.ResourceClue(item.FieldToken)) != null
                && (item.Resource == null || knownGroup == null);
            if (missingResourceEvidence) knownGroup = null;
            bool boundInventoryStock = !demotedScope && knownGroup == "核心状态"
                && EngineFieldNames.IsInventoryQuantity(field.Name)
                && !TrainerCatalog.IsTransientInventoryToken(item.FieldToken);
            var resource = knownGroup == "核心状态" ? item.Resource : null;
            bool boundCurrent = resource is { IsCapacity: false } || boundInventoryStock;
            bool liveMoveCtrlSpeed = !demotedScope && IsLiveMovementControllerOwner(item.OwnerToken)
                && item.FieldToken is ("speed" or "movespeed" or "movementspeed" or "runspeed" or "walkspeed" or "addspeed")
                && TrainerCatalog.CanApply(snapshot, field);
            bool isTentativeBuiltinSwitch = !demotedScope && TrainerCatalog.IsTentativeGameSwitch(field);
            string semanticRole = boundCurrent || liveMoveCtrlSpeed ? "core" : resource is { IsCapacity: true } ? "primary"
                : isTentativeBuiltinSwitch ? "primary"
                : demotedScope || missingResourceEvidence ? "" : (trustedSemantics?.RoleTier ?? (knownGroup switch
            {
                "核心状态" => "core",
                "主要" => "primary",
                _ => item.Semantics?.RoleTier ?? ""
            }));
            double confidence = Math.Max(item.Semantics?.Confidence ?? 0, resource != null || boundInventoryStock ? .60 : 0);
            int coherenceBoost = scopeCoherence.CoherenceBoostByField.GetValueOrDefault(field.Name);
            int ownerCohesionDelta = ownerCohesion.ScoreDeltaByField.GetValueOrDefault(field.Name);
            int stickyBoost = stickySource.GetValueOrDefault(field.Name);
            string? packNote = null;
            int packBoost = demotedScope ? 0 : GamePackPriorHelper.ComputeRankingBoost(activePackIndex, field.Name, item.FieldToken, out packNote);
            string scoringToken = item.FieldToken switch
            {
                "goldinternal" => "gold",
                "moneyinternal" => "money",
                "coinsinternal" => "coins",
                "currencyinternal" => "currency",
                _ => item.FieldToken
            };
            var signals = new AttributeRankingSignals(scoringToken, field.Structure?.Topology ?? "", item.Storage,
                semanticRole, demotedScope || missingResourceEvidence ? 0 : confidence,
                item.Topology is { IsNoise: true } noise ? Math.Min(-12, noise.PriorityBoost) : item.Topology?.PriorityBoost ?? 0,
                demotedScope ? 0 : priority?.Weight ?? 0,
                demotedScope ? 0 : StorageBoost(engine, item, trainerRankingPriors)
                    + AttributeRankingEngine.EngineStorageRuleBoost(engine, scoringToken, field.Type),
                demotedScope ? 0 : priorWeight,
                (feedback?.ScoreAdjustment ?? 0) + (demotedScope ? -28 : 0) + coherenceBoost + stickyBoost
                    + (boundInventoryStock ? 14 : 0), changed) { BoundCurrentResource = boundCurrent, PackPriorBoost = packBoost };
            if (knownGroup != null && !missingResourceEvidence && item.Topology?.IsNoise != true)
                signals = signals with { PriorWeight = signals.PriorWeight +
                    AttributeRankingEngine.DemandWeight(RuntimePriorGuide.Default, field, signals) };
            var rank = AttributeRankingEngine.Score(field, genre, signals);
            string label = TrainerFieldLabel(item, TrainerSessionTranslation?.Invoke(snapshot, player, field));
            var strategyAdvice = L0StrategyAdvisor.Match(trainerRankingPriors, engine, genreKey,
                item.OwnerToken, item.FieldToken, item.RawToken, field.Type);
            FieldPolicyAdvice? localAdvice = null;
            PanelJudgeEntry? judgeEntry = null;
            bool localModelTranslated = false;
            bool localAiResident = localModelStatus == LocalModelStatus.ResidentReady
                && selectedAiTier != LocalAiTier.ZeroModelT0;
            bool isEngineTimeScale = string.Equals(field.Name, "Time.timeScale", StringComparison.OrdinalIgnoreCase);
            if (localAiResident && !isEngineTimeScale && !trainerOffline && TrainerSessionTranslation == null
                && trainerTranslationScope == (snapshot.ProcessId, snapshot.StartTicks))
            {
                if (trainerPanelJudge?.CachedResult?.VerdictsByFieldKey.TryGetValue(field.Name, out var cachedJudge) == true)
                {
                    judgeEntry = cachedJudge;
                    if (judgeEntry.SuggestedZhLabel is { Length: > 0 } judgedLabel && IsUntranslated(label))
                    {
                        label = TrainerFieldLabel(item, judgedLabel);
                        localModelTranslated = true;
                    }
                }
                if (TrainerTranslationMetadata(engine, item, resolvedGenreKey, activePackContext) is { } metadata)
                {
                    if (IsUntranslated(label) && trainerTranslator is { } translator
                        && translator.CachedTranslation(metadata) is { } translated)
                    {
                        label = TrainerFieldLabel(item, translated);
                        localModelTranslated = true;
                    }
                    if (trainerFieldAdvisor is { } advisor)
                    {
                        localAdvice = advisor.CachedAdviceFor(metadata);
                        if (localAdvice?.Label is { Length: > 0 } advisedLabel && IsUntranslated(label))
                        {
                            label = TrainerFieldLabel(item, advisedLabel);
                            localModelTranslated = true;
                        }
                    }
                }
            }
            bool isZeroNumericValue = double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedNumeric)
                && parsedNumeric == 0;
            string? group = field.Group == "当前选中对象" ? "当前选中对象"
                : demotedScope ? "次要" : (field.Group is "核心状态" or "主要" ? field.Group : null);
            if (resource != null) group ??= knownGroup;
            if (!demotedScope && !missingResourceEvidence && group == null && trustedSemantics?.RoleTier is { } tier)
            {
                group = tier switch
                {
                    "core" when !isZeroNumericValue => "核心状态",
                    "core" or "primary" => "主要",
                    _ => null
                };
            }
            if (!demotedScope) group ??= knownGroup;
            // Zero-valued capacity/inactive fields (e.g. battle-only MaxHealth=0 in shop) never hijack 核心状态 ahead of live positive values,
            // EXCEPT live Day-1/Turn-1 current currency/money fields (e.g. _todayMoney=0, gold=0) on a live gameplay owner.
            string fullPathLower = (field.Name + " " + field.SourceName).ToLowerInvariant();
            bool isStaticConfigOwner = item.OwnerToken.EndsWith("config", StringComparison.Ordinal)
                && item.OwnerToken is not ("playerconfig" or "heroconfig" or "characterconfig" or "charconfig" or "unitconfig");
            bool isMetaUpgradeLevelCounter = item.FieldToken.StartsWith("levelof", StringComparison.Ordinal)
                || item.FieldToken.StartsWith("endlesslevelof", StringComparison.Ordinal);
            bool isSentinelVital = field.Type != "Bool"
                && (EngineFieldNames.IsCurrentHealth(item.FieldToken) || EngineFieldNames.IsMaximumHealth(item.FieldToken) || EngineFieldNames.IsCurrentMana(item.FieldToken))
                && double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vitalVal)
                && double.IsFinite(vitalVal) && vitalVal >= 99_000_000d;
            bool isStaticDataTemplate = (isStaticConfigOwner
                || isMetaUpgradeLevelCounter
                || isSentinelVital
                || fullPathLower.Contains("datablock", StringComparison.Ordinal)
                || fullPathLower.Contains("datatable", StringComparison.Ordinal)
                || fullPathLower.Contains("archetype", StringComparison.Ordinal)
                || fullPathLower.Contains("blueprint", StringComparison.Ordinal)
                || fullPathLower.Contains("configdata", StringComparison.Ordinal)
                || fullPathLower.Contains("presetdata", StringComparison.Ordinal)
                || fullPathLower.Contains("statdefinition", StringComparison.Ordinal)
                || fullPathLower.Contains("scriptableobjmgr", StringComparison.Ordinal)
                || fullPathLower.Contains("testcontroller", StringComparison.Ordinal)
                || fullPathLower.Contains("testctrller", StringComparison.Ordinal)
                || (fullPathLower.Contains("params.", StringComparison.Ordinal) && !fullPathLower.Contains("playerparams", StringComparison.Ordinal))
                || fullPathLower.Contains("fpscounter", StringComparison.Ordinal)
                || fullPathLower.Contains("gamesetting", StringComparison.Ordinal)
                || fullPathLower.Contains("shopsetting", StringComparison.Ordinal)
                || fullPathLower.Contains("heroso", StringComparison.Ordinal)
                || fullPathLower.Contains("levelso", StringComparison.Ordinal)
                || fullPathLower.Contains("mapso", StringComparison.Ordinal)
                || fullPathLower.Contains("animalso", StringComparison.Ordinal)
                || fullPathLower.Contains("numberroller", StringComparison.Ordinal)
                || fullPathLower.Contains("tiknumber", StringComparison.Ordinal)
                || fullPathLower.Contains("ticknumber", StringComparison.Ordinal)
                || fullPathLower.Contains("rollingnumber", StringComparison.Ordinal)
                || fullPathLower.Contains("analytics", StringComparison.Ordinal)
                || fullPathLower.Contains("gamerecord.", StringComparison.Ordinal)
                || fullPathLower.Contains("lastgamerecord.", StringComparison.Ordinal)
                || fullPathLower.Contains(".record.", StringComparison.Ordinal)
                || fullPathLower.Contains("outgamesave.", StringComparison.Ordinal)
                || fullPathLower.Contains("gameform.", StringComparison.Ordinal)
                || fullPathLower.Contains("uiform.", StringComparison.Ordinal)
                || fullPathLower.Contains("dropitemdata", StringComparison.Ordinal)
                || fullPathLower.Contains("dropdata", StringComparison.Ordinal)
                || fullPathLower.Contains("lootdata", StringComparison.Ordinal)
                || fullPathLower.Contains("loottable", StringComparison.Ordinal)
                || fullPathLower.Contains("rewarddata", StringComparison.Ordinal)
                || fullPathLower.Contains("leveldata", StringComparison.Ordinal)
                || fullPathLower.Contains("createdata", StringComparison.Ordinal)
                || fullPathLower.Contains("gameconstants", StringComparison.Ordinal)
                || fullPathLower.Contains("configmanager.", StringComparison.Ordinal)
                || fullPathLower.Contains("killertask", StringComparison.Ordinal)
                || fullPathLower.Contains("taskdata", StringComparison.Ordinal)
                || fullPathLower.Contains("questdata", StringComparison.Ordinal)
                || fullPathLower.Contains("missiondata", StringComparison.Ordinal)
                || fullPathLower.Contains("dummy", StringComparison.Ordinal)
                || fullPathLower.Contains("dumy", StringComparison.Ordinal)
                || fullPathLower.Contains("placeholder", StringComparison.Ordinal)
                || item.FieldToken.EndsWith("shown", StringComparison.Ordinal))
                && !fullPathLower.Contains("savedata", StringComparison.Ordinal)
                && !fullPathLower.Contains("profiledata", StringComparison.Ordinal)
                && !fullPathLower.Contains("rundata", StringComparison.Ordinal);
            bool isGenericStubOrTaskOwner = item.OwnerToken is "baseobject"
                || item.OwnerToken.EndsWith("task", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("quest", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("mission", StringComparison.Ordinal);
            bool blockedByMissingEvidence = missingResourceEvidence && field.Meaning?.Basis != "adapter_contract";
            bool isLiveBoundCurrentAllowZero = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isInitialSeedConfig
                && !isGenericStubOrTaskOwner && field.Type != "Bool" && TrainerCatalog.CanApply(snapshot, field)
                && resource is { IsCapacity: false };
            bool isPathCurrency = resource is { ConceptId: "M-0064", IsCapacity: false };
            bool isPathCurrentHealth = resource is { ConceptId: "M-0232", IsCapacity: false };
            bool isEnemyScope = fullPathLower.Contains(".enemy.", StringComparison.Ordinal)
                || fullPathLower.Contains(".enemies.", StringComparison.Ordinal)
                || fullPathLower.Contains(".monster.", StringComparison.Ordinal)
                || fullPathLower.Contains(".boss.", StringComparison.Ordinal);
            bool isLiveCurrentMoneyAllowZero = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isInitialSeedConfig
                && !isGenericStubOrTaskOwner
                && field.Type != "Bool" && TrainerCatalog.CanApply(snapshot, field)
                && ((EngineFieldNames.IsMoney(item.FieldToken)
                        && !item.FieldToken.Contains("max", StringComparison.Ordinal)
                        && !positiveMoneyTokens.Contains(item.FieldToken))
                    || isPathCurrency
                    || item.FieldToken is ("evopoints" or "evolutionpoints" or "dnapoints" or "dna"));
            if (group == "核心状态" && isZeroNumericValue && field.Type != "Bool"
                && !isLiveCurrentMoneyAllowZero
                && !isLiveBoundCurrentAllowZero
                && !string.Equals(field.Name, "Time.timeScale", StringComparison.OrdinalIgnoreCase))
            {
                group = "主要";
            }
            // Built-in developer/game switches stay accessible under 其它已识别 so live playable numbers always lead the Quick Panel.
            if (isTentativeBuiltinSwitch)
                group = "其它已识别";
            if (liveMoveCtrlSpeed)
            {
                group = "核心状态";
            }
            bool isImplausibleOrSentinelValue = field.Type != "Bool"
                && double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedPlaus)
                && (!double.IsFinite(parsedPlaus)
                    || parsedPlaus < 0d
                    || parsedPlaus == int.MaxValue
                    || Math.Abs(parsedPlaus) >= 1e15d
                    || (parsedPlaus >= 1_500_000_000d && parsedPlaus <= 2_100_000_000d
                        && !EngineFieldNames.IsMoney(item.FieldToken)
                        && !item.FieldToken.Contains("score", StringComparison.Ordinal)));
            bool isCurrencyContainerLive = !demotedScope && !blockedByMissingEvidence && !isZeroNumericValue && !isImplausibleOrSentinelValue && field.Type != "Bool"
                && TrainerCatalog.CanApply(snapshot, field)
                && TrainerCatalog.IsCurrencyOrMaterialContainerOwner(item.OwnerToken)
                && !item.FieldToken.Contains("max", StringComparison.Ordinal)
                && !item.FieldToken.Contains("limit", StringComparison.Ordinal)
                && !item.FieldToken.Contains("rate", StringComparison.Ordinal)
                && !item.FieldToken.Contains("mult", StringComparison.Ordinal)
                && !item.FieldToken.Contains("bonus", StringComparison.Ordinal)
                && !item.FieldToken.Contains("cost", StringComparison.Ordinal)
                && !item.FieldToken.Contains("price", StringComparison.Ordinal);
            bool isFractionalStatIncrement = field.Type != "Bool"
                && double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFrac)
                && double.IsFinite(parsedFrac) && Math.Abs(parsedFrac) > 0d && Math.Abs(parsedFrac) < 0.05d;
            bool isLiveAmmoOrClip = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && item.FieldToken is ("clip" or "ammo" or "ammunition" or "ammocount" or "currentammo"
                    or "magazine" or "mag" or "bullets" or "rounds" or "roundsleft");
            bool isLiveMetaUtilityStock = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && item.FieldToken is ("reroll" or "rerolls" or "rerollcount" or "banish" or "banishes" or "banishcount"
                    or "seal" or "seals" or "skillpoint" or "skillpoints" or "upgradepoint" or "upgradepoints"
                    or "talentpoint" or "talentpoints" or "statpoint" or "statpoints" or "herocoin" or "herocoins"
                    or "evopoints" or "evolutionpoints" or "dnapoints" or "dna" or "mutationpoints" or "genepoints"
                    or "freerefreshcount" or "freerefreshshopcount" or "freeremovecount");
            bool isLiveManagementResource = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && (EngineFieldNames.IsCoreManagementResource(item.FieldToken)
                    || (item.FieldToken is "level" or "rank" or "tier"
                        && (item.OwnerToken.Contains("honor", StringComparison.Ordinal)
                            || item.OwnerToken.Contains("honour", StringComparison.Ordinal)
                            || item.OwnerToken.Contains("reputation", StringComparison.Ordinal)
                            || item.OwnerToken.Contains("prestige", StringComparison.Ordinal)
                            || item.OwnerToken.Contains("renown", StringComparison.Ordinal)
                            || item.OwnerToken.Contains("fame", StringComparison.Ordinal))));
            bool isUiPathMirror = fullPathLower.StartsWith("mono.ui", StringComparison.Ordinal)
                || fullPathLower.StartsWith("il2cpp.ui", StringComparison.Ordinal)
                || fullPathLower.Contains(".uiplayer", StringComparison.Ordinal)
                || fullPathLower.Contains(".uihud", StringComparison.Ordinal);
            bool isStatusOrHudMirrorOwner = isUiPathMirror
                || item.OwnerToken.EndsWith("status", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("hud", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("display", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("view", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("panel", StringComparison.Ordinal);
            bool isRegenOwnerScope = fullPathLower.Contains(".regen.", StringComparison.Ordinal)
                || fullPathLower.Contains(".regeneration.", StringComparison.Ordinal)
                || fullPathLower.Contains(".recovery.", StringComparison.Ordinal)
                || fullPathLower.Contains(".heal.", StringComparison.Ordinal)
                || fullPathLower.Contains(".healing.", StringComparison.Ordinal);
            bool isLiveCurrentHealth = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && !isRegenOwnerScope && !isEnemyScope
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && (EngineFieldNames.IsCurrentHealth(item.FieldToken)
                    || isPathCurrentHealth
                    || item.FieldToken is ("lives" or "currentlives" or "remaininglives" or "playerlives"));
            bool isLiveCurrentMana = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && EngineFieldNames.IsCurrentMana(item.FieldToken);
            bool isLiveCurrentStaminaOrSpirit = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && (item.FieldToken is ("currendurance" or "curendurance" or "currentendurance"
                    or "currstamina" or "curstamina" or "currentstamina" or "stamina"
                    or "reiki" or "currentreiki" or "curreiki" or "currreiki"
                    or "suitenergy" or "currenergy" or "currentenergy" or "curenergy"
                    or "fuel" or "currentfuel" or "curfuel"
                    or "carbattery" or "batterycharge" or "currentbattery"
                    or "oxygen" or "currentoxygen" or "airinlungs"
                    or "stress" or "currentstress" or "mstress"
                    or "sanity" or "currentsanity"
                    or "radiation" or "currentradiation"
                    or "toxicity" or "poison" or "durability" or "storagespace" or "basemass"
                    or "torchlight" or "timeofday" or "gametimeinterval" or "daytime")
                    || TrainerCatalog.IsFreezeTimeCandidate(field)
                    || TrainerCatalog.IsZeroClampPreferred(field));
            bool isLocalizedDerivedModifier = !demotedScope && TrainerCatalog.IsDerivedModifierLabel(field);
            bool isLiveLocalizedCoreResource = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isImplausibleOrSentinelValue
                && !isEnemyScope && !isLocalizedDerivedModifier
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && TrainerCatalog.IsPrimaryLocalizedCoreResource(field)
                && (!isZeroNumericValue || field.Label.EndsWith("数量", StringComparison.Ordinal)
                    || field.Label.Contains("剩余可使用", StringComparison.Ordinal)
                    || field.Label.EndsWith("补给上限", StringComparison.Ordinal)
                    || field.Label.EndsWith("人口上限", StringComparison.Ordinal)
                    || field.Label.EndsWith("提供补给", StringComparison.Ordinal));
            bool isLiveOwnerSiblingCurrencyNum = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && item.OwnerToken.Length > 0 && positiveMoneyOwners.Contains(item.OwnerToken)
                && item.FieldToken.EndsWith("num", StringComparison.Ordinal) && item.FieldToken.Length >= 5
                && !item.FieldToken.StartsWith("max", StringComparison.Ordinal)
                && !item.FieldToken.StartsWith("total", StringComparison.Ordinal)
                && !item.FieldToken.Contains("cost", StringComparison.Ordinal)
                && !item.FieldToken.Contains("price", StringComparison.Ordinal)
                && !item.FieldToken.Contains("limit", StringComparison.Ordinal)
                && !item.FieldToken.Contains("index", StringComparison.Ordinal)
                && !item.FieldToken.Contains("slot", StringComparison.Ordinal)
                && !item.FieldToken.Contains("page", StringComparison.Ordinal)
                && !item.FieldToken.Contains("time", StringComparison.Ordinal)
                && !item.FieldToken.Contains("level", StringComparison.Ordinal);
            bool isLiveSecondaryResource = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && (item.FieldToken is ("crystal" or "crystals" or "crystalcount" or "crystalnum" or "magiccrystal" or "magiccrystalcount"
                    or "key" or "keys" or "keycount" or "ancientblood" or "ancientbloodcount"
                    or "chaoscore" or "chaoscorecount" or "soulstone" or "soulstones" or "soulstoneamount" or "soulstonenum"
                    or "mithril" or "mithrilamount" or "essence" or "essenceamount"
                    or "gems" or "gemamount" or "gemstones" or "gemnum" or "gemsnum" or "gemcount"
                    or "heartstone" or "heartstonenum" or "featsnum")
                    || isLiveOwnerSiblingCurrencyNum);
            bool isLivePositiveCurrency = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isZeroNumericValue && !isImplausibleOrSentinelValue
                && field.Type != "Bool" && !isFractionalStatIncrement && TrainerCatalog.CanApply(snapshot, field)
                && (EngineFieldNames.IsMoney(item.FieldToken) || isPathCurrency);
            bool isCoreAnchorVitalOrCurrency = !demotedScope && !blockedByMissingEvidence && !isStaticDataTemplate && !isImplausibleOrSentinelValue && field.Type != "Bool"
                && !isFractionalStatIncrement && !isLocalizedDerivedModifier && TrainerCatalog.CanApply(snapshot, field)
                && (isLiveCurrentMoneyAllowZero
                    || isLiveCurrentHealth
                    || isLiveCurrentMana
                    || isLiveCurrentStaminaOrSpirit
                    || isLiveLocalizedCoreResource
                    || isLiveSecondaryResource
                    || isLivePositiveCurrency
                    || (!isZeroNumericValue && (isLiveAmmoOrClip
                        || isLiveMetaUtilityStock
                        || isLiveManagementResource
                        || isCurrencyContainerLive)));
            bool isLiveDotsEntityPath = !isUiPathMirror && (fullPathLower.Contains("_dots", StringComparison.Ordinal)
                || fullPathLower.Contains("playerett", StringComparison.Ordinal)
                || fullPathLower.Contains("playerentity", StringComparison.Ordinal));
            int coreAnchorBoost = isStaticDataTemplate ? -36
                : isLocalizedDerivedModifier ? -22
                : isLiveCurrentHealth ? 64
                    + (fullPathLower.Contains("player", StringComparison.Ordinal) || fullPathLower.Contains("hero", StringComparison.Ordinal) ? 10 : 0)
                    + (isLiveDotsEntityPath ? 22 : 0)
                    - (isUiPathMirror ? 28 : isStatusOrHudMirrorOwner ? 14 : 0)
                : isLivePositiveCurrency ? 56 - (isUiPathMirror ? 20 : isStatusOrHudMirrorOwner ? 10 : 0)
                : isLiveCurrentMana ? 58 + (isLiveDotsEntityPath ? 14 : 0) - (isUiPathMirror ? 24 : isStatusOrHudMirrorOwner ? 10 : 0)
                : isLiveLocalizedCoreResource ? 56 + (field.Label.EndsWith("数量", StringComparison.Ordinal) || field.Label.Contains("剩余可使用", StringComparison.Ordinal) ? 8 : 0)
                : isLiveCurrentStaminaOrSpirit ? 52 - (isUiPathMirror ? 22 : isStatusOrHudMirrorOwner ? 10 : 0)
                : isCoreAnchorVitalOrCurrency ? 42 - (isUiPathMirror ? 20 : isStatusOrHudMirrorOwner ? 10 : 0)
                : 0;
            bool isExplicitLocalPlayerPath = fullPathLower.Contains("localplayer", StringComparison.Ordinal)
                || fullPathLower.Contains("damagelocal", StringComparison.Ordinal)
                || fullPathLower.Contains("inventorylocal", StringComparison.Ordinal)
                || fullPathLower.Contains("wieldeditem", StringComparison.Ordinal)
                || fullPathLower.Contains("equippedweapon", StringComparison.Ordinal)
                || fullPathLower.Contains("activeweapon", StringComparison.Ordinal);
            bool isNonLocalOrTransitionPath = fullPathLower.Contains("nextitem", StringComparison.Ordinal)
                || fullPathLower.Contains("nextweapon", StringComparison.Ordinal)
                || fullPathLower.Contains("previtem", StringComparison.Ordinal)
                || fullPathLower.Contains("lastitem", StringComparison.Ordinal)
                || fullPathLower.Contains("playerbot", StringComparison.Ordinal)
                || fullPathLower.Contains("remoteplayer", StringComparison.Ordinal);
            if (!isStaticDataTemplate && isExplicitLocalPlayerPath && !isNonLocalOrTransitionPath)
                coreAnchorBoost += 26;
            else if (isNonLocalOrTransitionPath)
                coreAnchorBoost -= 20;
            if (isStaticDataTemplate || isEnemyScope)
            {
                group = "次要";
            }
            else if (isLocalizedDerivedModifier && group == "核心状态")
            {
                group = "主要";
            }
            else if ((isLiveCurrentHealth || isLiveCurrentMana || isLiveCurrentStaminaOrSpirit || isLiveLocalizedCoreResource || isLiveSecondaryResource
                || isCurrencyContainerLive || isLiveAmmoOrClip || isLiveMetaUtilityStock || isLiveManagementResource || isLiveCurrentMoneyAllowZero) && !isTentativeBuiltinSwitch)
            {
                group = "核心状态";
            }
            // Fractional <0.05 stat increments (e.g. 0.01 crit / 0.02 attack speed per-node bonus) stay in 主要 so live HP & currencies stably lead 核心状态.
            if (isFractionalStatIncrement && group == "核心状态" && !isCoreAnchorVitalOrCurrency)
            {
                group = "主要";
            }
            int judgeDelta = 0;
            if (judgeEntry != null)
            {
                bool allowJudgePromote = judgeEntry.Verdict == PanelJudgeVerdict.LiveCore
                    && !demotedScope && !isZeroNumericValue && !isTentativeBuiltinSwitch && !isFractionalStatIncrement
                    && !item.FieldToken.Contains("crit", StringComparison.Ordinal)
                    && !item.FieldToken.Contains("attackspeed", StringComparison.Ordinal)
                    && !item.FieldToken.Contains("damage", StringComparison.Ordinal)
                    && !item.FieldToken.Contains("armor", StringComparison.Ordinal)
                    && !item.FieldToken.Contains("potency", StringComparison.Ordinal);
                judgeDelta = (isInitialSeedConfig || isFractionalStatIncrement) && judgeEntry.Verdict is PanelJudgeVerdict.LiveCore or PanelJudgeVerdict.LivePrimary
                    ? 0
                    : isCoreAnchorVitalOrCurrency && judgeEntry.Verdict is PanelJudgeVerdict.InitialConfig or PanelJudgeVerdict.InactiveZero or PanelJudgeVerdict.ShadowOrUi
                        ? 0
                        : LocalPanelJudgeAdvisor.ScoreDeltaForVerdict(judgeEntry.Verdict);
                if (allowJudgePromote)
                    group = "核心状态";
                else if (!isCoreAnchorVitalOrCurrency && judgeEntry.Verdict is PanelJudgeVerdict.InitialConfig or PanelJudgeVerdict.ShadowOrUi && group is "核心状态" or "主要")
                    group = "次要";
                else if (!isCoreAnchorVitalOrCurrency && judgeEntry.Verdict == PanelJudgeVerdict.InactiveZero && group == "核心状态")
                    group = "主要";
            }
            static AttributeActionPolicy ToCorePolicy(AdvisedActionPolicy policy) => policy switch
            {
                AdvisedActionPolicy.ApplyAndLock => AttributeActionPolicy.ApplyAndLock,
                AdvisedActionPolicy.LockOnly => AttributeActionPolicy.LockOnly,
                AdvisedActionPolicy.ApplyOnly => AttributeActionPolicy.ApplyOnly,
                _ => AttributeActionPolicy.ReadOnly
            };
            AttributeActionPolicy? suggestedPolicy = strategyAdvice?.PolicyHint is { } sHint ? ToCorePolicy(sHint)
                : localAdvice?.RecommendedPolicy is { } lHint ? ToCorePolicy(lHint) : null;
            string? policyNote = null;
            if (feedback is { Verdict: EffectivenessVerdict.Ineffective, DistinctOtherGames: 0 })
            {
                suggestedPolicy ??= AttributeActionPolicy.LockOnly;
                policyNote = "同游戏曾实测回弹或无效 · 建议使用锁定";
            }
            else if (strategyAdvice != null)
            {
                policyNote = string.IsNullOrEmpty(strategyAdvice.NoteZh)
                    ? strategyAdvice.PolicyLabel
                    : $"{strategyAdvice.PolicyLabel} · {strategyAdvice.NoteZh}";
            }
            else if (judgeEntry != null)
            {
                string aiTag = ActiveAiShortName();
                string vTag = LocalPanelJudgeAdvisor.ShortVerdictTag(judgeEntry.Verdict);
                policyNote = string.IsNullOrEmpty(judgeEntry.ReasonZh) ? $"{aiTag}裁判：{vTag}" : $"{aiTag}裁判：{vTag} · {judgeEntry.ReasonZh}";
            }
            else if (localAdvice is { RecommendedPolicy: { } advisedPolicy })
            {
                string aiTag = ActiveAiShortName();
                string pLabel = advisedPolicy switch
                {
                    AdvisedActionPolicy.ApplyAndLock => $"{aiTag}建议：应用+锁定",
                    AdvisedActionPolicy.LockOnly => $"{aiTag}建议：仅锁定",
                    AdvisedActionPolicy.ApplyOnly => $"{aiTag}建议：仅应用",
                    AdvisedActionPolicy.ReadOnly => $"{aiTag}建议：仅读数",
                    _ => ""
                };
                policyNote = string.IsNullOrEmpty(localAdvice.Reason) ? pLabel : $"{pLabel} · {localAdvice.Reason}";
            }
            StructuralExperienceBoost? localExp = item.OwnerToken.Length > 0 && item.FieldToken.Length > 0
                && localExpBoosts.TryGetValue($"{item.OwnerToken}.{item.FieldToken}", out var expHit)
                ? expHit : null;
            if (localExp?.PreferredLabel is { Length: > 0 } expLabel && IsUntranslated(label))
                label = TrainerFieldLabel(item, expLabel);
            int localExpDelta = localExp?.ScoreDelta ?? 0;
            if (localExp is { SameGameMatch: true, ScoreDelta: > 0 } && !demotedScope && !isStaticDataTemplate
                && !isZeroNumericValue && !isTentativeBuiltinSwitch && group is null or "次要")
                group = "主要";
            if (localExp is { AntiSnapbackMethod: "lock" or "snapback_observed" } && suggestedPolicy == null)
            {
                suggestedPolicy = AttributeActionPolicy.LockOnly;
                policyNote ??= localExp.AntiSnapbackMethod == "lock"
                    ? "本机已验：曾通过锁定生效 · 建议锁定"
                    : "本机已验：曾记录回弹 · 建议锁定";
            }
            string? officialTitle = names?.ResolveAttribute(field);
            // Resolve untranslated ASCII skill/entity prefixes in compound labels (e.g. "推测：Beastcrafting · 等级" -> "推测：猎物加工 · 等级") via official game localization.
            if (officialTitle == null && names is { Count: > 0 } && label.Contains(" · ", StringComparison.Ordinal))
            {
                bool hadGuess = label.StartsWith("推测：", StringComparison.Ordinal);
                string body = hadGuess ? label["推测：".Length..] : label;
                int dotIdx = body.IndexOf(" · ", StringComparison.Ordinal);
                if (dotIdx >= 3)
                {
                    string head = body[..dotIdx].Trim();
                    if (head.Length <= 40 && head.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or ' ') && head.Any(char.IsAsciiLetter)
                        && names.Resolve(head) is { Length: > 0 } officialHead
                        && !string.Equals(officialHead, head, StringComparison.OrdinalIgnoreCase))
                    {
                        label = (hadGuess ? "推测：" : "") + officialHead + body[dotIdx..];
                    }
                }
            }
            bool hasStrongL0 = !demotedScope && !missingResourceEvidence && trustedSemantics != null;
            bool consultLocalAdvisor = !isEngineTimeScale && LocalRankingFusion.ShouldConsultLocalAdvisor(hasStrongL0, confidence, strategyAdvice != null);
            int gatedLocalDelta = LocalRankingFusion.ComputeGatedRankDelta(hasStrongL0, confidence, localAdvice);
            int clampedOwnerDelta = Math.Clamp(ownerCohesionDelta, -28, 18);
            int seedPenalty = isInitialSeedConfig ? -26 : 0;
            result.TryAdd(field.Name, new(rank.Score + gatedLocalDelta + judgeDelta + clampedOwnerDelta + seedPenalty + coreAnchorBoost + localExpDelta, label, changed, feedback?.Verdict ?? EffectivenessVerdict.None,
                rank.Explain() + (resource == null ? "" : resource.Value.IsCapacity
                    ? " · 字段名与已绑定读数提示资源上限" : " · 字段名与已绑定读数提示即时资源")
                + (isInitialSeedConfig ? " · 疑似初始配置字段降权（-26）" : "")
                + (coreAnchorBoost > 0 ? $" · 核心血量/货币稳态锚点（+{coreAnchorBoost}）" : "")
                + (localExpDelta != 0 ? $" · 本机自进化经验（{localExpDelta:+0;-0}）" : "")
                + (string.IsNullOrEmpty(packNote) ? "" : $" · {packNote}")
                + (clampedOwnerDelta > 0 ? $" · 同源体系/活体读数加权（{clampedOwnerDelta:+0}）"
                    : clampedOwnerDelta < 0 ? $" · 非玩家对象/异常读数降权（{clampedOwnerDelta:0}）" : "")
                + (gatedLocalDelta != 0 ? $" · 本机AI门控补位（{gatedLocalDelta:+0;-0}）" : "")
                + (judgeDelta != 0 ? $" · 本机AI整页裁判（{judgeDelta:+0;-0}）" : "")
                + (feedback is { ScoreAdjustment: not 0 } note ? $"（本机反馈 {note.ScoreAdjustment:+0;-0}）" : ""),
                group, suggestedPolicy, policyNote,
                string.IsNullOrEmpty(strategyAdvice?.SuggestedTargetHint) ? null : strategyAdvice.SuggestedTargetHint,
                boundCurrent || isCoreAnchorVitalOrCurrency, !consultLocalAdvisor, officialTitle, officialTitle == null ? null : PanelLanguage.Current.Code,
                localModelTranslated));
        }
        DeduplicateSameValueCoreMirrors(fields, result);
        DisambiguateDuplicateRankLabels(result);
        string genreLabel = AttributeRankingEngine.GenreLabel(genre);
        if (genre != TrainerSubGenre.General) genreLabel = genrePrefix + genreLabel;
        return new(genreLabel, result);
    }

    /// <summary>
    /// Universal cross-game mirror deduplication: when 2+ <c>核心状态</c> fields represent the exact same
    /// canonical vital/resource concept AND carry the exact same live numeric value (e.g. a gameplay data
    /// container and a HUD/status mirror both reporting <c>hp=120</c> or <c>coin=84</c>), keep the highest-ranked
    /// authoritative entry in <c>核心状态</c> and demote duplicate mirror(s) to <c>主要</c> (still visible and editable).
    /// </summary>
    static void DeduplicateSameValueCoreMirrors(IReadOnlyList<RankingField> fields, Dictionary<string, TrainerRankDetails> result)
    {
        if (result.Count < 2) return;
        var buckets = new Dictionary<(string Concept, long ScaledValue), List<(string Key, int Score, bool IsMirrorOwner)>>();
        foreach (var item in fields)
        {
            if (item.Field.Type == "Bool") continue;
            if (!result.TryGetValue(item.Field.Name, out var details) || details.SuggestedGroup != "核心状态")
                continue;
            if (!double.TryParse(item.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
                || !double.IsFinite(val))
                continue;
            string concept = CanonicalCoreMirrorConcept(item.FieldToken);
            if (concept.Length == 0) continue;
            long scaled = (long)Math.Round(val * 1000.0, MidpointRounding.AwayFromZero);
            var key = (concept, scaled);
            if (!buckets.TryGetValue(key, out var list))
                buckets[key] = list = new List<(string, int, bool)>(2);
            bool isMirror = item.OwnerToken.EndsWith("status", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("hud", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("display", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("view", StringComparison.Ordinal)
                || item.OwnerToken.EndsWith("panel", StringComparison.Ordinal);
            list.Add((item.Field.Name, details.Score, isMirror));
        }
        foreach (var list in buckets.Values)
        {
            if (list.Count < 2) continue;
            list.Sort(static (a, b) =>
            {
                int sc = b.Score.CompareTo(a.Score);
                if (sc != 0) return sc;
                int mc = a.IsMirrorOwner.CompareTo(b.IsMirrorOwner);
                if (mc != 0) return mc;
                return string.CompareOrdinal(a.Key, b.Key);
            });
            for (int i = 1; i < list.Count; i++)
            {
                string dupKey = list[i].Key;
                if (result.TryGetValue(dupKey, out var dup))
                {
                    result[dupKey] = dup with
                    {
                        SuggestedGroup = "主要",
                        Explanation = dup.Explanation + " · 同概念同值镜像退入主要"
                    };
                }
            }
        }
    }

    static string CanonicalCoreMirrorConcept(string token)
    {
        if (string.IsNullOrEmpty(token)) return "";
        if (EngineFieldNames.IsCurrentHealth(token)) return "vital:hp";
        if (EngineFieldNames.IsMaximumHealth(token)) return "vital:maxhp";
        if (EngineFieldNames.IsCurrentMana(token)) return "vital:mp";
        if (token is "maxmana" or "manamax" or "maxmp" or "mpmax" or "maximummana" or "maximummp") return "vital:maxmp";
        if (token is "coin" or "coins" or "coincount" or "coinscount" or "coinamount" or "coinsamount"
            or "gold" or "goldcount" or "goldamount" or "money" or "moneycount" or "moneyamount"
            or "currency" or "currencycount" or "currencyamount")
            return "res:coin";
        if (token is "crystal" or "crystals" or "crystalcount" or "magiccrystal" or "magiccrystalcount")
            return "res:crystal";
        if (token is "key" or "keys" or "keycount") return "res:key";
        if (token is "ancientblood" or "ancientbloodcount") return "res:ancientblood";
        if (token is "chaoscore" or "chaoscorecount") return "res:chaoscore";
        string stem = token;
        foreach (string suffix in new[] { "count", "amount", "num", "value" })
        {
            if (stem.Length > suffix.Length + 2 && stem.EndsWith(suffix, StringComparison.Ordinal))
            {
                stem = stem[..^suffix.Length];
                break;
            }
        }
        return "tok:" + stem;
    }

    /// <summary>
    /// Ensures 2+ distinct fields that translate to the exact same label retain a concise, readable Chinese
    /// distinguishing tag so translations never erase identity across sibling rows AND never leak raw code
    /// identifiers (e.g. <c>unitCfg</c>, <c>Wands</c>, <c>selectedWorldData</c>) onto primary Quick Panel labels.
    /// </summary>
    internal static void DisambiguateDuplicateRankLabels(Dictionary<string, TrainerRankDetails> result)
    {
        if (result.Count < 2) return;
        foreach (var grp in result.GroupBy(static kv => kv.Value.Label, StringComparer.Ordinal).Where(static g => g.Count() >= 2).ToArray())
        {
            string sharedLabel = grp.Key;
            if (string.IsNullOrWhiteSpace(sharedLabel) || sharedLabel.Contains(" · ", StringComparison.Ordinal))
                continue;
            var entries = grp
                .OrderByDescending(static kv => kv.Value.SuggestedGroup == "核心状态" ? 1 : 0)
                .ThenByDescending(static kv => kv.Value.Score)
                .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                .ToArray();
            // Flat Godot #id/@id identity-suffix entries have no owner/component path;
            // keep their clean shared semantic title so Quick Panel folds duplicates while search exposes each instance.
            if (entries.All(static kv => !kv.Key.Contains('.', StringComparison.Ordinal)
                && !string.Equals(StripFlatIdentitySuffix(kv.Key), kv.Key, StringComparison.Ordinal)))
                continue;
            var leafByKey = entries.ToDictionary(static kv => kv.Key, static kv => ExtractLeafSegment(kv.Key), StringComparer.Ordinal);
            var distinctLeaves = leafByKey.Values.Where(static s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string commonSuffix = distinctLeaves.Length >= 2 ? FindCommonIdentifierSuffix(distinctLeaves) : "";
            bool sameConceptGroup = entries
                .Select(kv => CanonicalCoreMirrorConcept(EngineFieldNames.GameplayToken(leafByKey[kv.Key])))
                .Distinct(StringComparer.Ordinal)
                .Count() <= 1;

            string sharedCore = sharedLabel.StartsWith("推测：", StringComparison.Ordinal) ? sharedLabel[3..] : sharedLabel;
            var rawTags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in entries)
            {
                string leaf = leafByKey[kv.Key];
                string tag = "";
                if (!sameConceptGroup && distinctLeaves.Length >= 2 && leaf.Length > 0)
                {
                    tag = commonSuffix.Length >= 4 && leaf.Length > commonSuffix.Length + 1
                        ? leaf[..^commonSuffix.Length].TrimEnd('_', '-')
                        : leaf;
                }
                else
                {
                    tag = ExtractOwnerSegment(kv.Key);
                }
                tag = NormalizeChineseDisambiguationTag(tag, sharedCore);
                if (tag.Length == 0)
                {
                    string ownerSeg = ExtractOwnerSegment(kv.Key);
                    tag = NormalizeChineseDisambiguationTag(ownerSeg, sharedCore);
                }
                if (tag.Length > 18) tag = tag[..18];
                rawTags[kv.Key] = tag;
            }

            var usedLabels = new HashSet<string>(StringComparer.Ordinal);
            int backupSeq = 0;
            for (int idx = 0; idx < entries.Length; idx++)
            {
                var kv = entries[idx];
                // For same-concept mirrors (e.g. live DOTS currentHP vs BattleData/HUD copies, or coin vs coinCount),
                // keep the #1 highest-ranked primary entry completely clean with zero code/owner suffix!
                if (idx == 0 && sameConceptGroup)
                {
                    usedLabels.Add(sharedLabel);
                    continue;
                }
                backupSeq++;
                string tag = rawTags[kv.Key];
                if (tag.Length == 0 || !usedLabels.Add($"{sharedLabel} · {tag}"))
                {
                    string extra = ExtractDistinctPathTag(kv.Key, entries.Select(static e => e.Key));
                    string extraZh = NormalizeChineseDisambiguationTag(extra, sharedCore);
                    if (extraZh.Length > 18) extraZh = extraZh[..18];
                    if (extraZh.Length > 0 && usedLabels.Add($"{sharedLabel} · {extraZh}"))
                    {
                        tag = extraZh;
                    }
                    else
                    {
                        string fallback = tag.Length > 0 ? $"{tag} {backupSeq + 1}" : $"备用 {backupSeq}";
                        while (!usedLabels.Add($"{sharedLabel} · {fallback}"))
                        {
                            backupSeq++;
                            fallback = $"备用 {backupSeq}";
                        }
                        tag = fallback;
                    }
                }
                result[kv.Key] = kv.Value with { Label = $"{sharedLabel} · {tag}" };
            }
        }
    }

    static string StripFlatIdentitySuffix(string key)
    {
        int sep = key.LastIndexOfAny(['#', '@']);
        if (sep > 0 && sep + 1 < key.Length)
        {
            bool allDigits = true;
            for (int i = sep + 1; i < key.Length; i++)
                if (!char.IsAsciiDigit(key[i])) { allDigits = false; break; }
            if (allDigits) return key[..sep];
        }
        return key;
    }

    static string NormalizeChineseDisambiguationTag(string rawTag, string sharedCore)
    {
        if (string.IsNullOrWhiteSpace(rawTag)) return "";
        string cleaned = rawTag.Trim();
        // Preserve trailing slot numbers like Wands_2 -> 法杖 2
        string slotSuffix = "";
        int us = cleaned.LastIndexOf('_');
        if (us > 0 && us + 1 < cleaned.Length && cleaned[(us + 1)..].All(char.IsAsciiDigit))
        {
            slotSuffix = " " + cleaned[(us + 1)..];
            cleaned = cleaned[..us];
        }
        string translated = TrainerCatalog.TranslateReadableToken(cleaned) ?? "";
        if (translated.Length == 0) return "";
        // Reject any residual untranslated camelCase/ASCII code identifier (never leak code names into Quick Panel!)
        bool hasCjk = translated.Any(static c => c >= 0x4E00 && c <= 0x9FFF);
        bool hasAsciiLetters = translated.Any(char.IsAsciiLetter);
        if (!hasCjk || hasAsciiLetters) return "";
        string candidate = translated + slotSuffix;
        if (string.Equals(candidate, sharedCore, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate, sharedCore + "数量", StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate, sharedCore + "值", StringComparison.OrdinalIgnoreCase))
            return "";
        return candidate;
    }

    static string ExtractDistinctPathTag(string key, IEnumerable<string> peerKeys)
    {
        var segs = key.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 3) return "";
        var peers = peerKeys.Where(k => !string.Equals(k, key, StringComparison.Ordinal))
            .Select(static k => k.Split('.', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        for (int i = segs.Length - 2; i >= 1; i--)
        {
            string candidate = EngineFieldNames.StripMemberPrefixes(segs[i]).Trim();
            if (candidate.Length == 0 || candidate.Equals("Instance", StringComparison.OrdinalIgnoreCase)) continue;
            if (peers.Any(p => p.Length <= i || !string.Equals(p[i], segs[i], StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
        return "";
    }

    static string ExtractLeafSegment(string fullFieldName)
    {
        int dot = fullFieldName.LastIndexOf('.');
        string leaf = dot >= 0 && dot + 1 < fullFieldName.Length ? fullFieldName[(dot + 1)..] : fullFieldName;
        return EngineFieldNames.StripMemberPrefixes(leaf).Trim();
    }

    static string ExtractOwnerSegment(string fullFieldName)
    {
        int dot = fullFieldName.LastIndexOf('.');
        if (dot <= 0) return "";
        string prefix = fullFieldName[..dot];
        int prevDot = prefix.LastIndexOf('.');
        return (prevDot >= 0 && prevDot + 1 < prefix.Length ? prefix[(prevDot + 1)..] : prefix).Trim();
    }

    static string FindCommonIdentifierSuffix(string[] names)
    {
        if (names.Length < 2) return "";
        string first = names[0];
        int maxLen = names.Min(static s => s.Length);
        int matched = 0;
        for (int i = 1; i <= maxLen; i++)
        {
            char c = char.ToLowerInvariant(first[^i]);
            if (names.All(s => char.ToLowerInvariant(s[^i]) == c))
                matched = i;
            else
                break;
        }
        return matched >= 4 ? first[^matched..] : "";
    }

    sealed record DictionaryScopeCoherence(
        HashSet<string> DemotedTemplates,
        Dictionary<string, int> CoherenceBoostByField);

    /// <summary>
    /// Cross-game generic coherence filter for centralized blackboard/dictionary objects (e.g. Data.gd values["<scope>.<stat>"]).
    /// Demotes dummy/debug templates and prevents 5+ sibling archetype definitions (e.g. 25 monster *.health rows)
    /// from flooding 核心状态 ahead of the coherent player/friendly scope that co-owns vitals and inventory resources.
    /// </summary>
    static DictionaryScopeCoherence AnalyzeDictionaryScopeCoherence(IReadOnlyList<RankingField> fields)
    {
        var demoted = new HashSet<string>(StringComparer.Ordinal);
        var boosts = new Dictionary<string, int>(StringComparer.Ordinal);

        var scopedItems = new List<(RankingField Item, string Root, string Leaf)>();
        var rootsPerLeaf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var rootHasCurrentHealth = new HashSet<string>(StringComparer.Ordinal);
        var rootHasMaxHealth = new HashSet<string>(StringComparer.Ordinal);
        var rootHasInventoryOrMoney = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in fields)
        {
            if (EngineFieldNames.DictionaryKey(item.Field.Name) is not { } dictKey) continue;
            var segs = dictKey.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segs.Length < 2) continue;

            string root = EngineFieldNames.Normalize(segs[0]);
            string leaf = EngineFieldNames.GameplayToken(segs[^1]);
            if (root.Length == 0 || leaf.Length == 0) continue;

            // Always demote explicit dummy/test/debug templates, enemy/monster modifier scopes
            // (e.g. team1.monstermodifiers.health), or extreme sentinel health values (e.g. 999999999).
            bool isDummyRoot = root is "dummy" or "test" or "debug" or "mock" or "sample" or "template" or "placeholder";
            bool hasModifierOrHostileMidScope = segs.Length >= 3 && segs[1..^1].Any(seg =>
            {
                string mid = EngineFieldNames.Normalize(seg);
                return mid.Contains("monster", StringComparison.Ordinal)
                    || mid.Contains("enemy", StringComparison.Ordinal)
                    || mid.Contains("enemies", StringComparison.Ordinal)
                    || mid.Contains("hostile", StringComparison.Ordinal)
                    || mid.Contains("modifier", StringComparison.Ordinal)
                    || mid.Contains("difficulty", StringComparison.Ordinal)
                    || mid.Contains("scaling", StringComparison.Ordinal)
                    || mid.Contains("multiplier", StringComparison.Ordinal);
            });
            bool isSentinelHealth = (EngineFieldNames.IsCurrentHealth(leaf) || EngineFieldNames.IsMaximumHealth(leaf))
                && double.TryParse(item.Field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hv)
                && hv >= 999_999_999d;
            if (isDummyRoot || hasModifierOrHostileMidScope || isSentinelHealth)
            {
                demoted.Add(item.Field.Name);
                continue;
            }

            scopedItems.Add((item, root, leaf));
            if (!rootsPerLeaf.TryGetValue(leaf, out var set))
                rootsPerLeaf[leaf] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(root);

            if (EngineFieldNames.IsCurrentHealth(leaf)) rootHasCurrentHealth.Add(root);
            if (EngineFieldNames.IsMaximumHealth(leaf)) rootHasMaxHealth.Add(root);
            if (EngineFieldNames.IsInventoryQuantity(item.Field.Name) || EngineFieldNames.IsMoney(leaf))
                rootHasInventoryOrMoney.Add(root);
        }

        if (scopedItems.Count == 0) return new(demoted, boosts);

        var rootCoherence = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string root in scopedItems.Select(x => x.Root).Distinct(StringComparer.Ordinal))
        {
            int score = 0;
            if (root is "team1" or "player" or "player1" or "p1" or "hero" or "local" or "party"
                or "ally" or "friendly" or "self" or "main" or "base" or "keeper" or "avatar" or "protagonist")
                score += 40;
            if (rootHasInventoryOrMoney.Contains(root)) score += 30;
            if (rootHasCurrentHealth.Contains(root) && rootHasMaxHealth.Contains(root)) score += 15;
            rootCoherence[root] = score;
        }

        // For any leaf flooded across >= 5 distinct entity prefixes on one object (e.g. 25 monster *.health rows),
        // keep only coherent primary scope(s) in 核心状态 and demote the rest to 次要.
        foreach (var (leaf, roots) in rootsPerLeaf)
        {
            if (roots.Count < 5) continue;
            int bestScore = roots.Max(r => rootCoherence.GetValueOrDefault(r));
            if (bestScore <= 0) continue;
            foreach (var (item, root, itemLeaf) in scopedItems)
            {
                if (itemLeaf != leaf) continue;
                int s = rootCoherence.GetValueOrDefault(root);
                if (s > 0 && s >= bestScore - 15)
                    boosts[item.Field.Name] = 20;
                else
                    demoted.Add(item.Field.Name);
            }
        }

        // Give live inventory resources under a coherent primary root prefix an additional ranking lift
        foreach (var (item, root, _) in scopedItems)
        {
            if (EngineFieldNames.IsInventoryQuantity(item.Field.Name)
                && !TrainerCatalog.IsTransientInventoryToken(item.FieldToken)
                && rootCoherence.GetValueOrDefault(root) > 0)
            {
                boosts[item.Field.Name] = Math.Max(boosts.GetValueOrDefault(item.Field.Name), 20);
            }
        }

        return new(demoted, boosts);
    }

    sealed record OwnerCohesionResult(Dictionary<string, int> ScoreDeltaByField);

    /// <summary>
    /// Cross-engine co-object cohesion and value-plausibility scorer for structured runtime fields
    /// (IL2CPP, Mono, Lua, Native RTTI, Unreal, GameMaker, .NET CLR).
    /// - Boosts writable sibling gameplay stats on an owner object already anchored by live player vitals/currency.
    /// - Demotes hostile/enemy/debug/template owners and sentinel/uninitialized/timestamp/non-finite readings.
    /// - Breaks ties between duplicate same-concept readings in favor of positive live values over uninitialized zeros.
    /// Never hides or blocks editing of any field.
    /// </summary>
    static OwnerCohesionResult AnalyzeOwnerCohesionAndPlausibility(
        EngineSnapshot snapshot,
        IReadOnlyList<RankingField> fields,
        HashSet<RankObservationKey> active)
    {
        var deltas = new Dictionary<string, int>(fields.Count, StringComparer.Ordinal);
        if (fields.Count == 0) return new(deltas);

        static string ExtractOwnerKey(EngineAttribute field)
        {
            if (EngineFieldNames.DictionaryKey(field.Name) != null) return "";
            string raw = field.Name;
            int lastDot = raw.LastIndexOf('.');
            if (lastDot <= 0) return "";
            string prefix = raw[..lastDot].ToLowerInvariant();
            // Strip leading engine prefix if there is only a single segment remaining
            return prefix;
        }

        static bool IsHostileOrDebugOwner(string ownerKey)
        {
            if (ownerKey.Length == 0) return false;
            if (ownerKey.Contains("player", StringComparison.Ordinal)
                || ownerKey.Contains("hero", StringComparison.Ordinal)
                || ownerKey.Contains("ally", StringComparison.Ordinal)
                || ownerKey.Contains("party", StringComparison.Ordinal)
                || ownerKey.Contains("self", StringComparison.Ordinal))
                return false;
            return ownerKey.Contains("enemy", StringComparison.Ordinal)
                || ownerKey.Contains("enemies", StringComparison.Ordinal)
                || ownerKey.Contains("monster", StringComparison.Ordinal)
                || ownerKey.Contains("hostile", StringComparison.Ordinal)
                || ownerKey.Contains("boss", StringComparison.Ordinal)
                || ownerKey.Contains("dummy", StringComparison.Ordinal)
                || ownerKey.Contains("dumy", StringComparison.Ordinal)
                || ownerKey.Contains("debug", StringComparison.Ordinal)
                || ownerKey.Contains("mock", StringComparison.Ordinal)
                || ownerKey.Contains("template", StringComparison.Ordinal)
                || ownerKey.Contains("placeholder", StringComparison.Ordinal);
        }

        static bool TryParseNumeric(EngineAttribute field, out double val)
        {
            val = 0;
            if (field.Type == "Bool") return false;
            return double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
        }

        static bool IsPlausiblePositive(double v) => double.IsFinite(v) && v > 0d && v < 1e9d;

        var ownerHasCoreVital = new HashSet<string>(StringComparer.Ordinal);
        var ownerHasCurrency = new HashSet<string>(StringComparer.Ordinal);
        var ownerHasLiveChange = new HashSet<string>(StringComparer.Ordinal);
        var ownerGameplayConcepts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tokenHasPlausiblePositive = new HashSet<string>(StringComparer.Ordinal);
        var tokenHasZero = new HashSet<string>(StringComparer.Ordinal);
        double maxPositiveCurrency = 0d;
        int positiveCurrencyCount = 0;

        foreach (var item in fields)
        {
            var field = item.Field;
            if (!TrainerCatalog.IsScalarField(field) || (!field.CanTrialWrite && !TrainerCatalog.CanApply(snapshot, field))) continue;
            bool isNoise = item.Topology?.IsNoise == true || field.RevertProne || field.ObservedSnapback
                || field.EditScope is "派生缓存" or "配置（高级）";

            if (TryParseNumeric(field, out double num) && !isNoise && (item.FieldToken.Length > 0 || item.ConceptId.Length > 0))
            {
                if (IsPlausiblePositive(num))
                {
                    if (item.FieldToken.Length > 0) tokenHasPlausiblePositive.Add(item.FieldToken);
                    if (item.ConceptId.Length > 0) tokenHasPlausiblePositive.Add("c:" + item.ConceptId);
                    if (item.ConceptId == "M-0064" || EngineFieldNames.IsMoney(item.FieldToken))
                    {
                        positiveCurrencyCount++;
                        if (num > maxPositiveCurrency) maxPositiveCurrency = num;
                    }
                }
                else if (num == 0d)
                {
                    if (item.FieldToken.Length > 0) tokenHasZero.Add(item.FieldToken);
                    if (item.ConceptId.Length > 0) tokenHasZero.Add("c:" + item.ConceptId);
                }
            }

            string owner = ExtractOwnerKey(field);
            if (owner.Length == 0 || isNoise || IsHostileOrDebugOwner(owner)) continue;

            bool livePositive = !TryParseNumeric(field, out double nv) || IsPlausiblePositive(nv);
            if ((EngineFieldNames.IsCurrentHealth(item.FieldToken) || item.Resource is { IsCapacity: false }) && livePositive)
                ownerHasCoreVital.Add(owner);
            if (EngineFieldNames.IsMoney(item.FieldToken) && livePositive)
                ownerHasCurrency.Add(owner);
            if (active.Contains(ObservationKey(field)))
                ownerHasLiveChange.Add(owner);
            if (item.ConceptId.Length > 0 || TrainerCatalog.IsRecognizedGameplayKey(item.FieldToken))
            {
                if (!ownerGameplayConcepts.TryGetValue(owner, out var set))
                    ownerGameplayConcepts[owner] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(item.ConceptId.Length > 0 ? item.ConceptId : item.FieldToken);
            }
        }

        foreach (var item in fields)
        {
            var field = item.Field;
            if (!TrainerCatalog.IsScalarField(field)) continue;

            int delta = 0;
            string owner = ExtractOwnerKey(field);
            bool writable = field.CanTrialWrite || TrainerCatalog.CanApply(snapshot, field);
            bool isNoise = item.Topology?.IsNoise == true || field.RevertProne || field.ObservedSnapback
                || field.EditScope is "派生缓存" or "配置（高级）";

            if (field.EditScope != "游戏开关" && IsHostileOrDebugOwner(owner))
            {
                delta -= 24;
            }
            else if (writable && !isNoise && owner.Length > 0)
            {
                bool dedicatedCurrencyOwner = ownerHasCurrency.Contains(owner)
                    && (owner.Contains("currency", StringComparison.Ordinal) || owner.Contains("wallet", StringComparison.Ordinal)
                        || owner.Contains("bank", StringComparison.Ordinal) || owner.Contains("profile", StringComparison.Ordinal));
                bool anchoredOwner = ownerHasCoreVital.Contains(owner)
                    || dedicatedCurrencyOwner
                    || (ownerHasCurrency.Contains(owner) && ownerGameplayConcepts.GetValueOrDefault(owner)?.Count >= 2);
                if (anchoredOwner)
                {
                    bool recognized = item.ConceptId.Length > 0 || TrainerCatalog.IsRecognizedGameplayKey(item.FieldToken);
                    int baseLift = recognized ? 10 : 8;
                    delta += ownerHasLiveChange.Contains(owner) ? baseLift + 4 : baseLift;
                }
                else if (IsLiveMovementControllerOwner(item.OwnerToken)
                    && item.FieldToken is ("speed" or "movespeed" or "movementspeed" or "runspeed" or "walkspeed" or "addspeed"))
                {
                    // Live C#/engine movement physics controller (e.g. PlayerControl.speed / CharacterMovement.speed)
                    // directly drives frame movement; prioritize above passive script stat caches.
                    delta += 16;
                }
            }

            if (TryParseNumeric(field, out double v))
            {
                if (!double.IsFinite(v) || v == int.MinValue || v == int.MaxValue || Math.Abs(v) >= 1e15d)
                {
                    delta -= 24;
                }
                else if (v is -1d or -999d or -9999d)
                {
                    delta -= 14;
                }
                else if (v >= 1_500_000_000d && v <= 2_100_000_000d
                    && !EngineFieldNames.IsMoney(item.FieldToken)
                    && !item.FieldToken.Contains("score", StringComparison.Ordinal))
                {
                    // Likely Unix epoch timestamp rather than a player vital/stat
                    delta -= 16;
                }
                else if (writable && !isNoise
                    && ((item.FieldToken.Length > 0
                            && tokenHasPlausiblePositive.Contains(item.FieldToken)
                            && tokenHasZero.Contains(item.FieldToken))
                        || (item.ConceptId.Length > 0
                            && tokenHasPlausiblePositive.Contains("c:" + item.ConceptId)
                            && tokenHasZero.Contains("c:" + item.ConceptId))))
                {
                    if (IsPlausiblePositive(v)) delta += 10;
                    else if (v == 0d) delta -= 8;
                }
                if (writable && !isNoise && positiveCurrencyCount >= 2 && maxPositiveCurrency > 0d
                    && (item.ConceptId == "M-0064" || EngineFieldNames.IsMoney(item.FieldToken))
                    && IsPlausiblePositive(v))
                {
                    if (v >= maxPositiveCurrency * 0.9d) delta += 8;
                    else if (v * 10d <= maxPositiveCurrency) delta -= 6;
                }
            }

            if (delta != 0)
                deltas[field.Name] = delta;
        }

        return new(deltas);
    }

    static bool IsUntranslated(string label) => label.EndsWith("· 待译", StringComparison.Ordinal);

    static TrainerTranslationField? TrainerTranslationMetadata(string engine, RankingField item, string genreKey = "", string packContext = "")
    {
        var field = item.Field;
        string source = field.SourceName.Length > 0 ? field.SourceName : field.Name;
        // Qualified names must reduce to identifiers before only the leaf is sent.
        // A dictionary key can be user data. Require separate vocabulary evidence.
        if (!TrainerCatalog.IsScalarField(field) || source.Length > 160
            || item.SemanticPath is not { } path || !path.Split('.').All(LocalTrainerTranslator.IsSymbol)
            || !LocalTrainerTranslator.IsSymbol(item.FieldToken)
            || item.DictionaryKey && item.Semantics == null && item.Symbol == null
                && !TrainerCatalog.IsRecognizedGameplayKey(item.RawToken))
            return null;
        string owner = field.Structure?.OwnerClassToken is { } name && LocalTrainerTranslator.IsSymbol(name)
            ? name : "unknown";
        string symbol = SnakeRankingToken(EngineFieldNames.StripMemberPrefixes(EngineFieldNames.SemanticKey(source)));
        if (!LocalTrainerTranslator.IsSymbol(symbol))
            symbol = item.FieldToken;
        return new(engine, owner, symbol, field.Type, genreKey, packContext);
    }

    internal static bool IsInitialSeedConfigToken(string? fieldToken)
    {
        if (string.IsNullOrWhiteSpace(fieldToken)) return false;
        string t = fieldToken.Trim().ToLowerInvariant();
        if (t.StartsWith("start", StringComparison.Ordinal) && t.Length > 7
            && !t.StartsWith("startgame", StringComparison.Ordinal))
        {
            string rest = t.StartsWith("starting", StringComparison.Ordinal) ? t[8..] : t[5..];
            if (rest is "money" or "gold" or "coins" or "coin" or "health" or "hp" or "maxhealth" or "maxhp"
                or "mana" or "mp" or "energy" or "ammo" or "life" or "lives" or "level" or "points" or "cash"
                or "currency" or "resources" or "resource" or "food" or "wood" or "stone" or "deck" or "percent")
                return true;
        }
        if (t.StartsWith("init", StringComparison.Ordinal) && t.Length > 6)
        {
            string rest = t[4..];
            if (rest is "money" or "bank" or "gold" or "coins" or "coin" or "cash" or "health" or "hp"
                or "maxhealth" or "maxhp" or "mana" or "mp" or "energy" or "ammo" or "life" or "lives"
                or "level" or "points" or "card" or "cards" or "deck" or "score" or "currency"
                or "resource" or "resources" or "food" or "wood" or "stone")
                return true;
        }
        if ((t.StartsWith("initial", StringComparison.Ordinal) && t.Length > 9)
            || (t.StartsWith("default", StringComparison.Ordinal) && t.Length > 9)
            || (t.StartsWith("standard", StringComparison.Ordinal) && t.Length > 10))
        {
            return true;
        }
        return false;
    }

    static string SnakeRankingToken(string value)
    {
        if (value.Length > 160) return "";
        return new string(value.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(64).ToArray()).Trim('_');
    }

    void ResetTrainerTranslations()
    {
        trainerTranslator?.Dispose();
        trainerTranslator = null;
        trainerFieldAdvisor?.Dispose();
        trainerFieldAdvisor = null;
        trainerPanelJudge?.Dispose();
        trainerPanelJudge = null;
        trainerGuidedAdvisor?.Dispose();
        trainerGuidedAdvisor = null;
        activeGuidedDiscoveryPlan = null;
        guidedDiscoveryScope = null;
        guidedDiscoveryInFlight = false;
        pendingGuidedDiscoveryHints = null;
        trainer?.SetGuidedDiscoverySummary("");
        trainerTranslationScope = null;
        trainerLastRanks = null;
    }

    PanelJudgeCandidate[] BuildPanelJudgeCandidates(TrainerWindow view, EnginePlayer player)
    {
        var source = view.FeaturedAdvisorFields()
            .Concat(player.Fields.Where(TrainerCatalog.IsScalarField))
            .Where(static f => !string.Equals(f.Name, "Time.timeScale", StringComparison.OrdinalIgnoreCase)
                && TrainerCatalog.HasScalarReading(f))
            .GroupBy(static f => f.Name, StringComparer.Ordinal)
            .Select(static g => g.First())
            .Take(24)
            .ToArray();
        var list = new PanelJudgeCandidate[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            var f = source[i];
            string raw = f.Name;
            int dot = raw.LastIndexOf('.');
            string owner = dot > 0 ? raw[..dot] : (f.Structure?.OwnerClassToken ?? "");
            string leaf = dot >= 0 && dot + 1 < raw.Length ? raw[(dot + 1)..] : raw;
            string curLabel = view.AttributeRanks?.Fields.TryGetValue(f.Name, out var r) == true ? r.Label : f.Label;
            list[i] = new(i + 1, f.Name, owner, leaf, f.Type, f.Value, curLabel);
        }
        return list;
    }

    async Task TryRunGuidedDiscoveryAsync(EngineSnapshot snapshot, string engine, LocalGuidedDiscoveryAdvisor guidedAdvisor)
    {
        if (closing || trainerOffline || guidedDiscoveryInFlight) return;
        if (localModelStatus != LocalModelStatus.ResidentReady || selectedAiTier == LocalAiTier.ZeroModelT0) return;
        string modelTag = LocalTrainerTranslator.ActiveModel;
        if (string.IsNullOrWhiteSpace(modelTag)) return;
        var gScope = (snapshot.ProcessId, snapshot.StartTicks, modelTag);
        if (guidedDiscoveryScope == gScope) return;
        string? exePath = scanner?.Memory is { } mem && mem.ProcessId == snapshot.ProcessId && mem.StartTicks == snapshot.StartTicks
            ? mem.ExecutablePath : null;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        guidedDiscoveryInFlight = true;
        guidedDiscoveryScope = gScope;
        try
        {
            var summary = await Task.Run(() => StaticSchemaSummaryExtractor.ExtractForGameExecutable(exePath));
            if (closing || trainerOffline || !summary.HasData || !ReferenceEquals(trainerGuidedAdvisor, guidedAdvisor)) return;

            var knownClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var knownFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var knownWrappers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in summary.TopClasses)
            {
                knownClasses.Add(c.FullName);
                knownClasses.Add(c.SimpleName);
                foreach (var f in c.Fields) knownFields.Add(f.Name);
            }
            foreach (var w in summary.WrapperClasses)
            {
                knownWrappers.Add(w.FullName);
                knownWrappers.Add(w.SimpleName);
                knownClasses.Add(w.FullName);
                knownClasses.Add(w.SimpleName);
            }

            var fewShotMem = await Task.Run(() => LocalMemoryFewShotBuilder.Build(
                localExperienceStore, currentGameFingerprintId, engine, knownFields, maxItems: 5, maxChars: 320));
            var input = new GuidedDiscoveryInput(engine, summary.FormatForPrompt(2400), knownClasses, knownFields, knownWrappers, fewShotMem.PromptSnippet);
            var plan = await guidedAdvisor.AdviseAsync(input);
            if (closing || trainerOffline || plan == null || !ReferenceEquals(trainerGuidedAdvisor, guidedAdvisor)) return;

            activeGuidedDiscoveryPlan = plan;
            pendingGuidedDiscoveryHints = new EngineGuidedDiscoveryHints(
                plan.PriorityClasses, plan.PriorityFields, plan.CustomWrapperClasses);
            continuousScanImmediateRequested = true;
            string aiTag = ActiveAiShortName();
            trainer?.SetGuidedDiscoverySummary($"{aiTag}引导 {plan.PriorityClasses.Count}类/{plan.CustomWrapperClasses.Count}包装");
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Http.HttpRequestException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException or IOException)
        {
            if (ex is System.Net.Http.HttpRequestException or TimeoutException or TaskCanceledException && !closing && !trainerOffline)
                trainer?.SetGuidedDiscoverySummary($"{ActiveAiShortName()} 无响应 · 暂用 T0");
        }
        finally
        {
            guidedDiscoveryInFlight = false;
        }
    }

    async void QueueTrainerTranslations(TrainerWindow view, EngineSnapshot? snapshot, EnginePlayer? player)
    {
        if (trainerOffline || closing || TrainerSessionTranslation != null
            || snapshot is not { Complete: true, WatchOnly: false }) return;
        try
        {
            var scope = (snapshot.ProcessId, snapshot.StartTicks);
            string engine = PriorContext(snapshot.Engine, "").EngineFamily;
            if (trainerTranslationScope != scope)
            {
                ResetTrainerTranslations();
                trainerTranslator = new();
                trainerFieldAdvisor = new();
                trainerPanelJudge = new();
                trainerGuidedAdvisor = new();
                trainerTranslationScope = scope;
            }
            var translator = trainerTranslator!;
            var advisor = trainerFieldAdvisor!;
            var panelJudge = trainerPanelJudge ??= new();
            var guidedAdvisor = trainerGuidedAdvisor ??= new();
            if (!localModelAutoWarmAttempted)
            {
                localModelAutoWarmAttempted = true;
                var status = await localModelEndpoint.ProbeStatusAsync();
                if (!closing && !localModelStarting && !localModelStopping) UpdateLocalAiIndicators(status);
            }
            if (localModelStatus != LocalModelStatus.ResidentReady || selectedAiTier == LocalAiTier.ZeroModelT0) return;

            // Run pre-discovery static-schema commander FIRST even when initial scan found 0 objects/fields
            // or no optional priors pack is installed, avoiding both the 0-field deadlock and 4-way Ollama stampede.
            await TryRunGuidedDiscoveryAsync(snapshot, engine, guidedAdvisor);
            if (closing || trainerOffline || !ReferenceEquals(trainerTranslator, translator)) return;
            if (player == null || trainerRankingPriors == null) return;

            string identity = player.Identity;
            var fields = CollectCrossObjectTranslationFields(snapshot, player, engine,
                view.FeaturedTranslationFields().Where(field =>
                    view.AttributeRanks?.Fields.TryGetValue(field.Name, out var rank) == true && IsUntranslated(rank.Label)),
                42);
            var advisorFields = CollectCrossObjectTranslationFields(snapshot, player, engine,
                view.FeaturedAdvisorFields()
                    .Where(field => view.AttributeRanks?.Fields.TryGetValue(field.Name, out var r) != true || r is not { SkipLocalAdvisor: true })
                    .Take(24), 24);
            var judgeCandidates = BuildPanelJudgeCandidates(view, player);
            if (fields.Length == 0 && advisorFields.Length == 0 && judgeCandidates.Length == 0) return;

            var candidateTokens = judgeCandidates.Select(static c => c.FieldName)
                .Concat(fields.Select(static f => f.Field))
                .Concat(advisorFields.Select(static f => f.Field))
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(48)
                .ToArray();
            var fewShot = await Task.Run(() => LocalMemoryFewShotBuilder.Build(
                localExperienceStore, currentGameFingerprintId, engine, candidateTokens, maxItems: 5, maxChars: 320));
            translator.FewShotMemory = fewShot.PromptSnippet;
            advisor.FewShotMemory = fewShot.PromptSnippet;

            void ApplyProgressiveRefresh()
            {
                if (!closing && !localModelStarting && !localModelStopping) UpdateLocalAiIndicators(localModelStatus);
                if (!closing && !trainerOffline
                    && TrainerSessionTranslation == null && ReferenceEquals(trainer, view) && ReferenceEquals(trainerTranslator, translator)
                    && engineSnapshot is { Complete: true, WatchOnly: false } current
                    && scope == (current.ProcessId, current.StartTicks) && snapshot.Engine == current.Engine && displayedIdentity == identity)
                {
                    trainerLastRanks = null;
                    RefreshTrainer();
                }
            }

            // Stage 1: Whole-panel live judge runs alone so Ollama never queues 4 simultaneous prompts.
            if (judgeCandidates.Length > 0 && !closing && !trainerOffline && ReferenceEquals(trainerTranslator, translator))
            {
                bool updatedJudge = await panelJudge.JudgePendingAsync(engine, currentResolvedGenreKey, judgeCandidates, fewShotMemory: fewShot.PromptSnippet);
                if (updatedJudge) ApplyProgressiveRefresh();
            }

            // Stage 2: Serialized translation & advice passes with progressive UI refresh.
            for (int pass = 0; pass < 4; pass++)
            {
                if (closing || trainerOffline || !ReferenceEquals(trainerTranslator, translator)) break;
                bool updatedTranslation = fields.Length > 0 && await translator.TranslatePendingAsync(fields);
                if (updatedTranslation) ApplyProgressiveRefresh();
                if (closing || trainerOffline || !ReferenceEquals(trainerTranslator, translator)) break;
                bool updatedAdvice = advisorFields.Length > 0 && await advisor.AdvisePendingAsync(advisorFields);
                if (updatedAdvice) ApplyProgressiveRefresh();
                if (!updatedTranslation && !updatedAdvice) break;
            }
        }
        catch (Exception) when (closing || trainerOffline) { }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Http.HttpRequestException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException or IOException) { }
    }

    async void RefreshTrainerPriors()
    {
        var now = DateTimeOffset.UtcNow;
        if (trainerPriorLoading || now - trainerPriorCheckedAt < TimeSpan.FromSeconds(15)) return;
        trainerPriorLoading = true;
        trainerPriorCheckedAt = now;
        try
        {
            bool warmFeedback = !trainerFeedbackReady;
            var (prior, feedbackReady) = await Task.Run(() =>
            {
                var evidence = trainerPriorStore.RefreshRankingSnapshot();
                if (!warmFeedback) return (evidence, true);
                try { trainerFeedback.Reload(); return (evidence, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                    or Microsoft.Data.Sqlite.SqliteException or ArgumentException) { return (evidence, false); }
            });
            if (!closing && (!ReferenceEquals(trainerRankingPriors, prior) || trainerFeedbackReady != feedbackReady))
            {
                bool priorChanged = !ReferenceEquals(trainerRankingPriors, prior);
                trainerRankingPriors = prior;
                trainerFeedbackReady = feedbackReady;
                trainerLastRanks = null;
                if (priorChanged) DisplayFieldNameHints(newScope: false);
                RefreshTrainer();
            }
        }
        catch (Exception) when (closing) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or Microsoft.Data.Sqlite.SqliteException) { }
        finally { trainerPriorLoading = false; }
    }

    (string Key, bool Stable) TrainerFeedbackGame(EngineSnapshot snapshot, bool sameProfile)
    {
        if (sameProfile && uint.TryParse(gameProfile.AppId, NumberStyles.None, CultureInfo.InvariantCulture, out uint appId)
            && appId != 0) return ($"steam:{appId}", true);
        if (trainerLocalGameKey is { } key && key.ProcessId == snapshot.ProcessId && key.StartTicks == snapshot.StartTicks)
            return (key.Key, false);
        string identity = scanner?.Memory is { } memory && memory.ProcessId == snapshot.ProcessId
            && memory.StartTicks == snapshot.StartTicks && !string.IsNullOrWhiteSpace(memory.ExecutablePath)
            ? memory.ExecutablePath.ToUpperInvariant()
            : $"{snapshot.Engine}:{snapshot.ProcessId}:{snapshot.StartTicks}";
        var local = "local:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24].ToLowerInvariant();
        trainerLocalGameKey = (snapshot.ProcessId, snapshot.StartTicks, local);
        return (local, false);
    }

    void ToggleTrainerFeedback(EngineSnapshot snapshot, EnginePlayer player, EngineAttribute field, EffectivenessVerdict verdict)
    {
        if (trainerOffline || scanner?.Memory is not { } memory
            || snapshot.ProcessId != memory.ProcessId || snapshot.StartTicks != memory.StartTicks) return;
        string engine = PriorContext(snapshot.Engine, "").EngineFamily;
        bool sameProfile = profileToken == $"{snapshot.ProcessId}:{snapshot.StartTicks}";
        var (gameKey, stable) = TrainerFeedbackGame(snapshot, sameProfile);
        var item = DescribeTrainerField(field, engine, trainerRankingPriors);
        var fields = player.Fields.Select(f => DescribeTrainerField(f, engine, trainerRankingPriors)).ToArray();
        string description = sameProfile && profileGameplayConfirmed ? gameProfile.Gameplay : "";
        var genre = SelectTrainerGenre(fields, trainerRankingPriors, description, snapshot.GameplayHint, preStageGenre, out _);
        var key = TrainerFeedbackKey(item, gameKey, stable, engine, AttributeRankingEngine.GenreKey(genre));
        if (!trainerFeedback.CanRecord(key)) throw new InvalidOperationException("该行缺少可持久化的字段标识。");
        trainerFeedback.Toggle(key, verdict);
        trainerFeedbackReady = true;
        if (!string.IsNullOrWhiteSpace(currentGameFingerprintId)
            && LocalTrainerTranslator.IsSymbol(item.OwnerToken) && LocalTrainerTranslator.IsSymbol(item.FieldToken)
            && verdict is EffectivenessVerdict.Effective or EffectivenessVerdict.Ineffective)
        {
            try
            {
                string rawLabel = trainer?.AttributeRanks?.Fields.TryGetValue(field.Name, out var rk) == true ? rk.Label : field.Label;
                string cleanLabel = rawLabel.StartsWith("推测：", StringComparison.Ordinal) ? rawLabel[3..].Trim() : rawLabel.Trim();
                bool effective = verdict == EffectivenessVerdict.Effective;
                localExperienceStore.TryRecordVerifiedField(
                    currentGameFingerprintId,
                    engine,
                    string.IsNullOrWhiteSpace(item.ConceptId) ? "generic_scalar" : item.ConceptId,
                    cleanLabel.Length > 0 ? cleanLabel : item.FieldToken,
                    "engine_field",
                    $"{item.OwnerToken}.{item.FieldToken}",
                    field.Type,
                    "user_manual",
                    antiSnapbackMethod: effective ? "none" : "user_ineffective",
                    succeeded: effective);
                InvalidateLocalExperienceBoostCache();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
        }
        trainerLastRanks = null;
    }

    int ExportTrainerFeedback(Stream destination) => trainerFeedback.Export(destination);

    static EffectivenessFeedbackKey TrainerFeedbackKey(RankingField item, string gameKey, bool stable, string engine, string genre) =>
        new(gameKey, engine, genre, item.OwnerToken.Length == 0 ? "unknown" : item.OwnerToken, item.FieldToken,
            item.Field.EditScope.Length > 0 ? item.Field.EditScope : item.Field.Structure?.Topology switch
            {
                "player_core" => "player", "player_child" or "player_nested" => "component",
                "scene_manager" => "scene", _ => "unknown"
            },
            item.Storage, item.Field.Structure?.HasPairedSibling == true,
            stable && item.Field.Structure is { OwnerClassToken.Length: > 0 });

    sealed record RankingField(EngineAttribute Field, string? SemanticPath, bool DictionaryKey,
        string OwnerToken, string FieldToken, string RawToken,
        string Storage, string ConceptId, ResourceNameClue? Resource, L0ComponentSemantics? Semantics, L0EngineTopology? Topology, L0PriorSymbolClue? Symbol);

    static RankingField DescribeTrainerField(EngineAttribute field, string engine, L0RankingSnapshot? prior)
    {
        string path = field.SourceName.Length > 0 && field.SourceName.IndexOfAny(['.', ':', '/', '\\', '+', '[']) >= 0
            ? field.SourceName : field.Name;
        string? semanticPath = EngineFieldNames.SemanticPath(path, out bool dictionaryKey);
        var parts = semanticPath?.Split(['.', ':', '/', '\\', '+'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        string owner = RankingToken(field.Structure?.OwnerClassToken ?? "");
        if (owner.Length == 0 && parts.Length > 1)
            owner = RankingToken(parts[^2]);
        string member = parts.LastOrDefault() ?? "";
        if (member.StartsWith('<') && member.IndexOf('>') is int end && end > 1) member = member[1..end];
        string strippedMember = EngineFieldNames.StripMemberPrefixes(member);
        string snake = SnakeRankingToken(strippedMember);
        string raw = member.ToLowerInvariant();
        string token = RankingToken(EngineFieldNames.GameplayToken(member));
        bool isWrapperLeaf = token is ("baseandtotal" or "cachedvalue" or "modifiedvalue"
            or "current" or "maximum" or "max" or "minimum" or "min" or "value" or "amount" or "quantity" or "count"
            or "currentvalue" or "maxvalue" or "basevalue");
        if (parts.Length > 1 && isWrapperLeaf)
        {
            string parentToken = RankingToken(EngineFieldNames.GameplayToken(parts[^2]));
            bool isDummyParent = parentToken.Contains("dummy", StringComparison.Ordinal)
                || parentToken.Contains("dumy", StringComparison.Ordinal)
                || parentToken.Contains("placeholder", StringComparison.Ordinal)
                || parentToken.Contains("unused", StringComparison.Ordinal)
                || parentToken.Contains("template", StringComparison.Ordinal);
            bool promoteDictionaryParent = dictionaryKey && !isDummyParent && (EngineFieldNames.IsMoney(parentToken)
                || EngineFieldNames.IsCurrentHealth(parentToken)
                || EngineFieldNames.IsCurrentMana(parentToken)
                || parentToken.Contains("health", StringComparison.Ordinal)
                || parentToken.Contains("stamina", StringComparison.Ordinal)
                || parentToken.Contains("mana", StringComparison.Ordinal)
                || parentToken.Contains("energy", StringComparison.Ordinal)
                || parentToken.Contains("shield", StringComparison.Ordinal));
            if ((!dictionaryKey && token is not ("quantity" or "count")) || promoteDictionaryParent)
            {
                token = parentToken;
                snake = SnakeRankingToken(EngineFieldNames.StripMemberPrefixes(parts[^2]));
            }
        }
        var topology = owner.Length == 0 ? null : prior?.MatchTopology(engine, owner);
        string storage = field.Structure?.StorageKind switch
        {
            "paired" => "runtime_paired", "runtime" => "runtime_direct", "cache" => "cached_only",
            "initial" => "init_config", "readonly" => "derived_readonly",
            _ => field.EditScope switch
            {
                "基础及总计" => "runtime_paired", "只改总计" => "cached_only", "配置（高级）" => "init_config",
                _ => field.StorageBinding == null ? "derived_readonly" : "runtime_direct"
            }
        };
        if (storage is "runtime_paired" or "cached_only" && token.StartsWith("modified", StringComparison.Ordinal) && token.Length > 8)
            token = token[8..];
        string unprefixed = raw.StartsWith("stat_", StringComparison.Ordinal) ? raw["stat_".Length..] : raw;
        string legacyToken = RankingToken(raw);
        var semantics = token.Length == 0 ? null : prior?.MatchComponent(engine, owner, token)
            ?? (snake.Length > 0 && snake != token ? prior?.MatchComponent(engine, owner, snake) : null)
            ?? (unprefixed != token ? prior?.MatchComponent(engine, owner, unprefixed) : null)
            ?? (raw != unprefixed ? prior?.MatchComponent(engine, owner, raw) : null)
            ?? (legacyToken != token && legacyToken != raw && legacyToken != unprefixed
                ? prior?.MatchComponent(engine, owner, legacyToken) : null);
        // The ASCII ranking key loses Han characters and percent qualifiers. Use
        // the complete lexical identity for these labels, including on a miss.
        if (prior?.HasLexicalFieldKeys == true &&
            member.Any(c => c is '%' or '\uFF05' or >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff'))
            semantics = prior.MatchComponent(engine, owner, member);
        var symbol = token.Length == 0 ? null : prior?.LegacySymbol(engine, raw)
            ?? (snake.Length > 0 && snake != raw ? prior?.LegacySymbol(engine, snake) : null)
            ?? (unprefixed != raw ? prior?.LegacySymbol(engine, unprefixed) : null)
            ?? (token != raw && token != unprefixed ? prior?.LegacySymbol(engine, token) : null)
            ?? (legacyToken != token && legacyToken != raw && legacyToken != unprefixed
                ? prior?.LegacySymbol(engine, legacyToken) : null);
        var resource = TrainerCatalog.BoundResource(field);
        if (resource is { } clue && (topology?.IsNoise == true || semantics?.RoleTier == "noise"
            || TrustedTrainerSemantics(semantics)?.ConceptId is { Length: > 0 } specific && !clue.MatchesConcept(specific)))
            resource = null;
        string concept = field.Meaning?.ConceptId is { Length: > 0 } knownConcept ? knownConcept
            : resource?.ConceptId ?? (semantics?.ConceptId is { Length: > 0 } priorConcept ? priorConcept : symbol?.ConceptId ?? "");
        return new(field, semanticPath, dictionaryKey, owner, token, raw, storage, concept, resource, semantics, topology, symbol);
    }

    static string RankingToken(string value)
    {
        if (value.Length > 160) return "";
        return new string(value.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c)).Take(64).ToArray());
    }

    static TrainerSubGenre InferTrainerGenre(IReadOnlyList<RankingField> fields, L0RankingSnapshot? prior)
    {
        var fieldTokens = fields.Select(field => field.FieldToken).ToHashSet(StringComparer.Ordinal);
        if (prior is { Fingerprints.Count: > 0 })
        {
            var owners = fields.Select(field => field.OwnerToken).ToHashSet(StringComparer.Ordinal);
            var concepts = fields.Select(field => field.ConceptId).ToHashSet(StringComparer.Ordinal);
            var matches = prior.Fingerprints.Where(item => item.TokenKind switch
                {
                    "field" => fieldTokens.Contains(item.Token), "component" => owners.Contains(item.Token),
                    "concept" => concepts.Contains(item.Token) || fieldTokens.Contains(item.Token), _ => false
                })
                .GroupBy(item => AttributeRankingEngine.GenreFromKey(item.SubGenre))
                .Where(group => group.Key != TrainerSubGenre.General && group.Count() >= 2)
                .Select(group => (Genre: group.Key, Score: group.Sum(item => Math.Clamp(item.Weight, 0, 5))))
                .OrderByDescending(item => item.Score).Take(2).ToArray();
            if (matches.Length > 0 && (matches.Length == 1 || matches[0].Score - matches[1].Score >= 1))
                return matches[0].Genre;
        }
        return AttributeRankingEngine.FromFields(fieldTokens);
    }

    static readonly HashSet<string> MutableVitalPoolStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "hp", "health", "life", "mp", "mana", "sp", "stamina", "energy", "shield",
        "oxygen", "hunger", "water", "ammo", "fuel", "battery", "weight", "unit_limit", "mana_limit"
    };

    static readonly string[] DerivedFollowerTokens =
    [
        "_cached", "_cache", "_computed", "_calculated", "_effective", "_final",
        "_display", "_visual", "_smoothed", "_lerp", "_interpolated",
        "_last_step", "_prev", "_previous", "_rendered", "_hud", "_ui_val"
    ];

    static readonly string[] StickySourceRootTokens =
    [
        "_base", "_bonus", "_multi", "_mult", "_scale", "_max", "_limit", "_cap",
        "resources.", "meta_resources.", "inventory.", "currency.", "currencies.", "wallet.",
        "gold", "coin", "wood", "water", "wheat", "ore", "metal", "stone", "crystal",
        "star", "gem", "flour", "wine", "clay", "meat", "fuel", "ammo", "skill_point",
        "stat_point", "talent_point", "level", "exp", "xp"
    ];

    static Dictionary<string, int> AnalyzeDirectStickySourceWeights(EngineSnapshot snapshot, RankingField[] fields)
    {
        var weights = new Dictionary<string, int>(fields.Length, StringComparer.Ordinal);
        var stemsWithBase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string LeafName(EngineAttribute field)
        {
            string raw = !string.IsNullOrWhiteSpace(field.SourceName) ? field.SourceName : field.Name;
            int dot = raw.LastIndexOf('.');
            return (dot >= 0 && dot + 1 < raw.Length ? raw[(dot + 1)..] : raw).ToLowerInvariant();
        }

        static bool TryExtractBaseStem(string leaf, out string stem)
        {
            stem = "";
            if (leaf.EndsWith("_base", StringComparison.Ordinal) && leaf.Length > 5)
            {
                stem = leaf[..^5];
                return true;
            }
            if (leaf.StartsWith("base_", StringComparison.Ordinal) && leaf.Length > 5)
            {
                stem = leaf[5..];
                return true;
            }
            return false;
        }

        foreach (var item in fields)
        {
            if (!TrainerCatalog.CanApply(snapshot, item.Field) || item.Field.Type == "Bool") continue;
            string leaf = LeafName(item.Field);
            if (TryExtractBaseStem(leaf, out string stem) && !MutableVitalPoolStems.Contains(stem))
                stemsWithBase.Add(stem);
        }

        foreach (var item in fields)
        {
            var field = item.Field;
            if (!TrainerCatalog.IsScalarField(field)) continue;

            string fullLower = field.Name.ToLowerInvariant();
            string leaf = LeafName(field);
            bool directlyWritable = TrainerCatalog.CanApply(snapshot, field);
            bool isDerivedCache = field.RevertProne || field.EditScope == "派生缓存" || TrainerCatalog.IsDerivedCacheField(field);
            bool isLiveCurrentVital = item.Resource is { IsCapacity: false } && !isDerivedCache && !field.ObservedSnapback;
            bool isLockOnly = isDerivedCache || (!isLiveCurrentVital && TrainerCatalog.RequiresLockOnlyControl(field));

            bool isDerivedFollower = leaf.StartsWith("virtual_", StringComparison.Ordinal)
                || DerivedFollowerTokens.Any(tok => leaf.Contains(tok, StringComparison.Ordinal));
            bool isSiblingBaseSource = TryExtractBaseStem(leaf, out string baseStem) && stemsWithBase.Contains(baseStem);

            if (!isDerivedFollower)
            {
                foreach (string stem in stemsWithBase)
                {
                    if (leaf == $"{stem}_current" || leaf == $"{stem}_target" || leaf == $"{stem}_total"
                        || leaf == $"current_{stem}" || leaf == $"target_{stem}" || leaf == $"total_{stem}")
                    {
                        isDerivedFollower = true;
                        break;
                    }
                }
            }
            if (!isDerivedFollower && leaf.EndsWith("_target", StringComparison.Ordinal) && leaf.Length > 7)
            {
                string tStem = leaf[..^7];
                if (!MutableVitalPoolStems.Contains(tStem))
                    isDerivedFollower = true;
            }

            int delta = 0;
            if (field.ObservedSnapback)
                delta = -36;
            else if (isDerivedCache)
                delta = -22;
            else if (isDerivedFollower)
                delta = -18;
            else if (isLockOnly)
                delta = -14;
            else if (directlyWritable)
            {
                delta = 16;
                if (isSiblingBaseSource)
                    delta += 14;
                else if (item.Resource is not { IsCapacity: true }
                    && StickySourceRootTokens.Any(tok => fullLower.Contains(tok, StringComparison.Ordinal) || leaf.Contains(tok, StringComparison.Ordinal)))
                    delta += 8;
            }

            if (delta != 0)
                weights[field.Name] = delta;
        }
        return weights;
    }

    static double StorageBoost(string engine, RankingField item, L0RankingSnapshot? prior)
    {
        if (prior == null) return 0;
        var applicable = prior.StoragePatterns.Where(row => row.FidelityTier == item.Storage
            && (row.EngineFamily == "*" || row.EngineFamily == engine)
            && (row.LivePattern.Length == 0 || row.LivePattern.Split('|').Any(pattern =>
                MatchStoragePattern(pattern, item.RawToken) || MatchStoragePattern(pattern, item.FieldToken)
                || MatchStoragePattern(pattern, item.Field.Name.ToLowerInvariant()))))
            .OrderByDescending(row => row.EngineFamily == engine).FirstOrDefault();
        return (applicable?.ScoreDelta ?? 0) / 5;
    }

    static bool MatchStoragePattern(string pattern, string value) =>
        pattern.StartsWith("*(", StringComparison.Ordinal) && pattern.EndsWith(')')
            ? value.EndsWith(pattern[2..^1], StringComparison.Ordinal)
        : pattern.StartsWith('*') ? value.EndsWith(pattern[1..], StringComparison.Ordinal)
        : pattern.EndsWith('*') ? value.StartsWith(pattern[..^1], StringComparison.Ordinal)
        : value == pattern;

    static bool IsTrainerLabel(string? text) => text is { Length: > 0 and <= 80 }
        && text.Trim() is not ("待判断" or "待译" or "推测")
        && !text.StartsWith("待判断：", StringComparison.Ordinal) && !IsUntranslated(text)
        && text.Any(c => c is >= '\u3400' and <= '\u9fff') && !text.Any(char.IsControl);

    static L0ComponentSemantics? TrustedTrainerSemantics(L0ComponentSemantics? semantics) =>
        semantics is { } match && match.Confidence >= (match.OwnerClassToken == "*" ? 0.65 : 0.60)
        && IsTrainerLabel(match.ZhLabel) ? match : null;

    static bool IsLiveMovementControllerOwner(string ownerToken)
    {
        if (ownerToken.Length == 0) return false;
        return ownerToken is ("playercontrol" or "playercontroller" or "playermovement" or "playermotor"
            or "charactercontrol" or "charactercontroller" or "charactermovement" or "charactermotor"
            or "locomotion" or "mountcontrol" or "mountcontroller" or "horsecontrol" or "vehiclecontrol" or "vehiclecontroller");
    }

    static bool IsResourceRateComponent(string ownerToken)
    {
        if (ownerToken.Length == 0) return false;
        return ownerToken.Contains("endurance", StringComparison.Ordinal)
            || ownerToken.Contains("stamina", StringComparison.Ordinal)
            || ownerToken.Contains("vigor", StringComparison.Ordinal)
            || ownerToken.Contains("energy", StringComparison.Ordinal)
            || ownerToken.Contains("mana", StringComparison.Ordinal)
            || ownerToken.Contains("recover", StringComparison.Ordinal)
            || ownerToken.Contains("regen", StringComparison.Ordinal);
    }

    static string TrainerFieldLabel(RankingField field, string? translation)
    {
        if (!IsTrainerLabel(translation))
        {
            if (IsResourceRateComponent(field.OwnerToken))
            {
                bool isStamina = field.OwnerToken.Contains("endurance", StringComparison.Ordinal)
                    || field.OwnerToken.Contains("stamina", StringComparison.Ordinal)
                    || field.OwnerToken.Contains("vigor", StringComparison.Ordinal);
                if (field.FieldToken is ("addspeed" or "recoverspeed" or "regenspeed"))
                    return isStamina ? "推测：耐力恢复速度" : "推测：回复速度";
                if (field.FieldToken is ("lessspeed" or "drainspeed" or "costspeed" or "consumespeed"))
                    return isStamina ? "推测：耐力消耗速度" : "推测：消耗速度";
            }
            if (IsLiveMovementControllerOwner(field.OwnerToken))
            {
                if (field.FieldToken is ("speed" or "movespeed" or "movementspeed"))
                    return "推测：移动速度";
                if (field.FieldToken == "addspeed")
                    return "推测：附加移速";
                if (field.FieldToken == "rotatespeed")
                    return "推测：转向速度";
                if (field.FieldToken == "gravity")
                    return "推测：重力";
            }
            if (TrainerCatalog.ContextualOwnerTerm(field.Field.Name, EngineFieldNames.SemanticKey(field.Field.Name)) is { Length: > 0 } ownerTerm)
                return "推测：" + ownerTerm;
            if (field.FieldToken is "curhealth" or "currhealth" or "curhp" or "currhp" or "currenthealth" or "currenthp")
                return "推测：当前生命";
            if (field.FieldToken is "curstamina" or "currstamina" or "currentstamina"
                or "curendurance" or "currendurance" or "currentendurance")
                return "推测：当前体力";
            if (field.FieldToken is "curmana" or "currmana" or "curmp" or "currmp" or "currentmana" or "currentmp")
                return "推测：当前法力";
            if (field.FieldToken is "reiki" or "currentreiki" or "curreiki" or "currreiki")
                return "推测：当前灵气";
            if (field.FieldToken is "maxreiki" or "maximumreiki")
                return "推测：灵气上限";
            if (field.FieldToken is "coincount" or "coinscount" or "goldcount" or "coinnum" or "coinsnum" or "goldnum")
                return "推测：金币";
            if (field.FieldToken is "moneycount" or "moneynum")
                return "推测：金钱";
            if (field.FieldToken is "gemnum" or "gemsnum" or "gemcount")
                return "推测：宝石";
            if (field.FieldToken is "heartstone" or "heartstonenum")
                return "推测：心石";
            if (field.FieldToken is "featsnum")
                return "推测：功勋 / 战绩点";
            if (field.FieldToken is "levrank")
                return "推测：等阶";
            if (field.FieldToken is "rankvalue")
                return "推测：等阶经验";
            if (field.FieldToken is "levseal")
                return "推测：封印等级上限";
            if (field.FieldToken is "evopoints" or "evolutionpoints")
                return "推测：进化点数 / DNA 点数";
            if (field.FieldToken is "dnapoints" or "dna")
                return "推测：DNA 点数";
            if (field.FieldToken is "mutationpoints")
                return "推测：变异点数";
            if (field.FieldToken is "genepoints")
                return "推测：基因点数";
            if (field.FieldToken is "curecompletepercent")
                return "推测：解药研发进度";
            if (field.FieldToken is "globalcureresearch")
                return "推测：全球解药研发值";
            if (field.FieldToken is "globalinfectiousness")
                return "推测：全局传染性";
            if (field.FieldToken is "globalseverity")
                return "推测：全局严重性";
            if (field.FieldToken is "globallethality")
                return "推测：全局致命性";
            if (field.FieldToken is "cheatsenabled")
                return "推测：内置作弊开关";
            if (field.FieldToken is "crystalcount" or "magiccrystal" or "magiccrystalcount")
                return "推测：魔法水晶";
            if (field.FieldToken is "ancientblood" or "ancientbloodcount")
                return "推测：远古鲜血";
            if (field.FieldToken is "chaoscore" or "chaoscorecount")
                return "推测：混沌核心";
            if (field.FieldToken is "key" or "keys" or "keycount")
                return "推测：钥匙";
            if (field.FieldToken is "shopgold")
                return "推测：商店货币";
            if (field.FieldToken is "totalmoney")
                return "推测：当前拥有金钱";
            if (field.FieldToken is "todaymoney" or "curmoney" or "currentmoney")
                return "推测：当日金钱";
            if (field.FieldToken is "debtmoney" or "tributemoney")
                return "推测：需上贡金额";
            if (field.FieldToken is "debtday")
                return "推测：上贡倒计时天数";
            if (field.FieldToken is "curstage")
                return "推测：当前阶段";
            if (field.FieldToken is "freerefreshcount" or "freerefreshshopcount")
                return "推测：免费刷新次数";
            if (field.FieldToken is "freeremovecount")
                return "推测：免费移除次数";
            if (field.FieldToken is "food" or "grain" or "grains" or "ration" or "rations" or "rice")
                return "推测：粮食 / 食物";
            if (field.FieldToken is "loyalty")
                return "推测：忠诚度";
            if (field.FieldToken is "happyvalue" or "happiness" or "mood")
                return "推测：心情 / 愉悦度";
            if (field.FieldToken is "honor" or "honour" or "reputation" or "prestige" or "renown" or "fame")
                return "推测：名望 / 声望";
            if (EngineFieldNames.IsPrefixedCurrencyToken(field.FieldToken))
                return "推测：特殊货币 / 令牌";
        }
        if (field.Field.Structure?.Topology is "inventory_item" or "rtti_inventory"
            && !string.IsNullOrWhiteSpace(field.Field.Label))
            return TrainerCatalog.ChineseTitle(field.Field);
        bool genericInventoryLabel = field.Field.Label.StartsWith("推测：库存数量", StringComparison.Ordinal)
            || field.Field.Label.StartsWith("库存数量", StringComparison.Ordinal);
        if (!IsTrainerLabel(translation) && !genericInventoryLabel && IsTrainerLabel(field.Field.Label))
            return TrainerCatalog.ChineseTitle(field.Field);
        string? label = IsTrainerLabel(translation) ? translation
            : TrustedTrainerSemantics(field.Semantics)?.ZhLabel
                ?? (IsTrainerLabel(field.Symbol?.Label) ? field.Symbol!.Label : null);
        label = label == null ? FriendlyFallbackLabel(field, TrainerCatalog.ChineseTitle(field.Field))
            : label.StartsWith("推测：", StringComparison.Ordinal) ? label : "推测：" + label;
        const string pairedLabel = "（基础及总计）";
        if (field.Storage == "runtime_paired" && label.StartsWith("推测：", StringComparison.Ordinal)
            && !label.EndsWith(pairedLabel, StringComparison.Ordinal))
            return label + pairedLabel;
        if (field.Field.Name.EndsWith("_base", StringComparison.OrdinalIgnoreCase)
            && !label.Contains("基础", StringComparison.Ordinal))
            return label + "（基础）";
        if ((field.Field.Name.EndsWith("_result", StringComparison.OrdinalIgnoreCase)
            || field.Field.Name.EndsWith("_final", StringComparison.OrdinalIgnoreCase))
            && !label.Contains("总计", StringComparison.Ordinal))
            return label + "（总计）";
        return label;
    }

    static string FriendlyFallbackLabel(RankingField field, string baseLabel)
    {
        const string suffix = " · 待译";
        if (!baseLabel.EndsWith(suffix, StringComparison.Ordinal)) return baseLabel;
        string body = baseLabel[..^suffix.Length];
        int sep = body.IndexOf(" · ", StringComparison.Ordinal);
        string memberPart = sep >= 0 ? body[..sep] : body;
        string ownerPart = sep >= 0 ? body[(sep + 3)..] : field.OwnerToken;
        if (TrainerCatalog.TranslateReadableToken(memberPart) is { Length: > 0 } memberZh)
            return "推测：" + memberZh;
        string ownerZh = TrainerCatalog.TranslateReadableToken(ownerPart)
            ?? (TrainerCatalog.IsCurrencyOrMaterialContainerOwner(field.OwnerToken) ? "货币/资源" : "");
        string readableMember = HumanizeCodeIdentifier(memberPart);
        if (ownerZh.Length > 0)
            return $"{ownerZh} · {readableMember}{suffix}";
        return readableMember != memberPart ? $"{readableMember}{suffix}" : baseLabel;
    }

    static string HumanizeCodeIdentifier(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 64) return raw;
        string cleaned = EngineFieldNames.StripMemberPrefixes(raw.Trim());
        if (cleaned.Length == 0) return raw;
        var sb = new System.Text.StringBuilder(cleaned.Length + 8);
        for (int i = 0; i < cleaned.Length; i++)
        {
            char c = cleaned[i];
            if (c is '_' or '-' or '.')
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                continue;
            }
            if (sb.Length > 0 && char.IsAsciiLetterUpper(c)
                && (char.IsAsciiLetterLower(cleaned[i - 1])
                    || (i + 1 < cleaned.Length && char.IsAsciiLetterUpper(cleaned[i - 1]) && char.IsAsciiLetterLower(cleaned[i + 1]))))
                sb.Append(' ');
            sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : raw;
    }

    readonly record struct RankObservationKey(string Field, string Type, string Binding, string Source);
    sealed record RankObservation(string Value, bool Changed, EngineSnapshot Snapshot);
    static RankObservationKey ObservationKey(EngineAttribute field) =>
        new(field.Name, field.Type, field.StorageBinding ?? "", field.SourceObjectId ?? "");

    HashSet<RankObservationKey> GatherTrainerChanges(EngineSnapshot snapshot, EnginePlayer player)
    {
        var changed = new HashSet<RankObservationKey>();
        if (!snapshot.Complete || snapshot.WatchOnly) return changed;
        var present = new HashSet<RankObservationKey>();
        foreach (var field in player.Fields)
        {
            if (field.StorageBinding is not { Length: > 0 } || !TrainerCatalog.IsScalarField(field)
                || field.Type == "Bool" || !double.TryParse(field.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number)) continue;
            var key = ObservationKey(field);
            present.Add(key);
            trainerRankObservations.TryGetValue(key, out var prior);
            bool actionChanged = snapshot.WriteObservations?.Any(observation =>
                observation.Identity == player.Identity && observation.Field == field.Name) == true
                || snapshot.LockStatus?.Entries?.Any(entry => entry.Identity == player.Identity
                    && entry.Field == field.Name && entry.Active) == true;
            bool newChange = prior != null && !ReferenceEquals(snapshot, prior.Snapshot)
                && prior.Value != field.Value && !actionChanged;
            if (newChange || prior?.Changed == true) changed.Add(key);
            trainerRankObservations[key] = new(field.Value, changed.Contains(key), snapshot);
        }
        foreach (var stale in trainerRankObservations.Keys.Where(key => !present.Contains(key)).ToArray())
            trainerRankObservations.Remove(stale);
        return changed;
    }
}
