using System.Security.Cryptography;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal sealed class Il2CppWalletAdapterSession : IProbeAdapter
{
    const string Engine = "Unity / IL2CPP";
    const string Assembly = "GameAssembly.dll";
    static readonly UTF8Encoding IdentifierEncoding = new(false, true);
    readonly string session = Guid.NewGuid().ToString("N");
    readonly string directory;
    readonly Godot4LockSession locks;
    readonly List<EngineWriteObservation> observations = [];
    ModuleInfo? loadedAssembly;
    Il2CppWalletLayout? layout;
    sealed record ScalarApplication(Godot4TrialTarget Base, Godot4TrialTarget? MirrorFlag, bool HasEffectiveCache = false)
    {
        internal bool CanLock => MirrorFlag == null && !HasEffectiveCache;
    }
    sealed record PlayerFrame(Il2CppWalletSample Wallet, IReadOnlyList<EngineAttribute> Statistics,
        Dictionary<string, ScalarApplication> Applications);
    readonly record struct ScalarSample(ulong BaseAddress, ulong FlagAddress, ulong CacheAddress, byte Flag,
        byte[] Value, byte[]? BaseBytes)
    {
        public bool Authoritative => BaseBytes != null && BaseBytes.AsSpan().SequenceEqual(Value);
    }

    public Il2CppWalletAdapterSession() : this(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "tables", "il2cpp"))) { }

    internal Il2CppWalletAdapterSession(string directory, Func<long>? milliseconds = null)
    {
        this.directory = directory;
        locks = new(milliseconds, (write, result) => observations.Add(new(DateTimeOffset.UtcNow,
            write.Identity, write.Field, write.Type, write.ExpectedValue, write.NewValue, result)));
    }

    internal static bool MatchesSource(IMemorySource source) =>
        source.Modules.Any(module => Named(module, "UnityPlayer.dll"))
        && source.Modules.Any(module => Named(module, Assembly));

    internal static bool HasVerifiedLayout(IMemorySource source, string? directory = null)
    {
        if (source.Modules.Where(module => Named(module, Assembly)).Take(2).ToArray() is not [var assembly])
            return false;
        try
        {
            string root = directory ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "tables", "il2cpp"));
            return Il2CppWalletLayout.Open(root, source.ExecutablePath, assembly) != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    static bool Named(ModuleInfo module, string name) => module.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    public EngineSnapshot Handle(IMemorySource source, BoundedReader budget, EngineRequest request)
    {
        observations.Clear();
        if (request.Write != null && request.Lock != null
            || request is not { WavePreset: null, ReadInventory: false, ChangeItemQuantity: null, FieldObservation: null, ObservationBatch: null })
            return Unavailable(request, budget, source.StartTicks, "此请求不支持当前 IL2CPP 应用或锁定流程。");
        if (!MatchesSource(source) || source.Modules.Where(module => Named(module, Assembly)).Take(2).ToArray() is not [var assembly]
            || !BoundedReader.Pointer(assembly.Address))
            return Unavailable(request, budget, source.StartTicks, "IL2CPP 模块身份无法核对。");

        if (request.Rediscover || assembly != loadedAssembly)
        {
            if (locks.Status.Entries?.Count > 0) locks.Stop("IL2CPP 模块或识别会话变化，已解除锁定。");
            loadedAssembly = null;
            layout = null;
            layout = Il2CppWalletLayout.Open(directory, source.ExecutablePath, assembly);
            loadedAssembly = assembly;
        }
        if (layout == null)
            return Unavailable(request, budget, source.StartTicks, "当前 IL2CPP 构建没有已验证的只读归属证据。");

        try
        {
            // Raw reads bypass the reader's page cache, so the confirmation samples are independent.
            var first = ReadFrame(source, budget, assembly, layout);
            var second = ReadFrame(source, budget, assembly, layout);
            if (!source.IsAlive || first.Wallet.ProcessId != second.Wallet.ProcessId
                || first.Wallet.StartTicks != second.Wallet.StartTicks || second.Wallet.StartTicks != source.StartTicks
                || first.Wallet.CurrentPlayerIdentity != second.Wallet.CurrentPlayerIdentity)
                return Unavailable(request, budget, source.StartTicks, "读取期间玩家对象发生变化。", retry: source.IsAlive,
                    hints: source.IsAlive ? layout.FieldNameHints : null);

            var schema = new Il2CppFieldSchema(layout.MetadataSha256, layout.Fields.Select(field => field.Declaration).ToArray());
            var bindings = layout.Fields.Select(field =>
                new Il2CppCurrencyBinding(field.Declaration, field.Kind, field.Id, field.Label, field.ConceptId)).ToArray();
            var wallet = Il2CppWalletDiscovery.Confirm(schema, layout.BinarySha256, bindings, first.Wallet, second.Wallet);
            var balances = wallet?.Players[0].Fields ?? [];
            var stats = second.Statistics.Where(field => (field.Meaning?.CalculationRole != "unknown"
                || first.Applications.ContainsKey(field.Name) && second.Applications.ContainsKey(field.Name))
                && first.Statistics.Any(previous => previous.Name == field.Name && previous.StorageBinding == field.StorageBinding
                    && previous.Type == field.Type && previous.Value == field.Value)).ToArray();
            if (balances.Count == 0 && stats.Length == 0)
                return Unavailable(request, budget, source.StartTicks, "等待玩家字段稳定，正在复读。", retry: true, hints: layout.FieldNameHints);

            var confirmedNames = balances.Select(field =>
            {
                var declaration = layout.Fields.First(item => item.Id == field.Name).Declaration;
                return declaration.DeclaringType + "::" + declaration.Name;
            }).ToHashSet(StringComparer.Ordinal);
            foreach (var statistic in layout.PlayerStatistics ?? [])
                if (stats.Any(field => field.Name == statistic.Id))
                    confirmedNames.Add(statistic.Declaration.DeclaringType + "::" + statistic.Declaration.Name);

            string owner = second.Wallet.CurrentPlayerIdentity;
            if (locks.Status.Entries?.Any(entry => entry.Identity != owner) == true)
                locks.Stop("IL2CPP 当前玩家归属变化，已解除锁定。");
            // A moving scalar can still be locked when both frames identify the same direct storage.
            var lockTargets = second.Applications.Where(pair => pair.Value.CanLock
                && first.Applications.TryGetValue(pair.Key, out var previous) && previous.CanLock
                && SameDirectStorage(previous.Base, pair.Value.Base))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Base, StringComparer.Ordinal);
            var fields = balances.Select(field => layout.Currency.AllowUncachedBaseApply
                ? field with { WriteUnavailableReason = "该余额当前由缓存表示，待定位可应用来源" }
                : field).Concat(stats).Select(field =>
                first.Applications.ContainsKey(field.Name) && second.Applications.ContainsKey(field.Name)
                    ? field with { CanTrialWrite = true, CanLock = lockTargets.ContainsKey(field.Name), WriteUnavailableReason = "" }
                    : field).ToArray();
            bool canApply = fields.Any(field => field.CanTrialWrite);
            bool? compatible = null;
            bool CanModify() => compatible ??= source is not NativeMemorySource
                || AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level == AntiCheatEvidenceLevel.NotObserved;
            EngineWriteResult? write = null;
            if (request.Write is { } edit)
            {
                var pin = lockTargets.GetValueOrDefault(edit.Field);
                if (!fields.Any(field => field.Name == edit.Field && field.CanTrialWrite))
                    write = new(false, false, "当前字段的存储尚未通过两次应用核对。");
                else if (edit.PreparingLock && (pin == null || !CanModify()))
                    write = new(false, false, "锁定需要直接、无缓存的当前玩家存储。");
                else if (locks.Conflicts(second.Applications[edit.Field].Base))
                    write = new(false, false, "该字段正在锁定。请先解除锁定。");
                else
                {
                    locks.BeginTrial(edit);
                    write = Apply(source, budget, request, layout, assembly, second);
                    if (pin != null && write.ReadBackMatches) locks.RecordTrial(edit, write, pin);
                }
            }
            if (write is { ReadBackMatches: true, ObservedValue: { } applied } && request.Write is { } target)
                fields = fields.Select(field => field.Name == target.Field ? field with { Value = applied } : field).ToArray();
            EngineLockStatus? lockStatus = locks.Status.Entries?.Count > 0 ? locks.Status : null;
            if (request.Lock is { } command)
            {
                if (command.Action is "disable" or "remove")
                    lockStatus = locks.Handle(source, source.StartTicks, command, _ => null);
                else if (request.WatchOnly)
                    lockStatus = locks.Status with { Message = "当前为只读观察，未执行锁定请求。" };
                else if (!CanModify())
                    lockStatus = locks.Stop("当前进程的兼容性检查未通过，已解除锁定。");
                else if (command.Action == "enable" && (command.Target is not { UserInitiated: true } enable
                    || !lockTargets.TryGetValue(enable.Field, out var slot) || slot.Storage.Field.StorageBinding != enable.StorageBinding))
                    lockStatus = locks.Status with { Message = "锁定授权或当前无缓存存储未通过核对。" };
                else
                {
                    var sampled = new HashSet<string>(StringComparer.Ordinal);
                    lockStatus = locks.Handle(source, source.StartTicks, command, field => sampled.Add(field)
                        ? lockTargets.GetValueOrDefault(field)
                        : ResolveApplication(source, budget, layout, assembly, field) is { CanLock: true } direct
                            ? direct.Base : null);
                    foreach (var observation in observations)
                        if (observation.Result is { ReadBackMatches: true, ObservedValue: { } locked })
                            fields = fields.Select(field => field.Name == observation.Field ? field with { Value = locked } : field).ToArray();
                }
            }
            string status = balances.Count != bindings.Length ? "已确认当前玩家字段，部分余额待复读"
                : stats.Length == 0 ? "已确认当前玩家的货币字段" : "已确认当前玩家属性与货币";
            var player = new EnginePlayer(second.Wallet.CurrentPlayerIdentity, 1, fields, "当前玩家",
                "同进程双读，已核对角色归属和字段存储绑定");
            return new(second.Wallet.ProcessId, second.Wallet.StartTicks, status, Engine,
                "元数据声明与对象归属复读", [player], budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, true,
                WriteResult: write, LockStatus: lockStatus, GenericReadOnly: true, SingleTrialAvailable: canApply,
                ExperimentalLockAvailable: fields.Any(field => field.CanLock == true) || lockStatus?.Active == true,
                WriteObservations: observations.Count == 0 ? null : observations.ToArray(),
                FieldNameHints: layout.FieldNameHints?.Where(hint => !confirmedNames.Contains(hint.Name)).ToArray());
        }
        catch (InvalidDataException error)
        {
            return Unavailable(request, budget, source.StartTicks, error.Message, retry: source.IsAlive,
                hints: source.IsAlive ? layout.FieldNameHints : null);
        }
        catch (TimeoutException error)
        {
            return Unavailable(request, budget, source.StartTicks, error.Message,
                hints: source.IsAlive ? layout.FieldNameHints : null);
        }
    }

    static bool SameDirectStorage(Godot4TrialTarget first, Godot4TrialTarget second) =>
        first.Identity == second.Identity && first.Fingerprint == second.Fingerprint
        && first.Storage.Address == second.Storage.Address && first.Storage.Field.Type == second.Storage.Field.Type
        && first.Storage.Field.StorageBinding == second.Storage.Field.StorageBinding
        && Godot4Trial.SameContext(first.Storage, second.Storage);

    ScalarApplication? ResolveApplication(IMemorySource source, BoundedReader budget, Il2CppWalletLayout current,
        ModuleInfo assembly, string field, bool includeClearedMirror = false)
    {
        try
        {
            bool statistic = current.PlayerStatistics?.Any(candidate => candidate.Id == field) == true;
            var resolved = ReadFrame(source, budget, assembly, current, includeStatistics: statistic,
                includeClearedMirror: includeClearedMirror).Applications.GetValueOrDefault(field);
            return includeClearedMirror || resolved?.MirrorFlag == null ? resolved : null;
        }
        catch (Exception error) when (error is InvalidDataException or TimeoutException) { return null; }
    }

    EngineWriteResult Apply(IMemorySource source, BoundedReader budget, EngineRequest request,
        Il2CppWalletLayout current, ModuleInfo assembly, PlayerFrame frame)
    {
        var write = request.Write!;
        if (!write.UserInitiated || request.WatchOnly
            || !frame.Applications.TryGetValue(write.Field, out var prior)
            || string.IsNullOrEmpty(write.StorageBinding) || write.StorageBinding != prior.Base.Storage.Field.StorageBinding)
            return new(false, false, "当前字段、存储绑定或显式应用授权未通过核对。");
        long ticks = frame.Wallet.StartTicks;
        bool statistic = current.PlayerStatistics?.Any(field => field.Id == write.Field) == true;
        string subject = statistic ? "属性" : "余额";
        var scalar = prior.Base;
        var scalarWrite = write with { StorageBinding = Godot4Trial.StorageBinding(scalar) };
        if (prior.MirrorFlag is not { } flag)
            return Godot4Trial.Apply(source, ticks, scalar, scalarWrite,
                () => ResolveApplication(source, budget, current, assembly, write.Field)?.Base);

        if (write.Type != scalar.Storage.Field.Type || write.ExpectedValue != scalar.Storage.Field.Value
            || Godot4Trial.EncodeTarget(scalar, write.NewValue) is not { } target)
            return new(false, false, subject + "类型、原值或目标数值无效。");

        // Clearing a redundant mirror leaves its authoritative scalar untouched.
        bool unchanged = target.AsSpan().SequenceEqual(scalar.Storage.Bytes);
        var clear = Godot4Trial.Apply(source, ticks, flag, write with
        {
            Type = "Bool",
            ExpectedValue = "true",
            NewValue = unchanged ? "true" : "false",
            StorageBinding = Godot4Trial.StorageBinding(flag)
        }, () => ResolveApplication(source, budget, current, assembly, write.Field, includeClearedMirror: true)?.MirrorFlag);
        if (!clear.ReadBackMatches)
            return clear with { ObservedValue = null, Message = subject + "缓存复核未完成。" + clear.Message };
        if (unchanged)
            return clear with { ObservedValue = scalar.Storage.Field.Value };

        var applied = Godot4Trial.Apply(source, ticks, scalar, scalarWrite,
            () => ResolveApplication(source, budget, current, assembly, write.Field)?.Base);
        return applied.Attempted ? applied : applied with
        {
            Attempted = true,
            Message = "同值缓存已清除，" + subject + "写入未执行。"
        };

    }

    PlayerFrame ReadFrame(IMemorySource source, BoundedReader budget, ModuleInfo assembly, Il2CppWalletLayout current,
        bool includeStatistics = true, bool includeClearedMirror = false)
    {
        var player = current.Player;
        var currency = current.Currency;
        ulong actorClass = Pointer(budget, checked(assembly.Address + player.ClassSlotRva));
        ulong statics = Pointer(budget, Offset(actorClass, player.StaticFieldsOffset));
        ulong actor = Pointer(budget, Offset(statics, player.CurrentActorOffset));
        if (Pointer(budget, actor) != actorClass || ClassName(budget, actorClass, player) != player.ActorType)
            throw new InvalidDataException("当前玩家引用待核对。");

        ulong list = Pointer(budget, Offset(actor, player.ComponentListOffset));
        ulong items = Pointer(budget, Offset(list, player.ListItemsOffset));
        int count = BitConverter.ToInt32(Read(budget, Offset(list, player.ListSizeOffset), sizeof(int)));
        uint length = BitConverter.ToUInt32(Read(budget, Offset(items, player.ArrayLengthOffset), sizeof(uint)));
        if (count is < 1 or > 256 || length < count || length > 1024)
            throw new InvalidDataException("玩家组件列表范围无效。");

        byte[] elements = Read(budget, Offset(items, player.ArrayElementsOffset), count * sizeof(ulong));
        var componentAddresses = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var statisticTypes = (includeStatistics ? current.PlayerStatistics ?? [] : [])
            .Select(field => field.Declaration.DeclaringType).ToHashSet(StringComparer.Ordinal);
        ulong component = 0;
        ulong componentClass = 0;
        for (int i = 0; i < count; i++)
        {
            ulong candidate = BitConverter.ToUInt64(elements, i * sizeof(ulong));
            if (candidate == 0) continue;
            ulong typeAddress = Pointer(budget, candidate);
            string type = ClassName(budget, typeAddress, player);
            if (statisticTypes.Contains(type) && !componentAddresses.TryAdd(type, candidate))
                componentAddresses[type] = 0;
            if (type != player.ComponentType) continue;
            if (component != 0) throw new InvalidDataException("玩家货币组件有多个候选。");
            component = candidate;
            componentClass = typeAddress;
        }
        string owner = Opaque($"actor:{actor}");
        var reads = new List<Il2CppCurrencyRead>();
        var kinds = new HashSet<ulong>();
        var walletObjects = new HashSet<ulong>();
        var applications = new Dictionary<string, ScalarApplication>(StringComparer.Ordinal);
        Godot4MemoryGuard[] playerContext =
        [
            Reference(checked(assembly.Address + player.ClassSlotRva), actorClass),
            Reference(Offset(actorClass, player.StaticFieldsOffset), statics),
            Reference(Offset(statics, player.CurrentActorOffset), actor),
            Reference(actor, actorClass),
            Reference(Offset(actor, player.ComponentListOffset), list),
            Reference(Offset(list, player.ListItemsOffset), items),
            new(Offset(list, player.ListSizeOffset), BitConverter.GetBytes(count)),
            new(Offset(items, player.ArrayElementsOffset), elements)
        ];
        foreach (var field in component == 0 ? [] : current.Fields)
        {
            ulong link = Offset(component, field.ComponentOffset);
            if (budget.Raw(link, sizeof(ulong)) is not { } reference) continue;
            ulong stat = BitConverter.ToUInt64(reference);
            if (stat == 0) continue;
            if (!BoundedReader.Pointer(stat)) throw new InvalidDataException("货币对象引用无效。");
            ulong kind = Pointer(budget, Offset(stat, currency.KindOffset));
            ulong statClass = Pointer(budget, stat);
            ulong kindClass = Pointer(budget, kind);
            if (ClassName(budget, statClass, player) != currency.ObjectType
                || Pointer(budget, Offset(stat, currency.OwnerOffset)) != actor
                || ClassName(budget, kindClass, player) != currency.KindType || !kinds.Add(kind))
                throw new InvalidDataException("货币存储类型或玩家归属待核对。");
            walletObjects.Add(stat);

            if (ReadScalar(budget, stat, field.Kind, currency.BaseValueOffset, currency.HasCacheOffset,
                currency.CachedValueOffset, currency.AllowCachedMirrorApply) is not { } scalar) continue;
            string value = Numbers.Format(scalar.Value, field.Kind);
            bool authoritative = currency.AllowUncachedBaseApply && scalar.Authoritative;
            string fingerprint = Opaque($"stat:{stat}:kind:{kind}");
            // A validated redundant cache does not change which authoritative storage this row edits.
            string binding = authoritative && currency.AllowCachedMirrorApply
                ? fingerprint : Opaque($"stat:{stat}:kind:{kind}:cache:{scalar.Flag}");
            reads.Add(new(field.Declaration.Index, field.Kind, field.Id, owner, binding, value));
            if (!authoritative) continue;

            Godot4MemoryGuard[] context =
            [
                ..playerContext,
                Reference(component, componentClass),
                Reference(link, stat),
                Reference(stat, statClass),
                Reference(Offset(stat, currency.OwnerOffset), actor),
                Reference(Offset(stat, currency.KindOffset), kind),
                Reference(kind, kindClass)
            ];
            var attribute = new EngineAttribute(field.Id, value, field.Kind.ToString()) { StorageBinding = binding };
            applications.Add(field.Id, Application(budget, scalar, attribute, owner, fingerprint, context, 0,
                double.MaxValue, includeClearedMirror && currency.AllowCachedMirrorApply));
        }
        var statistics = includeStatistics ? ReadStatistics(budget, current, actor, owner, playerContext, componentAddresses,
            walletObjects, includeClearedMirror) : [];
        if (Pointer(budget, checked(assembly.Address + player.ClassSlotRva)) != actorClass
            || Pointer(budget, Offset(actorClass, player.StaticFieldsOffset)) != statics
            || Pointer(budget, Offset(statics, player.CurrentActorOffset)) != actor
            || Pointer(budget, actor) != actorClass
            || Pointer(budget, Offset(actor, player.ComponentListOffset)) != list
            || Pointer(budget, Offset(list, player.ListItemsOffset)) != items
            || BitConverter.ToInt32(Read(budget, Offset(list, player.ListSizeOffset), sizeof(int))) != count
            || !elements.AsSpan().SequenceEqual(Read(budget, Offset(items, player.ArrayElementsOffset), elements.Length)))
            throw new InvalidDataException("读取期间玩家或组件引用发生变化。");
        foreach (var stat in statistics)
            if (stat.Application is { } application) applications.Add(stat.Field.Name, application);
        return new(new(source.ProcessId, source.StartTicks, current.MetadataSha256, current.BinarySha256, owner, true, reads),
            statistics.Select(stat => stat.Field).ToArray(), applications);
    }

    sealed record StatisticSample(ulong Object, EngineAttribute Field, ScalarApplication? Application);

    IReadOnlyList<StatisticSample> ReadStatistics(BoundedReader budget, Il2CppWalletLayout current,
        ulong actor, string owner, Godot4MemoryGuard[] playerContext, IReadOnlyDictionary<string, ulong> components,
        HashSet<ulong> walletObjects, bool includeClearedMirror)
    {
        var fields = new List<StatisticSample>();
        foreach (var field in current.PlayerStatistics ?? [])
        {
            if (!components.TryGetValue(field.Declaration.DeclaringType, out ulong component) || component == 0) continue;
            try
            {
                ulong componentClass = Pointer(budget, component);
                if (ClassName(budget, componentClass, current.Player) != field.Declaration.DeclaringType) continue;
                ulong link = Offset(component, field.ComponentOffset);
                ulong stat = Pointer(budget, link);
                ulong statClass = Pointer(budget, stat);
                ulong ownerLink = Offset(stat, field.OwnerOffset);
                if (walletObjects.Contains(stat) || ClassName(budget, statClass, current.Player) != field.StatType
                    || Pointer(budget, ownerLink) != actor)
                    continue;

                if (ReadScalar(budget, stat, field.Kind, field.BaseValueOffset, field.HasCacheOffset,
                    field.CachedValueOffset, field.Application?.AllowCachedMirrorApply == true) is not { } scalar) continue;
                byte[] raw = scalar.Value;
                byte? effective = null;
                if (field.EffectiveCache is { } cache)
                {
                    effective = Read(budget, Offset(stat, cache.HasCacheOffset), 1)[0];
                    if (effective > 1) continue;
                    if (effective == 1) raw = Read(budget, Offset(stat, cache.CachedValueOffset), raw.Length);
                    if (Read(budget, Offset(stat, cache.HasCacheOffset), 1)[0] != effective) continue;
                }

                string value = Numbers.Format(raw, field.Kind);
                if (Pointer(budget, link) != stat || Pointer(budget, ownerLink) != actor
                    || Pointer(budget, stat) != statClass || Pointer(budget, component) != componentClass
                    || Read(budget, scalar.FlagAddress, 1)[0] != scalar.Flag
                    || value is "NaN" or "Infinity" or "-Infinity")
                    continue;

                bool tentative = field.CalculationRole == "unknown";
                bool authoritative = field.Application != null && scalar.Authoritative;
                string identity = $"stat:{stat}:component:{component}:class:{statClass}";
                string fingerprint = Opaque(identity);
                string binding = authoritative ? fingerprint : Opaque($"{identity}:cache:{scalar.Flag}:{effective}");
                var attribute = new EngineAttribute(field.Id, value, field.Kind.ToString(), tentative ? "推测：" + field.Label : field.Label,
                    Note: tentative ? "存储和玩家归属已核对，属性含义待核对" : "已核对当前玩家的状态组件与存储",
                    SourceName: field.Declaration.DeclaringType + "." + field.Declaration.Name,
                    Meaning: new(field.ConceptId, field.CalculationRole, "unknown", ["attributes"], tentative ? "unknown" : "adapter_contract"),
                    EvidenceRank: tentative ? 0 : 1, WriteUnavailableReason: "状态读数已确认 · 应用路径待验证", CanLock: false)
                    { StorageBinding = binding };

                ScalarApplication? application = null;
                if (authoritative && field.Application is { } bounds)
                {
                    Godot4MemoryGuard[] context =
                    [
                        ..playerContext, Reference(component, componentClass), Reference(link, stat),
                        Reference(stat, statClass), Reference(ownerLink, actor)
                    ];
                    application = Application(budget, scalar, attribute, owner, fingerprint, context,
                        bounds.Minimum, bounds.Maximum, includeClearedMirror && bounds.AllowCachedMirrorApply,
                        integerOnly: field.CalculationRole == "quantity") with { HasEffectiveCache = field.EffectiveCache != null };
                }
                fields.Add(new(stat, attribute, application));
            }
            catch (InvalidDataException) { }
            catch (TimeoutException) { break; }
        }
        return fields.GroupBy(field => field.Object).Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    static ScalarSample? ReadScalar(BoundedReader budget, ulong stat, NumberKind kind, int baseOffset, int flagOffset,
        int cacheOffset, bool verifyMirror)
    {
        ulong baseAddress = Offset(stat, baseOffset), flagAddress = Offset(stat, flagOffset), cacheAddress = Offset(stat, cacheOffset);
        if (budget.Raw(flagAddress, 1) is not { } marker) return null;
        byte flag = marker[0];
        if (flag > 1) throw new InvalidDataException("数值缓存标记无效。");
        if (budget.Raw(flag == 1 ? cacheAddress : baseAddress, Numbers.Size(kind)) is not { } raw) return null;
        var baseBytes = flag == 0 ? raw : verifyMirror ? budget.Raw(baseAddress, raw.Length) : null;
        return new(baseAddress, flagAddress, cacheAddress, flag, raw, baseBytes);
    }

    static ScalarApplication Application(BoundedReader budget, ScalarSample sample, EngineAttribute field, string owner,
        string fingerprint, Godot4MemoryGuard[] guards, double minimum, double maximum, bool includeClearedMirror,
        bool integerOnly = false)
    {
        var baseBytes = sample.BaseBytes ?? throw new InvalidDataException("待应用的基础值不可读。");
        Godot4TrialTarget scalar = new(owner, fingerprint,
            new(sample.BaseAddress, baseBytes, field, ContextGuards: [..guards, new(sample.FlagAddress, [0])]),
            minimum, maximum, integerOnly);
        Godot4TrialTarget? flag = null;
        if (sample.Flag == 1 || includeClearedMirror && budget.Raw(sample.CacheAddress, baseBytes.Length) is { } inactive
            && inactive.AsSpan().SequenceEqual(baseBytes))
        {
            var cacheFlag = new EngineAttribute(field.Name, sample.Flag == 1 ? "true" : "false", "Bool");
            flag = new(owner, fingerprint, new(sample.FlagAddress, [sample.Flag], cacheFlag,
                ContextGuards: [..guards, new(sample.BaseAddress, baseBytes), new(sample.CacheAddress, sample.Value)]), 0, 1);
        }
        return new(scalar, flag);
    }

    static Godot4MemoryGuard Reference(ulong location, ulong value) => new(location, BitConverter.GetBytes(value));
    string Opaque(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session + value)));
    static string ClassName(BoundedReader budget, ulong type, Il2CppPlayerLayout layout)
    {
        // IL2CPP stores UTF-8 names in string tables; their addresses need not be object-aligned.
        string name = Identifier(budget, Address(budget, Offset(type, layout.ClassNameOffset)));
        ulong space = Address(budget, Offset(type, layout.ClassNamespaceOffset));
        return space == 0 ? name : Identifier(budget, space) + "." + name;
    }
    static string Identifier(BoundedReader budget, ulong address)
    {
        var bytes = Read(budget, address, Math.Min(224, 4096 - (int)(address % 4096)));
        int end = Array.IndexOf(bytes, (byte)0);
        if (end < 0) throw new InvalidDataException("类型名称超出读取范围。");
        try { return IdentifierEncoding.GetString(bytes, 0, end); }
        catch (DecoderFallbackException) { throw new InvalidDataException("类型名称编码无效。"); }
    }
    static ulong Pointer(BoundedReader budget, ulong address)
    {
        ulong value = Address(budget, address);
        return BoundedReader.Pointer(value) ? value : throw new InvalidDataException("对象引用尚不可读。");
    }
    static ulong Address(BoundedReader budget, ulong address) => BitConverter.ToUInt64(Read(budget, address, sizeof(ulong)));
    static ulong Offset(ulong address, int offset) => checked(address + (uint)offset);
    static byte[] Read(BoundedReader budget, ulong address, int count) =>
        budget.Raw(address, count) ?? throw new InvalidDataException("IL2CPP 对象读取中断。");

    public EngineSnapshot Recover(EngineRequest request, BoundedReader budget, long ticks, Exception error) =>
        Unavailable(request, budget, ticks, error.Message);

    EngineSnapshot Unavailable(EngineRequest request, BoundedReader budget, long ticks, string reason, bool retry = false,
        IReadOnlyList<EngineFieldNameHint>? hints = null) =>
        new(request.ProcessId, ticks, reason, Engine, "", [], budget.Bytes, budget.Watch.Elapsed.TotalMilliseconds, false,
            WriteResult: request.Write != null ? new(false, false, reason) : null, GenericReadOnly: true,
            LockStatus: request.Lock != null || locks.Status.Entries?.Count > 0 ? locks.Stop(reason) : null,
            ReadRetryAvailable: retry, FieldNameHints: hints);

    public void Dispose() => locks.Dispose();
}
