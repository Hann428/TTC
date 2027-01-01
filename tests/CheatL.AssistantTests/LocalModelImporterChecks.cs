// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Assistant;

namespace CheatL.AssistantTests;

internal static class LocalModelImporterChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "cheatl-model-importer-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 1. Valid GGUF v3 header + tier inference
            string gguf3b = Path.Combine(root, "cheatl-qwen25-3b-sftv96-q10-q4_K_M.gguf");
            WriteDummyGguf(gguf3b, version: 3, sizeBytes: 128);
            var r3 = LocalModelImporter.InspectGguf(gguf3b);
            check(r3.IsValid && r3.GgufVersion == 3 && r3.InferredTier == LocalAiTier.Light3B,
                "v288: InspectGguf accepts valid GGUF v3 and infers 3B tier");

            string gguf7b = Path.Combine(root, "cheatl-qwen25-7b-sftv96-dpo-q28-q4_K_M.gguf");
            WriteDummyGguf(gguf7b, version: 2, sizeBytes: 128);
            var r7 = LocalModelImporter.InspectGguf(gguf7b);
            check(r7.IsValid && r7.GgufVersion == 2 && r7.InferredTier == LocalAiTier.Enhanced7B,
                "v288: InspectGguf accepts valid GGUF v2 and infers 7B tier");

            // 2. Rejects bad magic, unsupported version, tiny file, missing file, UNC path
            string badMagic = Path.Combine(root, "not-gguf.gguf");
            File.WriteAllBytes(badMagic, new byte[128]);
            check(!LocalModelImporter.InspectGguf(badMagic).IsValid && LocalModelImporter.InspectGguf(badMagic).ErrorCode == "invalid_magic",
                "v288: InspectGguf rejects invalid magic header");

            string badVer = Path.Combine(root, "bad-ver.gguf");
            WriteDummyGguf(badVer, version: 99, sizeBytes: 128);
            check(!LocalModelImporter.InspectGguf(badVer).IsValid && LocalModelImporter.InspectGguf(badVer).ErrorCode == "unsupported_version",
                "v288: InspectGguf rejects unsupported GGUF version");

            string tiny = Path.Combine(root, "tiny.gguf");
            File.WriteAllBytes(tiny, "GGUF"u8.ToArray());
            check(!LocalModelImporter.InspectGguf(tiny).IsValid && LocalModelImporter.InspectGguf(tiny).ErrorCode == "file_too_small",
                "v288: InspectGguf rejects too-small file");

            check(!LocalModelImporter.InspectGguf(@"\\remote-server\share\model.gguf").IsValid
                && LocalModelImporter.InspectGguf(@"\\remote-server\share\model.gguf").ErrorCode == "network_path_rejected",
                "v288: InspectGguf rejects UNC network path");

            // 3. Canonical Modelfile generation preserves ChatML template, stop tokens, num_ctx, escaped path
            string mf = LocalModelImporter.BuildCanonicalModelfile(gguf3b, LocalAiTier.Light3B);
            check(mf.Contains("FROM \"", StringComparison.Ordinal)
                && mf.Contains("TEMPLATE \"\"\"", StringComparison.Ordinal)
                && mf.Contains("<|im_start|>", StringComparison.Ordinal)
                && mf.Contains("PARAMETER stop \"<|im_end|>\"", StringComparison.Ordinal)
                && mf.Contains("PARAMETER stop \"<|endoftext|>\"", StringComparison.Ordinal)
                && mf.Contains("PARAMETER num_ctx 4096", StringComparison.Ordinal),
                "v288: BuildCanonicalModelfile emits canonical Qwen2.5 ChatML template and stops");

            // 4. ImportGgufAsync enforces loopback host, valid tier, and handles synthetic CLI cleanly
            var badHost = await LocalModelImporter.ImportGgufAsync(
                gguf3b, LocalAiTier.Light3B,
                ollamaExecutableOverride: Environment.ProcessPath,
                ollamaHostOverride: "192.168.1.50:11434");
            check(!badHost.Succeeded && badHost.ErrorCode == "non_loopback_host",
                "v288: ImportGgufAsync rejects non-loopback OLLAMA_HOST");

            var badTier = await LocalModelImporter.ImportGgufAsync(gguf3b, LocalAiTier.ZeroModelT0);
            check(!badTier.Succeeded && badTier.ErrorCode == "invalid_tier",
                "v288: ImportGgufAsync rejects ZeroModelT0");

            var missingExe = await LocalModelImporter.ImportGgufAsync(
                gguf3b, LocalAiTier.Light3B,
                ollamaExecutableOverride: Path.Combine(root, "no-such-ollama.exe"));
            check(!missingExe.Succeeded && missingExe.ErrorCode == "ollama_missing",
                "v288: ImportGgufAsync reports ollama_missing when executable is absent");

            // Synthetic stub batch script verifying offline env vars + clean temp Modelfile disposal
            string stubOk = Path.Combine(root, "fake-ollama-ok.cmd");
            string envDump = Path.Combine(root, "env-dump.txt");
            File.WriteAllText(stubOk,
                $"@echo off\r\n" +
                $"echo HOST=%OLLAMA_HOST% NOCLOUD=%OLLAMA_NO_CLOUD% NOREMOTE=%OLLAMA_CREATE_REMOTE% ARGS=%* > \"{envDump}\"\r\n" +
                $"echo transferring model data\r\n" +
                $"echo success\r\n" +
                $"exit /b 0\r\n",
                Encoding.ASCII);
            var progressLines = new List<string>();
            var simOk = await LocalModelImporter.ImportGgufAsync(
                gguf3b, LocalAiTier.Light3B,
                ollamaExecutableOverride: stubOk,
                ollamaHostOverride: "127.0.0.1:11435",
                onProgress: line => progressLines.Add(line));
            string dumped = File.Exists(envDump) ? File.ReadAllText(envDump) : "";
            check(simOk.Succeeded && simOk.ModelTag == LocalTrainerTranslator.Model
                && dumped.Contains("HOST=127.0.0.1:11435", StringComparison.Ordinal)
                && dumped.Contains("NOCLOUD=1", StringComparison.Ordinal)
                && dumped.Contains("NOREMOTE=0", StringComparison.Ordinal)
                && progressLines.Any(l => l.Contains("success", StringComparison.OrdinalIgnoreCase)),
                "v288: ImportGgufAsync passes offline loopback env vars and reports progress on synthetic stub");

            check(LocalModelImporter.OfficialModelHubUrl(LocalAiTier.Light3B, true) == LocalModelImporter.ModelScope3BUrl
                && LocalModelImporter.OfficialModelHubUrl(LocalAiTier.Light3B, false) == LocalModelImporter.HuggingFace3BUrl
                && LocalModelImporter.OfficialModelHubUrl(LocalAiTier.Enhanced7B, true) == LocalModelImporter.ModelScope7BUrl
                && LocalModelImporter.OfficialModelHubUrl(LocalAiTier.Enhanced7B, false) == LocalModelImporter.HuggingFace7BUrl
                && LocalModelImporter.BaiduNetdiskUrl.Contains("pwd=0428", StringComparison.Ordinal)
                && LocalModelImporter.QuarkNetdiskUrl.Contains("pwd=pe8Z", StringComparison.Ordinal),
                "v365: OfficialModelHubUrl and Baidu/Quark Netdisk URLs resolve cleanly");

            // v365: Truncated official GGUF (incomplete Netdisk download) must be rejected before ollama create
            string truncated3b = Path.Combine(root, LocalModelImporter.Official3BFileName);
            WriteDummyGguf(truncated3b, version: 3, sizeBytes: 4096);
            var truncInspect = LocalModelImporter.InspectGguf(truncated3b);
            check(!truncInspect.IsValid && truncInspect.ErrorCode == "incomplete_download",
                "v365: InspectGguf rejects truncated official 3B GGUF download");

            // v365: ResolveImportTier auto-aligns 7B filename even if UI combo defaulted to 3B
            var (resolved7b, adjusted7b) = LocalModelImporter.ResolveImportTier(r7, LocalAiTier.Light3B);
            var (resolved3b, adjusted3b) = LocalModelImporter.ResolveImportTier(r3, LocalAiTier.Enhanced7B);
            check(resolved7b == LocalAiTier.Enhanced7B && adjusted7b
                && resolved3b == LocalAiTier.Light3B && adjusted3b,
                "v365: ResolveImportTier auto-aligns 3B/7B GGUF to prevent mis-tagged Ollama import");

            // v365: ScanLocalGgufCandidates & ScanLocalPriorsCandidates find Netdisk-downloaded models & priors locally
            string netdiskDir = Path.Combine(root, "BaiduNetdiskDownload", "TTC-0.1.0");
            Directory.CreateDirectory(netdiskDir);
            string scanned3b = Path.Combine(netdiskDir, "custom-ttc-3b-q4_K_M.gguf");
            string scanned7b = Path.Combine(netdiskDir, "custom-ttc-7b-q4_K_M.gguf");
            string brokenDl = Path.Combine(netdiskDir, "broken.gguf");
            string priorsZip = Path.Combine(netdiskDir, "TTC-Optional-Priors-Pack-v87-4DB.zip");
            WriteDummyGguf(scanned3b, version: 3, sizeBytes: 512);
            WriteDummyGguf(scanned7b, version: 3, sizeBytes: 512);
            File.WriteAllText(brokenDl, "PARTIAL");
            File.WriteAllBytes(priorsZip, new byte[2048]);

            var scanned = LocalModelImporter.ScanLocalGgufCandidates([Path.Combine(root, "BaiduNetdiskDownload")]);
            var bestPerTier = LocalModelImporter.SelectBestPerTier(scanned);
            var scannedPriors = LocalModelImporter.ScanLocalPriorsCandidates([Path.Combine(root, "BaiduNetdiskDownload")]);
            check(bestPerTier.Count == 2
                && bestPerTier.Any(m => m.Tier == LocalAiTier.Light3B && m.FullPath == scanned3b)
                && bestPerTier.Any(m => m.Tier == LocalAiTier.Enhanced7B && m.FullPath == scanned7b)
                && scannedPriors.Count == 1 && scannedPriors[0] == priorsZip,
                "v365: ScanLocalGgufCandidates & ScanLocalPriorsCandidates auto-discover Netdisk-downloaded 3B/7B models and priors while skipping invalid files");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static void WriteDummyGguf(string path, uint version, int sizeBytes)
    {
        byte[] buf = new byte[Math.Max(64, sizeBytes)];
        Encoding.ASCII.GetBytes("GGUF", buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), version);
        File.WriteAllBytes(path, buf);
    }
}
