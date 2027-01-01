// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using CheatL.Core;
namespace CheatL.GodotProbe;

static class ProbeCommands
{
    public static bool TryRun(string[] args, JsonSerializerOptions json)
    {
        if (args.Length > 0 && args[0] == StaticEngineProtocol.Command)
        {
            try
            {
                if (args.Length != 2 || !StaticEngineProtocol.IsExecutablePath(args[1]))
                    throw new ArgumentException("静态识别仅接受一个本机可执行文件路径。");
                Console.WriteLine(StaticEngineProtocol.Encode(StaticEngineInspection.Inspect(args[1])));
            }
            catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException
                or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or OverflowException)
            {
                Console.Error.WriteLine("静态识别无法完成。");
                Environment.ExitCode = 1;
            }
            return true;
        }
#if CHEATL_DEVELOPMENT_ADAPTERS
        if (DevelopmentProbeAdapters.TryRun(args, json)) return true;
#endif
        if (args.Length == 2 && args[0] == "--inspect-godot4-pack")
        {
            try
            {
                var profile = Godot4Profile.Load(args[1]);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    profile.Version,
                    Packaging = profile.Embedded ? "windows-exe" : "sidecar",
                    profile.Pack.Format,
                    profile.Pack.Major,
                    profile.Pack.Minor,
                    profile.Pack.Patch,
                    Entries = profile.Pack.Entries.Count,
                    Scripts = profile.Pack.Entries.Count(e => e.Path.EndsWith(".gdc", StringComparison.Ordinal)),
                    SingletonScripts = profile.AutoloadScripts.Count,
                    Note = "只读文件元数据；未打开游戏进程，不代表实机属性识别成功"
                }, json));
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            return true;
        }
        if (args.Length == 2 && args[0] == "--inspect-godot-pack-index")
        {
            try { InspectPackIndex(args[1], json); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            return true;
        }
        if (args.Length is 2 or 3 && args[0] == "--standalone-bridge" && int.TryParse(args[1], out int bridgePid) && bridgePid > 0)
        {
            string? specPath = args.Length == 3 ? args[2] : null;
            RunStandaloneBridge(bridgePid, specPath, json);
            return true;
        }

        return false;
    }

    sealed record StandaloneBridgeCommand(string? Action, string? Id, string? Field, string? Type, string? Value);

    /// <summary>
    /// Guarded stdin/stdout JSON bridge for Scheme B standalone portable mini trainers.
    /// Drives BOTH ProbeSession (dynamic Godot/Unity/Unreal/NativePE reflected fields) AND
    /// ThirdPartyPatchRuntime (FLiNG multi-site switches, chained-cave numeric inputs, and .CT AA scripts)
    /// detached from main TTC with full guards and 100% lossless restore on exit.
    /// </summary>
    static void RunStandaloneBridge(int pid, string? specPath, JsonSerializerOptions json)
    {
        using var session = new ProbeSession();
        NativeMemorySource? source = null;
        using var tpRuntime = new CheatL.Core.ThirdParty.ThirdPartyPatchRuntime();
        var thirdPartyById = LoadStandaloneThirdPartyEntries(specPath);
        var activeLocks = new Dictionary<string, (string Identity, string Field, string Type)>(StringComparer.Ordinal);
        EngineSnapshot? latest = null;
        var gate = new object();
        using var stopCts = new CancellationTokenSource();

        EngineSnapshot RefreshSnapshot(bool rediscover = false)
        {
            lock (gate)
            {
                latest = session.Handle(source!, new EngineRequest(pid, Rediscover: rediscover));
                return latest;
            }
        }

        try
        {
            source = new NativeMemorySource(pid);
            RefreshSnapshot(rediscover: true);
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, ready = true, pid, players = latest?.Players.Count ?? 0 }, json));
            Console.Out.Flush();
        }
        catch (Exception ex)
        {
            source?.Dispose();
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, message = ex.Message }, json));
            Console.Out.Flush();
            return;
        }
        using var ownedSource = source;

        int cleanupRan = 0;
        void EmergencyCleanup()
        {
            if (Interlocked.Exchange(ref cleanupRan, 1) != 0) return;
            try { stopCts.Cancel(); } catch { }
            try { tpRuntime.RestoreAll(source); } catch { }
            try { session.StopBestEffort(400); } catch { }
        }
        EventHandler onProcessExit = (_, _) => EmergencyCleanup();
        ConsoleCancelEventHandler onCancel = (_, _) => EmergencyCleanup();
        AppDomain.CurrentDomain.ProcessExit += onProcessExit;
        Console.CancelKeyPress += onCancel;

        // Background 40ms lock pulse loop while any field lock is active
        CancellationToken stopToken = stopCts.Token;
        var pulseTask = Task.Run(async () =>
        {
            while (!stopToken.IsCancellationRequested && source.IsAlive)
            {
                bool hasLocks;
                lock (gate) hasLocks = !stopToken.IsCancellationRequested && activeLocks.Count > 0;
                if (hasLocks)
                {
                    try
                    {
                        lock (gate)
                        {
                            if (!stopToken.IsCancellationRequested && activeLocks.Count > 0 && source.IsAlive)
                                latest = session.Handle(source, new EngineRequest(pid, Lock: new EngineLockRequest("pulse"), LockPulseOnly: true));
                        }
                    }
                    catch { }
                }
                try { await Task.Delay(40, stopToken); }
                catch (OperationCanceledException) { break; }
            }
        });

        try
        {
            while (Console.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                StandaloneBridgeCommand? cmd;
                try { cmd = JsonSerializer.Deserialize<StandaloneBridgeCommand>(line, json); }
                catch { continue; }
                if (cmd == null) continue;

                string act = (cmd.Action ?? "").Trim().ToLowerInvariant();
                if (act == "quit") break;

                if (act == "tp_enable" && !string.IsNullOrWhiteSpace(cmd.Id))
                {
                    string id = cmd.Id!;
                    if (!thirdPartyById.TryGetValue(id, out var tpEntry))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, id, message = "trainer-spec.json 中未找到该三方补丁定义" }, json));
                        Console.Out.Flush();
                        continue;
                    }
                    try
                    {
                        string reply;
                        lock (gate)
                        {
                            var res = tpRuntime.Enable(source, tpEntry);
                            reply = JsonSerializer.Serialize(new { ok = res.Success, id, active = res.Active, message = res.Message }, json);
                        }
                        Console.WriteLine(reply);
                        Console.Out.Flush();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, id, message = ex.Message }, json));
                        Console.Out.Flush();
                    }
                    continue;
                }

                if (act == "tp_disable" && !string.IsNullOrWhiteSpace(cmd.Id))
                {
                    string id = cmd.Id!;
                    try
                    {
                        string reply;
                        lock (gate)
                        {
                            var res = tpRuntime.Disable(source, id);
                            reply = JsonSerializer.Serialize(new { ok = res.Success, id, active = res.Active, message = res.Message }, json);
                        }
                        Console.WriteLine(reply);
                        Console.Out.Flush();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, id, message = ex.Message }, json));
                        Console.Out.Flush();
                    }
                    continue;
                }

                if (act == "tp_cave_input" && !string.IsNullOrWhiteSpace(cmd.Id))
                {
                    string id = cmd.Id!;
                    if (!thirdPartyById.TryGetValue(id, out var tpEntry))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, id, message = "trainer-spec.json 中未找到该联锁洞定义" }, json));
                        Console.Out.Flush();
                        continue;
                    }
                    try
                    {
                        string valText = string.IsNullOrWhiteSpace(cmd.Value) ? tpEntry.DefaultValue : cmd.Value!.Trim();
                        string reply;
                        lock (gate)
                        {
                            var res = tpRuntime.ApplyCaveInputValue(source, tpEntry, valText);
                            reply = JsonSerializer.Serialize(new { ok = res.Success, id, active = res.Active, message = res.Message }, json);
                        }
                        Console.WriteLine(reply);
                        Console.Out.Flush();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, id, message = ex.Message }, json));
                        Console.Out.Flush();
                    }
                    continue;
                }

                if (act == "tp_restore_all")
                {
                    try
                    {
                        int restored;
                        lock (gate) restored = tpRuntime.RestoreAll(source);
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, restored, message = $"已无损还原 {restored} 项补丁/联锁洞" }, json));
                        Console.Out.Flush();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, message = ex.Message }, json));
                        Console.Out.Flush();
                    }
                    continue;
                }

                if (act == "lock" && !string.IsNullOrWhiteSpace(cmd.Field))
                {
                    string fieldName = cmd.Field!;
                    string targetVal = cmd.Value ?? "";
                    try
                    {
                        EngineSnapshot snap;
                        lock (gate) snap = latest ?? RefreshSnapshot();
                        var match = FindField(snap, fieldName);
                        if (match == null)
                        {
                            snap = RefreshSnapshot(rediscover: false);
                            match = FindField(snap, fieldName);
                        }
                        if (match == null)
                        {
                            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, field = fieldName, message = "未找到匹配的动态引擎字段" }, json));
                            Console.Out.Flush();
                            continue;
                        }

                        var (player, attr) = match.Value;
                        var writeReq = new EngineWriteRequest(
                            StartTicks: snap.StartTicks,
                            Identity: player.Identity,
                            Field: attr.Name,
                            Type: string.IsNullOrWhiteSpace(cmd.Type) ? attr.Type : cmd.Type!,
                            ExpectedValue: attr.Value,
                            NewValue: targetVal,
                            GamePaused: false,
                            UserInitiated: true)
                        {
                            StorageBinding = attr.StorageBinding
                        };

                        EngineSnapshot res;
                        bool ok;
                        string msg;
                        lock (gate)
                        {
                            bool isSwitch = attr.Type == "Bool" && attr.CanLock == false;
                            if (isSwitch)
                            {
                                res = session.Handle(source, new EngineRequest(pid, Write: writeReq));
                                latest = res;
                                ok = res.WriteResult?.ReadBackMatches == true;
                                msg = res.WriteResult?.Message ?? "开关写入失败";
                            }
                            else
                            {
                                // Perform prerequisite PreparingLock trial write so Godot4LockSession registers the verified target first.
                                var prepReq = writeReq with { PreparingLock = true };
                                var prepRes = session.Handle(source, new EngineRequest(pid, Write: prepReq));
                                latest = prepRes;
                                if (prepRes.WriteResult?.ReadBackMatches != true)
                                {
                                    res = prepRes;
                                    ok = false;
                                    msg = prepRes.WriteResult?.Message ?? "锁定前试写回读未通过";
                                }
                                else
                                {
                                    var lockWriteReq = writeReq with
                                    {
                                        ExpectedValue = prepRes.WriteResult.ObservedValue ?? writeReq.NewValue
                                    };
                                    res = session.Handle(source, new EngineRequest(pid, Lock: new EngineLockRequest("enable", lockWriteReq, player.Identity, attr.Name)));
                                    latest = res;
                                    ok = res.LockStatus?.Entries?.Any(e =>
                                        e.Active
                                        && string.Equals(e.Identity, player.Identity, StringComparison.Ordinal)
                                        && string.Equals(e.Field, attr.Name, StringComparison.Ordinal)) == true;
                                    if (ok)
                                        activeLocks[fieldName] = (player.Identity, attr.Name, attr.Type);
                                    msg = res.LockStatus?.Message ?? (ok ? "已启用锁定" : "未能启用锁定");
                                }
                            }
                        }
                        Console.WriteLine(JsonSerializer.Serialize(new { ok, field = fieldName, message = msg }, json));
                        Console.Out.Flush();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, field = fieldName, message = ex.Message }, json));
                        Console.Out.Flush();
                    }
                }
                else if (act == "unlock" && !string.IsNullOrWhiteSpace(cmd.Field))
                {
                    string fieldName = cmd.Field!;
                    try
                    {
                        bool ok = false;
                        string msg = "未找到活动锁定或开关字段";
                        lock (gate)
                        {
                            if (activeLocks.Remove(fieldName, out var locked))
                            {
                                latest = session.Handle(source, new EngineRequest(pid, Lock: new EngineLockRequest("disable", Identity: locked.Identity, Field: locked.Field)));
                                bool stillActive = latest.LockStatus?.Entries?.Any(e =>
                                    e.Active
                                    && string.Equals(e.Identity, locked.Identity, StringComparison.Ordinal)
                                    && string.Equals(e.Field, locked.Field, StringComparison.Ordinal)) == true;
                                ok = !stillActive;
                                msg = latest.LockStatus?.Message ?? (ok ? "已解除" : "解除锁定失败");
                            }
                            else if (latest != null && FindField(latest, fieldName) is var (player, attr) && attr.Type == "Bool")
                            {
                                var offReq = new EngineWriteRequest(latest.StartTicks, player.Identity, attr.Name, attr.Type, attr.Value, "false", false, true)
                                { StorageBinding = attr.StorageBinding };
                                latest = session.Handle(source, new EngineRequest(pid, Write: offReq));
                                ok = latest.WriteResult?.ReadBackMatches == true;
                                msg = latest.WriteResult?.Message ?? (ok ? "已关闭" : "关闭开关失败");
                            }
                        }
                        Console.WriteLine(JsonSerializer.Serialize(new { ok, field = fieldName, message = msg }, json));
                        Console.Out.Flush();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, field = fieldName, message = ex.Message }, json));
                        Console.Out.Flush();
                    }
                }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
            Console.CancelKeyPress -= onCancel;
            stopCts.Cancel();
            try { pulseTask.Wait(); } catch { }
            if (Interlocked.Exchange(ref cleanupRan, 1) == 0)
            {
                try
                {
                    lock (gate)
                    {
                        try { tpRuntime.RestoreAll(source); } catch { }
                        if (source.IsAlive && activeLocks.Count > 0)
                            session.Handle(source, new EngineRequest(pid, Lock: new EngineLockRequest("disable")));
                        activeLocks.Clear();
                        session.Stop();
                    }
                }
                catch { }
            }
        }
    }

    static Dictionary<string, CheatL.Core.ThirdParty.ThirdPartyTrainerEntry> LoadStandaloneThirdPartyEntries(string? specPath)
    {
        var map = new Dictionary<string, CheatL.Core.ThirdParty.ThirdPartyTrainerEntry>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(specPath)) candidates.Add(specPath);
        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "trainer-spec.json"));
        string? parentDir = Directory.GetParent(baseDir.TrimEnd('\\', '/'))?.FullName;
        if (!string.IsNullOrEmpty(parentDir))
            candidates.Add(Path.Combine(parentDir, "trainer-spec.json"));

        var readOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var spec = JsonSerializer.Deserialize<CheatL.Core.Standalone.StandaloneTrainerSpec>(File.ReadAllText(path), readOpts);
                if (spec?.Entries == null) continue;
                foreach (var e in spec.Entries)
                {
                    if (e.ThirdPartyEntry != null)
                        map[e.Id] = e.ThirdPartyEntry;
                }
                break;
            }
            catch { }
        }
        return map;
    }

    static (EnginePlayer Player, EngineAttribute Field)? FindField(EngineSnapshot snap, string fieldName)
    {
        foreach (var p in snap.Players)
        {
            foreach (var f in p.Fields)
            {
                if (f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                    return (p, f);
            }
        }
        return null;
    }

    static void InspectPackIndex(string input, JsonSerializerOptions json)
    {
        using var file = File.OpenRead(input);
        using var signature = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        bool direct = Path.GetExtension(input).Equals(".pck", StringComparison.OrdinalIgnoreCase)
            || file.Length >= sizeof(uint) && signature.ReadUInt32() == GodotPackLocation.Magic;
        var location = direct ? null : GodotPackLocation.LocatePackage(input, file);
        if (!direct && location == null)
            throw new InvalidDataException("未发现版本头有效的同名或 EXE 内嵌 PCK。");
        using var sidecar = location is { Embedded: null } package ? File.OpenRead(package.Path) : null;
        var index = GodotPackIndex.Read(sidecar ?? file, new(), location?.Embedded);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Version = $"{index.Major}.{index.Minor}.{index.Patch}",
            Packaging = direct ? "explicit-pck" : location?.Embedded != null ? "windows-exe" : "sidecar",
            index.Format,
            Entries = index.Entries.Count,
            EncryptedEntries = index.Entries.Count(entry => entry.Encrypted),
            Scripts = index.Entries.Count(entry => entry.Path.EndsWith(".gdc", StringComparison.Ordinal)
                || entry.Path.EndsWith(".gd", StringComparison.Ordinal)),
            Note = "仅识别资源包目录及声明版本 · 未读取进程或推断存储布局"
        }, json));
    }
}
