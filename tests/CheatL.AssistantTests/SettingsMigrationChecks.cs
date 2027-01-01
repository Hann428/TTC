using System.Text;
using System.Text.Json;
using CheatL.Assistant;

namespace CheatL.AssistantTests;

internal static class SettingsMigrationChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("CheatL-资料迁移-");
        try
        {
            string at(string file) => Path.Combine(root.FullName, file);
            var app = at("只读");
            var user = at("用户");
            var fallback = UserDataPaths.Resolve("", user, app, at("tmp"));
            check(Path.IsPathFullyQualified(fallback) && fallback.StartsWith(user, StringComparison.Ordinal),
                "empty LocalAppData uses absolute profile storage");
            check(UserDataPaths.Resolve(app, user, app, at("tmp")) == fallback,
                "installation cannot become user storage");
            check(UserDataPaths.Resolve(user, "", app, at("tmp")) == Path.Combine(user, "CheatL"),
                "existing user path remains stable");
            var path = at("配置.json");
            var store = new AiSettingsStore(path);
            check(!store.RecoverCorruptSettings() && store.Load() == null && !File.Exists(path),
                "clean startup does not create AI settings");
            const string v1 = """{"Version":1,"Endpoint":"https://example.invalid/v1","Model":"offline"}""";
            File.WriteAllText(path, v1, Encoding.UTF8);
            byte[] original = File.ReadAllBytes(path);
            check(!store.RecoverCorruptSettings() && store.Load() is { Model: "offline", Thinking: "default",
                Effort: "default", ParameterProtocol: "auto", WebSearch: false }, "v1 safe missing-field defaults");
            check(original.SequenceEqual(File.ReadAllBytes(path)), "v1 load alone does not migrate on disk");
            store.Select("legacy");
            check(File.ReadAllBytes(root.GetFiles("*.v1-*.bak").Single().FullName).SequenceEqual(original)
                  && store.ActiveId == "legacy", "first explicit v2 save retains exact v1 bytes");
            const string minimal = """{"Version":2,"Profiles":[{"Id":"p","Name":"one","Endpoint":"https://example.invalid/v1","Model":"offline"}]}""";
            File.WriteAllText(path, minimal);
            check(!store.RecoverCorruptSettings() && store.ActiveId == "p" && store.Load()?.Model == "offline",
                  "only one unambiguous active id inferred");
            const string future = """{"Version":99,"Unknown":true}""";
            File.WriteAllText(path, future);
            check(!store.RecoverCorruptSettings() && File.ReadAllText(path) == future, "future schema stays intact");
            foreach (var bytes in new byte[][] { "{"u8.ToArray(), "null"u8.ToArray(), [0xc0, 0x80],
                """{"Version":2,"Profiles":[null]}"""u8.ToArray(),
                """{"Version":2,"Profiles":[],"Profiles":[]}"""u8.ToArray() })
            {
                File.WriteAllBytes(path, bytes);
                check(store.RecoverCorruptSettings() && !File.Exists(path) && store.Load() == null
                    && root.GetFiles("配置.json.corrupt-*.bak").Any(f => File.ReadAllBytes(f.FullName).SequenceEqual(bytes)),
                    "corruption preserved byte-for-byte, defaults restored");
                check(!store.RecoverCorruptSettings(), "recovery is idempotent");
            }
            File.WriteAllBytes(path, new byte[262145]);
            check(!store.RecoverCorruptSettings() && new FileInfo(path).Length == 262145, "oversized settings preserved");
            string screenPath = at("screen-translation.json");
            var screen = new ScreenPreferencesStore(screenPath);
            string key = ScreenPreferencesStore.GameKey("synthetic-local");
            string old = JsonSerializer.Serialize(new { Version = 1, Games = new[] {
                new { GameKey = key, Region = new ScreenRegion(.1, .2, .4, .5) } } });
            File.WriteAllText(screenPath, old);
            check(!screen.RecoverCorruptSettings() && screen.Load(key) is { ProfileId: "", FontSize: 22, Width: 700,
                Mode: 0, Original: false, Shortcuts: null }, "old game-specific UI preference gets inert defaults");
            check(screen.Load(new string('f', 64)) == null, "layout never crosses game identity");
            screen.Save(screen.Load(key)! with { FontSize = 24 });
            check(screen.Load(key)?.FontSize == 24 && File.ReadAllText(root.GetFiles("*.json.bak.*").Single().FullName) == old,
                "layout migration retains old bytes");
            File.WriteAllText(screenPath, """{"Version":1,"Games": [null]}""");
            check(screen.RecoverCorruptSettings() && screen.Load(key) == null, "damaged layout resets after archive");
            File.WriteAllText(screenPath, future);
            check(!screen.RecoverCorruptSettings() && File.ReadAllText(screenPath) == future, "newer layout preserved");
        }
        finally { root.Delete(true); }
    }
}
