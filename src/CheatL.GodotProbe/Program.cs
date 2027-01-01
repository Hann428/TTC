// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using CheatL.Core;
using CheatL.GodotProbe;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.InputEncoding = new System.Text.UTF8Encoding(false);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
if (ProbeCommands.TryRun(args, json)) return;
#if CHEATL_DEVELOPMENT_ADAPTERS
using var session = Environment.GetEnvironmentVariable("CHEATL_GENERIC_ONLY") == "1"
    ? new ProbeSession([ProbeSession.UnityIl2Cpp, ProbeSession.UnityGeneric, ProbeSession.Godot3, ProbeSession.EmbeddedLua546,
        ProbeSession.Unreal427, ProbeSession.GameMaker, ProbeSession.DotNetClr, ProbeSession.NativePe,
        new("godot4", _ => true, () => new Godot4AdapterSession(useGameRules: false))])
    : new ProbeSession();
#else
using var session = new ProbeSession();
#endif
AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { session.StopBestEffort(400); } catch { } };
Console.CancelKeyPress += (_, _) => { try { session.StopBestEffort(400); } catch { } };
while (Console.ReadLine() is { } line)
{
    EngineSnapshot snapshot;
    EngineRequest? request = null;
    try
    {
        request = JsonSerializer.Deserialize<EngineRequest>(line, json) ?? throw new InvalidDataException("请求为空。");
        using var source = new NativeMemorySource(request.ProcessId);
        snapshot = session.Handle(source, request);
    }
    catch (Exception ex)
    {
        if (request?.ObservationBatch == null) { try { session.Stop(); } catch { } }
        snapshot = new(request?.ProcessId ?? 0, 0, ex.Message, "引擎读取适配", "", [], 0, 0, false,
            WriteResult: request?.Write != null ? new(false, false, ex.Message + "；没有写入。") : null,
            ItemResult: request?.ChangeItemQuantity is { } item ? new(item.RequestId, false, 0, null, false, ex.Message) : null);
    }
    Console.WriteLine(JsonSerializer.Serialize(snapshot, json));
}
