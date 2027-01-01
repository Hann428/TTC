// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using CheatL.Core.GamePacks;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.ReverseRecon;

/// <summary>
/// Strictly read-only, zero-execution detector for anti-cheat suites, PE packers/protectors,
/// Unity ACTk value encryption &amp; symbol obfuscation, IL2CPP metadata encryption, and encrypted/Oodle game archives.
/// Reuses <see cref="AntiCheatPreflight"/> for EAC/BattlEye rather than duplicating rules.
/// </summary>
public static class BinaryProtectionInspector
{
    const long MaxManagedDllBytes = 32L * 1024 * 1024;
    const uint Il2CppMetadataMagic = 0xFAB11BAFu;

    static readonly (string Token, string Product)[] KnownPackerSections =
    [
        (".vmp", "VMProtect"),
        ("vmp0", "VMProtect"),
        ("vmp1", "VMProtect"),
        ("vmp2", "VMProtect"),
        (".themida", "Themida / WinLicense"),
        (".winlice", "Themida / WinLicense"),
        (".enigma", "Enigma Protector"),
        ("enigma", "Enigma Protector"),
        ("upx0", "UPX"),
        ("upx1", "UPX"),
        ("upx2", "UPX"),
        (".aspack", "ASPack"),
        (".petite", "Petite"),
        (".mpress", "MPRESS"),
        (".obsidium", "Obsidium"),
        (".bind", "SteamStub DRM"),
        (".arch", "疑似 Denuvo / 商业防篡改区段"),
        (".denuvo", "Denuvo Anti-Tamper")
    ];

    static readonly (string PathOrModule, string Product)[] ExtendedAntiCheatSignals =
    [
        ("vgk.sys", "Riot Vanguard"),
        ("vgc.exe", "Riot Vanguard"),
        ("eaanticheat.gameservicelauncher.exe", "EA Javelin Anti-Cheat"),
        ("eaanticheat.installer.exe", "EA Javelin Anti-Cheat"),
        ("eaanticheat_x64.dll", "EA Javelin Anti-Cheat"),
        ("sguard64.exe", "ACE (AntiCheatExpert)"),
        ("sguardsvc64.exe", "ACE (AntiCheatExpert)"),
        ("anticheatexpert", "ACE (AntiCheatExpert)"),
        ("x3.xem", "XIGNCODE3"),
        ("xhunter1.sys", "XIGNCODE3"),
        ("gamemon.des", "nProtect GameGuard"),
        ("gamemon64.des", "nProtect GameGuard"),
        ("npggnt.des", "nProtect GameGuard"),
        ("atvi-randgrid_sr.sys", "RICOCHET Anti-Cheat"),
        ("denuvo-anti-cheat.dll", "Denuvo Anti-Cheat")
    ];

    public static IReadOnlyList<ProtectionFinding> InspectAll(
        string executablePath,
        string gameRoot,
        IReadOnlyList<ModuleInfo>? loadedModules = null,
        IReadOnlyList<BinarySectionSummary>? peSections = null)
    {
        var findings = new List<ProtectionFinding>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddUnique(ProtectionFinding f)
        {
            if (seen.Add($"{f.Category}:{f.Product}"))
                findings.Add(f);
        }

        // 1. Reuse existing AntiCheatPreflight for EAC / BattlEye
        var preflight = AntiCheatPreflight.Inspect(executablePath, loadedModules);
        foreach (var ev in preflight.Evidence)
        {
            var sev = ev.Kind.Contains("已加载", StringComparison.Ordinal)
                ? ProtectionSeverity.StrongBarrier
                : ProtectionSeverity.Advisory;
            AddUnique(new ProtectionFinding(
                "AntiCheat",
                ev.Product,
                sev,
                $"{ev.Kind}（{Path.GetFileName(ev.Location)}）",
                sev == ProtectionSeverity.StrongBarrier
                    ? "进程已加载反作弊模块，内存读写或补丁极可能受限；请仅在游戏官方允许的离线单机模式核对。"
                    : "安装目录存在反作弊组件（不代表当前进程已启用保护）；实机连接前请核对是否处于离线单机模式。"));
        }

        // 2. Extended Anti-Cheat & Oodle DLL signals in loaded modules and root directory
        if (loadedModules != null)
        {
            foreach (var mod in loadedModules.Take(512))
            {
                string low = Path.GetFileName(mod.Name).ToLowerInvariant();
                foreach (var (tok, prod) in ExtendedAntiCheatSignals)
                {
                    if (low == tok)
                    {
                        AddUnique(new ProtectionFinding(
                            "AntiCheat", prod, ProtectionSeverity.StrongBarrier,
                            $"进程已加载模块 {mod.Name}",
                            "检测到已加载的反作弊模块，读写与补丁能力受限，不提供绕过。"));
                    }
                }
            }
        }

        InspectGameRootSignals(gameRoot, executablePath, AddUnique);

        // 3. PE Section packers & high-entropy executable code detection
        if (peSections != null)
        {
            InspectPeSections(peSections, Path.GetFileName(executablePath), AddUnique);
        }

        // 4. Unity Managed (ACTk / Obfuscation) & IL2CPP global-metadata.dat encryption checks
        InspectUnitySecurity(gameRoot, executablePath, AddUnique);

        // 5. Unreal IoStore / Oodle & Godot encrypted PCK checks
        InspectArchiveBarriers(gameRoot, executablePath, AddUnique);

        return findings;
    }

    public static IReadOnlyList<ProtectionFinding> InspectPeSectionsOnly(
        IReadOnlyList<BinarySectionSummary> sections,
        string moduleName)
    {
        var list = new List<ProtectionFinding>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        InspectPeSections(sections, moduleName, f => { if (seen.Add($"{f.Category}:{f.Product}")) list.Add(f); });
        return list;
    }

    static void InspectPeSections(
        IReadOnlyList<BinarySectionSummary> sections,
        string moduleName,
        Action<ProtectionFinding> emit)
    {
        foreach (var sec in sections)
        {
            string sLow = sec.Name.TrimEnd('\0').ToLowerInvariant();
            foreach (var (tok, prod) in KnownPackerSections)
            {
                if (sLow.Contains(tok, StringComparison.Ordinal))
                {
                    var sev = prod.Contains("SteamStub", StringComparison.OrdinalIgnoreCase)
                        ? ProtectionSeverity.Advisory
                        : ProtectionSeverity.StrongBarrier;
                    emit(new ProtectionFinding(
                        "Packer", prod, sev,
                        $"{moduleName} 区段 {sec.Name}（熵值 {sec.ShannonEntropy:F2}）",
                        sev == ProtectionSeverity.StrongBarrier
                            ? "可执行文件含加壳/防篡改保护区段，静态反汇编与代码补丁可能失效；优先尝试活体类 CE 或存档。"
                            : "检测到 SteamStub 包装区段（常见正版 DRM），磁盘静态代码可能受外壳包裹，运行时内存中通常已解压。"));
                    break;
                }
            }

            if (sec.IsExecutable && sec.RawSize >= 4096 && sec.ShannonEntropy > 7.35)
            {
                emit(new ProtectionFinding(
                    "Packer", "高熵加密/加壳代码段", ProtectionSeverity.Advisory,
                    $"{moduleName} 可执行区段 {sec.Name} 熵值 {sec.ShannonEntropy:F2}（>7.35）",
                    "代码段呈高度压缩或加密特征（疑似加壳或防篡改），磁盘静态字符串 Xref 与 AOB 可能不完整。"));
            }
        }
    }

    static void InspectGameRootSignals(string gameRoot, string executablePath, Action<ProtectionFinding> emit)
    {
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot)) return;
        try
        {
            var dirsToCheck = new List<string> { gameRoot };
            string? exeDir = Path.GetDirectoryName(executablePath);
            if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir)
                && !exeDir.Equals(gameRoot, StringComparison.OrdinalIgnoreCase))
            {
                dirsToCheck.Add(exeDir);
            }

            foreach (string dir in dirsToCheck)
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir).Take(256))
                {
                    string nameLow = Path.GetFileName(entry).ToLowerInvariant();
                    foreach (var (tok, prod) in ExtendedAntiCheatSignals)
                    {
                        if (nameLow == tok || nameLow.StartsWith(tok, StringComparison.Ordinal))
                        {
                            emit(new ProtectionFinding(
                                "AntiCheat", prod, ProtectionSeverity.Advisory,
                                $"安装目录组件 {Path.GetFileName(entry)}",
                                "检测到反作弊组件，请核对单机离线支持边界；TTC 严守只读安全边界，不做反作弊绕过。"));
                        }
                    }

                    if (nameLow.StartsWith("oo2core_", StringComparison.Ordinal) && nameLow.EndsWith(".dll", StringComparison.Ordinal))
                    {
                        emit(new ProtectionFinding(
                            "CompressionBarrier", "RAD Oodle Kraken 商业压缩", ProtectionSeverity.Advisory,
                            $"检测到运行库 {Path.GetFileName(entry)}",
                            "游戏资源包可能使用商业 Oodle 压缩；TTC 遵循开源合规不捆绑 Oodle 解压库，遇到 Oodle 块将跳过二进制解包仅索引元数据。"));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    static void InspectUnitySecurity(string gameRoot, string executablePath, Action<ProtectionFinding> emit)
    {
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot)) return;
        try
        {
            string? dataDir = FindUnityDataDirectory(gameRoot, executablePath);
            if (dataDir == null) return;

            // Check Managed/Assembly-CSharp.dll for ACTk & symbol obfuscation
            string managedDir = Path.Combine(dataDir, "Managed");
            if (Directory.Exists(managedDir) && (File.GetAttributes(managedDir) & FileAttributes.ReparsePoint) == 0)
            {
                string asmCSharp = Path.Combine(managedDir, "Assembly-CSharp.dll");
                string actkDll = Path.Combine(managedDir, "ACTk.Runtime.dll");
                if (File.Exists(actkDll))
                {
                    emit(new ProtectionFinding(
                        "ValueEncryption", "CodeStage Anti-Cheat Toolkit (ACTk)", ProtectionSeverity.Advisory,
                        "Managed/ACTk.Runtime.dll",
                        "游戏引入了 ACTk（ObscuredInt/ObscuredFloat 异或加密标量），普通类 CE 精确搜原值常会扑空或命中诱饵值；建议优先查未加密字段、DR0 写点或存档。"));
                }
                if (File.Exists(asmCSharp))
                {
                    InspectManagedAssemblySecurity(asmCSharp, emit);
                }
            }

            // Check IL2CPP global-metadata.dat header & magic
            string metaPath = Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat");
            if (File.Exists(metaPath) && (File.GetAttributes(metaPath) & FileAttributes.ReparsePoint) == 0)
            {
                InspectIl2CppMetadataSecurity(metaPath, emit);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>
    /// Publicly testable static ECMA-335 inspection for CodeStage ACTk and symbol obfuscation.
    /// </summary>
    public static void InspectManagedAssemblySecurity(string dllPath, Action<ProtectionFinding> emit)
    {
        try
        {
            var info = new FileInfo(dllPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0
                || info.Length < 512 || info.Length > MaxManagedDllBytes) return;
            using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return;
            var md = pe.GetMetadataReader();

            bool hasActk = false;
            bool hasBeebyteHint = false;
            int userTypes = 0;
            int obfuscatedTypes = 0;

            foreach (var trHandle in md.TypeReferences)
            {
                var tr = md.GetTypeReference(trHandle);
                string ns = md.GetString(tr.Namespace);
                string name = md.GetString(tr.Name);
                if (ns.StartsWith("CodeStage.AntiCheat", StringComparison.OrdinalIgnoreCase)
                    || name is "ObscuredInt" or "ObscuredFloat" or "ObscuredDouble" or "ObscuredLong" or "ObscuredCheatingDetector")
                {
                    hasActk = true;
                    break;
                }
            }

            int inspectedTypes = 0;
            foreach (var tdHandle in md.TypeDefinitions)
            {
                if (++inspectedTypes > 16384) break;
                var td = md.GetTypeDefinition(tdHandle);
                string ns = md.GetString(td.Namespace);
                string name = md.GetString(td.Name);
                if (string.IsNullOrEmpty(name) || name == "<Module>" || name.StartsWith('<')) continue;
                if (ns.StartsWith("CodeStage.AntiCheat", StringComparison.OrdinalIgnoreCase)
                    || name is "ObscuredInt" or "ObscuredFloat" or "ObscuredCheatingDetector")
                {
                    hasActk = true;
                }
                if (ns.Contains("Beebyte", StringComparison.OrdinalIgnoreCase) || name.Contains("Obfuz", StringComparison.OrdinalIgnoreCase))
                {
                    hasBeebyteHint = true;
                }
                if (userTypes < 2000
                    && !ns.StartsWith("System", StringComparison.Ordinal)
                    && !ns.StartsWith("Unity", StringComparison.Ordinal))
                {
                    userTypes++;
                    if (LooksObfuscatedIdentifier(name))
                        obfuscatedTypes++;
                }
                if (userTypes >= 2000 && hasActk && hasBeebyteHint) break;
            }

            if (hasActk)
            {
                emit(new ProtectionFinding(
                    "ValueEncryption", "CodeStage Anti-Cheat Toolkit (ACTk)", ProtectionSeverity.Advisory,
                    $"{Path.GetFileName(dllPath)} 引用了 ObscuredInt/ObscuredFloat 类型",
                    "部分核心数值经 ACTk 异或加密存储（明文不常驻内存），直接搜原值可能失败；建议观察未加密开关/倍率、走 DR0 写点或改存档。"));
            }
            if (hasBeebyteHint || (userTypes >= 30 && obfuscatedTypes * 100 / userTypes >= 35))
            {
                emit(new ProtectionFinding(
                    "Obfuscator", "托管符号混淆（疑似 BeeByte / Obfuz）", ProtectionSeverity.Advisory,
                    $"{Path.GetFileName(dllPath)} 检出 {obfuscatedTypes}/{userTypes} 个高混淆类型名",
                    "类名与字段名已被混淆，静态语义推测命中率会下降，建议结合实机变动扫描与值域特征定位。"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
    }

    static void InspectIl2CppMetadataSecurity(string metaPath, Action<ProtectionFinding> emit)
    {
        try
        {
            using var fs = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 16) return;
            Span<byte> hdr = stackalloc byte[8];
            if (fs.Read(hdr) != 8) return;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
            int version = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
            if (magic != Il2CppMetadataMagic)
            {
                emit(new ProtectionFinding(
                    "ArchiveEncryption", "IL2CPP global-metadata.dat 加密或魔改", ProtectionSeverity.StrongBarrier,
                    $"global-metadata.dat 头部魔数 0x{magic:X8}（标准应为 0xFAB11BAF）",
                    "磁盘元数据已被加密/魔改，静态字段符号提取不可用；可尝试活体反射、类 CE 搜值或 DR0。"));
                return;
            }
            if (version is < 24 or > 35)
            {
                emit(new ProtectionFinding(
                    "ArchiveEncryption", $"未知 IL2CPP 元数据版本 v{version}", ProtectionSeverity.Advisory,
                    $"global-metadata.dat 版本号 {version}",
                    "超出当前已验证的 IL2CPP 静态布局（v24–v31），仅提供保守静态线索。"));
            }

            // Bounded ASCII scan (first 4 MiB) for CodeStage.AntiCheat / ObscuredInt marker
            int scanLen = (int)Math.Min(fs.Length, 4L * 1024 * 1024);
            byte[] buf = new byte[scanLen];
            fs.Position = 0;
            int read = fs.Read(buf, 0, scanLen);
            var span = buf.AsSpan(0, read);
            if (span.IndexOf("ObscuredInt"u8) >= 0 || span.IndexOf("CodeStage.AntiCheat"u8) >= 0)
            {
                emit(new ProtectionFinding(
                    "ValueEncryption", "CodeStage Anti-Cheat Toolkit (ACTk)", ProtectionSeverity.Advisory,
                    "global-metadata.dat 含 ObscuredInt / CodeStage.AntiCheat 符号",
                    "检测到 IL2CPP 工程使用 ACTk 异或加密数值，普通搜值易失效或触发诱饵；优先关注未加密属性、DR0 写点或存档。"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    static void InspectArchiveBarriers(string gameRoot, string executablePath, Action<ProtectionFinding> emit)
    {
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot)) return;
        try
        {
            // Unreal IoStore (.utoc/.ucas) & encrypted/Oodle .pak
            if (UnrealPakGamePackProvider.HasIoStoreArchives(gameRoot))
            {
                emit(new ProtectionFinding(
                    "ArchiveEncryption", "Unreal IoStore (.utoc/.ucas) 容器", ProtectionSeverity.Advisory,
                    "检测到 UE4.25+/UE5 IoStore 资产包",
                    "静态解包已支持未加密传统 .pak（v3–v11，None/Zlib/Gzip/Zstd）；IoStore 数据表尚未静态解包，运行时仍可正常反射/类 CE。"));
            }
            var ueProvider = new UnrealPakGamePackProvider();
            foreach (string pak in ueProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 4)))
            {
                var hdr = UnrealPakGamePackProvider.InspectHeader(pak);
                if (hdr is { IsIndexEncrypted: true })
                {
                    emit(new ProtectionFinding(
                        "ArchiveEncryption", "Unreal PAK 索引已 AES 加密", ProtectionSeverity.Advisory,
                        $"{Path.GetFileName(pak)}（UE Pak v{hdr.Version}，bEncryptedIndex=1）",
                        "该 .pak 索引经 AES 加密，TTC 不内置密钥，静态无法列举内部资产；运行时反射与类 CE 不受影响。"));
                }
                else if (hdr is { UsesOodle: true })
                {
                    emit(new ProtectionFinding(
                        "ArchiveCompression", "Unreal PAK 使用 Oodle 压缩", ProtectionSeverity.Advisory,
                        $"{Path.GetFileName(pak)}（UE Pak v{hdr.Version}，Codecs={string.Join(",", hdr.CompressionMethods)}）",
                        "Oodle 为商业闭源编解码器，TTC 跳过 Oodle 压缩条目，仅解码未压缩/Zlib/Gzip/Zstd 条目。"));
                }
            }

            // Godot encrypted PCK
            foreach (string candidate in Directory.EnumerateFiles(gameRoot, "*.pck").Take(8))
            {
                try { CheatL.Core.SaveFiles.SavePaths.CheckLinks(candidate); }
                catch { continue; }
                var info = GodotPckGamePackProvider.InspectHeader(candidate);
                if (info is { IsDirectoryEncrypted: true })
                {
                    emit(new ProtectionFinding(
                        "ArchiveEncryption", "Godot PCK 加密目录（GDEC）", ProtectionSeverity.Advisory,
                        $"{Path.GetFileName(candidate)}（GDPC v{info.FormatVersion}，DirEncryptedFlag=1）",
                        "PCK 目录已加密，静态无法读取 .gd/.tres 脚本；不影响活体内存反射与类 CE 修改。"));
                }
            }
            if (File.Exists(executablePath))
            {
                bool exeSafe = true;
                try { CheatL.Core.SaveFiles.SavePaths.CheckLinks(executablePath); }
                catch { exeSafe = false; }
                var emb = exeSafe ? GodotPckGamePackProvider.InspectHeader(executablePath) : null;
                if (emb is { IsDirectoryEncrypted: true })
                {
                    emit(new ProtectionFinding(
                        "ArchiveEncryption", "Godot 嵌入式 PCK 加密目录", ProtectionSeverity.Advisory,
                        $"{Path.GetFileName(executablePath)} 内嵌 GDPC v{emb.FormatVersion} 已加密",
                        "内嵌 PCK 目录已加密，静态脚本不可读；请直接走活体内存反射或类 CE。"));
                }
            }

            // Proprietary AAA closed archives (informational capability boundary)
            foreach (string f in Directory.EnumerateFiles(gameRoot).Take(128))
            {
                string nameLow = Path.GetFileName(f).ToLowerInvariant();
                if (nameLow == "re_chunk_000.pak")
                {
                    emit(new ProtectionFinding(
                        "ArchiveEncryption", "Capcom RE Engine 哈希 PAK (KPKA)", ProtectionSeverity.Advisory,
                        "re_chunk_000.pak",
                        "RE Engine 资源路径经 Murmur3 哈希，不内置单游戏路径表；优先走类 CE、DR0 写点与原生 Xref。"));
                }
                else if (nameLow.EndsWith(".forge", StringComparison.Ordinal))
                {
                    emit(new ProtectionFinding(
                        "ArchiveEncryption", "Ubisoft Anvil (.forge) 封闭容器", ProtectionSeverity.Advisory,
                        Path.GetFileName(f),
                        "专有封闭资产包，优先走类 CE、DR0 写点与原生 Xref。"));
                }
                else if (nameLow == "regulation.bin" || nameLow.EndsWith(".bhd", StringComparison.Ordinal))
                {
                    emit(new ProtectionFinding(
                        "ArchiveEncryption", "FromSoftware BHD/BDT/regulation.bin", ProtectionSeverity.Advisory,
                        Path.GetFileName(f),
                        "专有参数/资产容器（新版常含 Oodle 压缩或加密）；单机模式优先走类 CE、指针链与 DR0。"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    internal static string? FindUnityDataDirectory(string gameRoot, string executablePath)
    {
        try
        {
            string stem = Path.GetFileNameWithoutExtension(executablePath);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                string direct = Path.Combine(gameRoot, stem + "_Data");
                if (Directory.Exists(direct) && (File.GetAttributes(direct) & FileAttributes.ReparsePoint) == 0)
                    return direct;
            }
            if (!File.Exists(Path.Combine(gameRoot, "UnityPlayer.dll"))) return null;
            var choices = Directory.EnumerateDirectories(gameRoot, "*_Data")
                .Where(dir => (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0 &&
                    !File.Exists(dir[..^5] + ".exe")).Take(2).ToArray();
            return choices.Length == 1 ? choices[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    static bool LooksObfuscatedIdentifier(string name)
    {
        if (name.Length == 0) return false;
        int nonAsciiOrWeird = 0;
        foreach (char c in name)
        {
            if (c < 0x20 || c > 0x7E) nonAsciiOrWeird++;
        }
        if (nonAsciiOrWeird >= 2) return true;
        // BeeByte/Confuser style random all-caps 10..12 char identifiers with no vowels or pure 1-2 char scrambled names
        if (name.Length == 1 && char.IsLetter(name[0])) return true;
        if (name.Length >= 8 && name.All(c => c is >= 'A' and <= 'Z') && !name.Any(c => c is 'A' or 'E' or 'I' or 'O' or 'U'))
            return true;
        return false;
    }
}
