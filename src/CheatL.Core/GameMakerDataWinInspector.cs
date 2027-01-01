using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core;

public sealed record GameMakerSymbolHint(string Name, string Kind, string SourceChunk);

public sealed record GameMakerDataWinInfo(
    string DataFilePath,
    byte BytecodeVersion,
    string RuntimeKind,
    string FileName,
    string GameName,
    string DisplayName,
    IReadOnlyList<string> SaveFolderHints,
    int ObjectCount,
    int VariableCount,
    IReadOnlyList<GameMakerSymbolHint> GameplaySymbols,
    string Generation = "Unknown",
    string ExecutableArchitecture = "Unknown");

/// <summary>
/// Pure-external, read-only, zero-injection GameMaker Studio / GM2024 IFF archive (data.win / game.unx)
/// inspector. Seeks strictly over top-level IFF FORM chunk headers and skips heavy TXTR/AUDO blobs so
/// even 500+ MiB archives parse in milliseconds.
/// </summary>
public static class GameMakerDataWinInspector
{
    const int MaxChunksToWalk = 128;
    const int MaxObjtEntries = 8192;
    const int MaxVariEntries = 32768;
    const int MaxStrgScanBytes = 3 * 1024 * 1024;
    const int MaxSymbolsReturned = 64;

    static readonly string[] GameplayKeywordRoots =
    [
        "hp", "health", "maxhp", "max_hp", "life", "mp", "mana", "sp", "stamina", "energy", "shield", "armor",
        "gold", "money", "coin", "cash", "credit", "gem", "crystal", "star", "soul", "essence", "resource",
        "wood", "stone", "iron", "ore", "food", "wheat", "grain", "water", "fuel", "supply", "ammo", "bullet",
        "atk", "attack", "dmg", "damage", "def", "defense", "crit", "speed", "move_speed", "level", "lvl", "exp", "xp",
        "score", "point", "skill", "talent", "stat", "attr", "player", "hero", "king", "unit", "army", "troop",
        "inventory", "item", "weapon", "equip", "potion", "upgrade", "meta_", "wave", "day", "days_", "turn", "reign",
        "vision", "morale", "loyalty", "population", "pop", "worker", "peasant", "knight", "archer", "mage"
    ];

    static readonly string[] NoiseSymbolPrefixes =
    [
        "gml_", "scr_debug", "spr_", "s_", "bg_", "fnt_", "snd_", "sfx_", "bgm_", "mus_", "shd_", "sh_",
        "tl_", "pth_", "ts_", "tile_", "seq_", "anim_", "ps_", "pt_", "part_", "ui_btn", "gui_icon",
        "http_", "steam_", "discord_", "debug_", "__", "anon_", "struct_", "ref_"
    ];

    public static string? TryLocateDataWin(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        try
        {
            string? dir = Path.GetDirectoryName(executablePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            string primary = Path.Combine(dir, "data.win");
            if (File.Exists(primary)) return primary;
            string stem = Path.GetFileNameWithoutExtension(executablePath);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                string named = Path.Combine(dir, stem + ".win");
                if (File.Exists(named)) return named;
            }
            string unx = Path.Combine(dir, "game.unx");
            if (File.Exists(unx)) return unx;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Fast header + chunk-table inspection (reads &lt; 64 KiB when extractSymbols is false; bounded &lt; 3.5 MiB when true).
    /// Returns null fail-closed if the file is missing, truncated, or lacks valid FORM + GEN8 headers.
    /// </summary>
    public static GameMakerDataWinInfo? TryInspect(string? executablePath, bool extractSymbols = false)
    {
        string? dataPath = TryLocateDataWin(executablePath);
        if (dataPath == null) return null;
        string arch = DetectExecutableArchitecture(executablePath);
        return InspectDataFileCore(dataPath, extractSymbols, arch);
    }

    public static GameMakerDataWinInfo? TryInspectDataFile(string dataPath, bool extractSymbols = false) =>
        InspectDataFileCore(dataPath, extractSymbols, "Unknown");

    /// <summary>
    /// Reads the PE COFF/Optional header of a Windows executable to classify bitness ("x86", "x64", "ARM64", or "Unknown").
    /// </summary>
    public static string DetectExecutableArchitecture(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return "Unknown";
        try
        {
            if (!File.Exists(executablePath)) return "Unknown";
            using var fs = new FileStream(executablePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 0x80) return "Unknown";
            int toRead = (int)Math.Min(fs.Length, 0x400L);
            byte[] buf = new byte[toRead];
            int read = fs.Read(buf, 0, toRead);
            return DetectPeArchitectureFromHeader(buf.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "Unknown";
        }
    }

    public static string DetectPeArchitectureFromHeader(ReadOnlySpan<byte> peHeader)
    {
        if (peHeader.Length < 0x40 || peHeader[0] != (byte)'M' || peHeader[1] != (byte)'Z')
            return "Unknown";
        uint eLfanewU = BinaryPrimitives.ReadUInt32LittleEndian(peHeader.Slice(0x3C, 4));
        if (eLfanewU > (uint)Math.Max(0, peHeader.Length - 26))
            return "Unknown";
        int eLfanew = (int)eLfanewU;
        if (BinaryPrimitives.ReadUInt32LittleEndian(peHeader.Slice(eLfanew, 4)) != 0x00004550u)
            return "Unknown";
        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(peHeader.Slice(eLfanew + 4, 2));
        ushort optMagic = BinaryPrimitives.ReadUInt16LittleEndian(peHeader.Slice(eLfanew + 24, 2));
        if (machine == 0x014C || optMagic == 0x010B) return "x86";
        if (machine == 0x8664 || optMagic == 0x020B) return "x64";
        if (machine == 0xAA64) return "ARM64";
        return "Unknown";
    }

    /// <summary>
    /// Reads object asset names from the OBJT chunk of a GameMaker data.win archive for runtime CInstance cross-validation.
    /// </summary>
    public static IReadOnlyList<string> TryReadObjectNames(string? dataPath, int maxNames = 2048) =>
        TryReadPointerTableNames(dataPath, "OBJT", MaxObjtEntries, maxNames);

    /// <summary>
    /// Reads script (SCPT) and code-entry (CODE) symbol names from a GameMaker data.win archive without touching TXTR/AUDO.
    /// </summary>
    public static IReadOnlyList<GameMakerSymbolHint> TryReadScriptAndCodeNames(string? dataPath, int maxNames = 1024)
    {
        if (string.IsNullOrWhiteSpace(dataPath) || maxNames <= 0) return [];
        var list = new List<GameMakerSymbolHint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string s in TryReadPointerTableNames(dataPath, "SCPT", MaxObjtEntries, maxNames))
        {
            if (seen.Add(s))
                list.Add(new GameMakerSymbolHint(s, "Script", "SCPT"));
            if (list.Count >= maxNames) return list;
        }
        foreach (string c in TryReadPointerTableNames(dataPath, "CODE", MaxObjtEntries, maxNames - list.Count))
        {
            if (seen.Add(c))
                list.Add(new GameMakerSymbolHint(c, "Code", "CODE"));
            if (list.Count >= maxNames) break;
        }
        return list;
    }

    static IReadOnlyList<string> TryReadPointerTableNames(string? dataPath, string chunkTag, int maxEntriesCap, int maxNames)
    {
        if (string.IsNullOrWhiteSpace(dataPath) || maxNames <= 0 || chunkTag.Length != 4) return [];
        try
        {
            using var fs = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 40) return [];
            Span<byte> hdr = stackalloc byte[8];
            if (fs.Read(hdr) != 8) return [];
            if (hdr[0] != (byte)'F' || hdr[1] != (byte)'O' || hdr[2] != (byte)'R' || hdr[3] != (byte)'M')
                return [];
            uint formLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            long endPos = Math.Min(fs.Length, 8L + formLen);
            long pos = 8;
            int count = 0;
            while (pos + 8 <= endPos && count < MaxChunksToWalk)
            {
                fs.Position = pos;
                if (fs.Read(hdr) != 8) break;
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
                long dataStart = pos + 8;
                if (dataStart + len > fs.Length) break;
                if (hdr[0] == (byte)chunkTag[0] && hdr[1] == (byte)chunkTag[1] && hdr[2] == (byte)chunkTag[2] && hdr[3] == (byte)chunkTag[3])
                {
                    if (len < 4) return [];
                    int total = ReadUInt32At(fs, dataStart);
                    int toRead = Math.Min(Math.Min(total, maxEntriesCap), maxNames);
                    if (4L + (long)toRead * 4 > len) toRead = (int)((len - 4) / 4);
                    if (toRead <= 0) return [];
                    byte[] ptrBuf = new byte[toRead * 4];
                    fs.Position = dataStart + 4;
                    if (fs.Read(ptrBuf, 0, ptrBuf.Length) != ptrBuf.Length) return [];
                    var names = new List<string>(toRead);
                    Span<byte> namePtrBytes = stackalloc byte[4];
                    for (int i = 0; i < toRead; i++)
                    {
                        uint entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(i * 4, 4));
                        if (entryOffset == 0 || entryOffset + 4 > fs.Length) continue;
                        fs.Position = entryOffset;
                        if (fs.Read(namePtrBytes) != 4) continue;
                        uint nameStrPtr = BinaryPrimitives.ReadUInt32LittleEndian(namePtrBytes);
                        string name = ReadNullTerminatedUtf8(fs, nameStrPtr, 128);
                        if (name.Length >= 2)
                            names.Add(name);
                    }
                    return names;
                }
                pos = dataStart + len;
                count++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return [];
    }

    static GameMakerDataWinInfo? InspectDataFileCore(string dataPath, bool extractSymbols, string executableArchitecture)
    {
        try
        {
            using var fs = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 40) return null;

            Span<byte> hdr = stackalloc byte[8];
            if (fs.Read(hdr) != 8) return null;
            if (hdr[0] != (byte)'F' || hdr[1] != (byte)'O' || hdr[2] != (byte)'R' || hdr[3] != (byte)'M')
                return null;

            uint formLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            long endPos = Math.Min(fs.Length, 8L + formLen);
            if (endPos < 24) return null;

            var chunks = new Dictionary<string, (long Offset, uint Length)>(StringComparer.Ordinal);
            long pos = 8;
            int count = 0;
            while (pos + 8 <= endPos && count < MaxChunksToWalk)
            {
                fs.Position = pos;
                if (fs.Read(hdr) != 8) break;
                string tag = Encoding.ASCII.GetString(hdr[..4]);
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
                long dataStart = pos + 8;
                if (dataStart + len > fs.Length) break;
                chunks.TryAdd(tag, (dataStart, len));
                pos = dataStart + len;
                count++;
            }

            if (!chunks.TryGetValue("GEN8", out var gen8Chunk) || gen8Chunk.Length < 40)
                return null;

            int genReadLen = (int)Math.Min(gen8Chunk.Length, 128U);
            byte[] gen8 = new byte[genReadLen];
            fs.Position = gen8Chunk.Offset;
            if (fs.Read(gen8, 0, genReadLen) < 40) return null;

            byte bytecodeVersion = gen8[1];
            uint fileNamePtr = BinaryPrimitives.ReadUInt32LittleEndian(gen8.AsSpan(4, 4));
            uint namePtr = BinaryPrimitives.ReadUInt32LittleEndian(gen8.AsSpan(20, 4));
            uint majorVersion = genReadLen >= 48 ? BinaryPrimitives.ReadUInt32LittleEndian(gen8.AsSpan(44, 4)) : 0;
            uint displayPtr = genReadLen >= 96 ? BinaryPrimitives.ReadUInt32LittleEndian(gen8.AsSpan(92, 4)) : 0;

            string fileName = ReadNullTerminatedUtf8(fs, fileNamePtr, 128);
            string gameName = ReadNullTerminatedUtf8(fs, namePtr, 128);
            string displayName = ReadNullTerminatedUtf8(fs, displayPtr, 128);

            // YYC games often omit CODE/VARI or emit stub/zero-entry CODE (len <= 4, count == 0) / empty VARI chunks.
            bool hasNonEmptyCode = chunks.TryGetValue("CODE", out var codeChunk)
                && codeChunk.Length >= 8
                && ReadUInt32At(fs, codeChunk.Offset) > 0;
            int variHeaderBytes = bytecodeVersion >= 15 ? 12 : 0;
            int variStride = bytecodeVersion >= 15 ? 20 : 12;
            bool hasNonEmptyVari = chunks.TryGetValue("VARI", out var variForKind)
                && variForKind.Length >= (uint)(variHeaderBytes + variStride);
            string runtimeKind = (hasNonEmptyCode || hasNonEmptyVari) ? "VM" : "YYC";
            string generation = ClassifyGeneration(bytecodeVersion, majorVersion, chunks);

            var saveHints = BuildSaveFolderHints(fileName, gameName, displayName);
            int objCount = 0;
            int varCount = 0;
            List<GameMakerSymbolHint> symbols = [];

            if (extractSymbols)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (chunks.TryGetValue("VARI", out var variChunk))
                    varCount = ExtractVariSymbols(fs, variChunk.Offset, variChunk.Length, bytecodeVersion, seen, symbols);
                if (chunks.TryGetValue("OBJT", out var objtChunk))
                    objCount = ExtractObjtSymbols(fs, objtChunk.Offset, objtChunk.Length, seen, symbols);
                if (symbols.Count < MaxSymbolsReturned && chunks.TryGetValue("STRG", out var strgChunk))
                    ExtractStrgGameplayIdentifiers(fs, strgChunk.Offset, strgChunk.Length, seen, symbols);
            }
            else
            {
                if (chunks.TryGetValue("OBJT", out var objtChunk) && objtChunk.Length >= 4)
                    objCount = ReadUInt32At(fs, objtChunk.Offset);
                if (chunks.TryGetValue("VARI", out var variChunk) && variChunk.Length >= (uint)(variHeaderBytes + variStride))
                    varCount = (int)Math.Min(int.MaxValue, (variChunk.Length - (uint)variHeaderBytes) / (uint)variStride);
            }

            return new GameMakerDataWinInfo(
                DataFilePath: dataPath,
                BytecodeVersion: bytecodeVersion,
                RuntimeKind: runtimeKind,
                FileName: fileName,
                GameName: gameName,
                DisplayName: displayName,
                SaveFolderHints: saveHints,
                ObjectCount: objCount,
                VariableCount: varCount,
                GameplaySymbols: symbols.Take(MaxSymbolsReturned).ToArray(),
                Generation: generation,
                ExecutableArchitecture: executableArchitecture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static string ClassifyGeneration(byte bytecodeVersion, uint majorVersion, Dictionary<string, (long Offset, uint Length)> chunks)
    {
        if (bytecodeVersion < 14) return "GM Legacy";
        if (bytecodeVersion <= 15) return "GMS 1.4";
        if (bytecodeVersion == 16)
        {
            if (chunks.ContainsKey("FEAT") || chunks.ContainsKey("PSEM") || chunks.ContainsKey("PSYS"))
                return "GM 2022+";
            if (chunks.ContainsKey("FEDS") || chunks.ContainsKey("SEQN") || chunks.ContainsKey("TAGS") || chunks.ContainsKey("ACRV"))
                return "GMS 2.3+";
            if (chunks.ContainsKey("TGIN"))
                return "GMS 2.x";
            return "GMS 1.4";
        }

        if (chunks.ContainsKey("FEAT") || chunks.ContainsKey("PSEM") || chunks.ContainsKey("PSYS") || majorVersion >= 2022)
            return "GM 2022+";
        if (chunks.ContainsKey("FEDS") || chunks.ContainsKey("SEQN") || chunks.ContainsKey("TAGS") || chunks.ContainsKey("ACRV"))
            return "GMS 2.3+";
        if (chunks.ContainsKey("TGIN"))
            return "GMS 2.2";
        return "GMS 2.3+";
    }

    public static string NormalizeFolderMatchKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    static string[] BuildSaveFolderHints(string fileName, string gameName, string displayName)
    {
        var list = new List<string>(6);
        static bool IsSafeFolderLeaf(string s)
        {
            if (s.Length is < 2 or > 120) return false;
            if (s is "." or ".." || s.Contains("..", StringComparison.Ordinal)) return false;
            if (s.EndsWith('.') || s.EndsWith(' ')) return false;
            foreach (char c in s)
            {
                if (c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c))
                    return false;
            }
            return true;
        }
        void AddVariants(string raw)
        {
            string s = raw.Trim();
            if (!IsSafeFolderLeaf(s)) return;
            if (!list.Contains(s, StringComparer.OrdinalIgnoreCase)) list.Add(s);
            string underscored = s.Replace(' ', '_');
            if (IsSafeFolderLeaf(underscored) && !list.Contains(underscored, StringComparer.OrdinalIgnoreCase))
                list.Add(underscored);
        }
        AddVariants(fileName);
        AddVariants(gameName);
        AddVariants(displayName);
        return list.ToArray();
    }

    static int ExtractObjtSymbols(FileStream fs, long chunkOffset, uint chunkLength, HashSet<string> seen, List<GameMakerSymbolHint> output)
    {
        if (chunkLength < 4) return 0;
        int total = ReadUInt32At(fs, chunkOffset);
        if (total <= 0) return 0;
        int toRead = Math.Min(total, MaxObjtEntries);
        if (4L + (long)toRead * 4 > chunkLength) toRead = (int)((chunkLength - 4) / 4);
        if (toRead <= 0) return total;

        byte[] ptrBuf = new byte[toRead * 4];
        fs.Position = chunkOffset + 4;
        if (fs.Read(ptrBuf, 0, ptrBuf.Length) != ptrBuf.Length) return total;

        Span<byte> namePtrBytes = stackalloc byte[4];
        for (int i = 0; i < toRead && output.Count < MaxSymbolsReturned; i++)
        {
            uint objOffset = BinaryPrimitives.ReadUInt32LittleEndian(ptrBuf.AsSpan(i * 4, 4));
            if (objOffset == 0 || objOffset + 4 > fs.Length) continue;
            fs.Position = objOffset;
            if (fs.Read(namePtrBytes) != 4) continue;
            uint nameStrPtr = BinaryPrimitives.ReadUInt32LittleEndian(namePtrBytes);
            string name = ReadNullTerminatedUtf8(fs, nameStrPtr, 96);
            if (IsUsefulGameplaySymbol(name) && seen.Add(name))
                output.Add(new GameMakerSymbolHint(name, "Object", "OBJT"));
        }
        return total;
    }

    static int ExtractVariSymbols(FileStream fs, long chunkOffset, uint chunkLength, byte bytecodeVersion, HashSet<string> seen, List<GameMakerSymbolHint> output)
    {
        // GMS 2+ (bytecode >= 15) VARI starts with 3 uint32 header counters (12 bytes), followed by 20-byte entries.
        int headerBytes = bytecodeVersion >= 15 ? 12 : 0;
        int stride = bytecodeVersion >= 15 ? 20 : 12;
        if (chunkLength < (uint)headerBytes + (uint)stride) return 0;

        int total = (int)Math.Min(MaxVariEntries, (chunkLength - (uint)headerBytes) / (uint)stride);
        byte[] buf = new byte[total * stride];
        fs.Position = chunkOffset + headerBytes;
        int read = fs.Read(buf, 0, buf.Length);
        int entries = read / stride;

        for (int i = 0; i < entries && output.Count < MaxSymbolsReturned; i++)
        {
            int off = i * stride;
            uint namePtr = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off, 4));
            int instanceType = stride >= 20 ? BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 4, 4)) : -1;
            string name = ReadNullTerminatedUtf8(fs, namePtr, 96);
            if (!IsUsefulGameplaySymbol(name) || !seen.Add(name)) continue;
            string kind = instanceType == -5 ? "GlobalVar (Float64)" : "InstanceVar (Float64)";
            output.Add(new GameMakerSymbolHint(name, kind, "VARI"));
        }
        return entries;
    }

    static void ExtractStrgGameplayIdentifiers(FileStream fs, long chunkOffset, uint chunkLength, HashSet<string> seen, List<GameMakerSymbolHint> output)
    {
        if (chunkLength < 8) return;
        int count = ReadUInt32At(fs, chunkOffset);
        if (count <= 0) return;

        // Bound pointer table + string reads to keep YYC extraction well under ~20 ms
        int maxStrings = Math.Min(count, 40000);
        long ptrTableBytes = 4L + (long)maxStrings * 4;
        if (ptrTableBytes > chunkLength) maxStrings = (int)((chunkLength - 4) / 4);
        if (maxStrings <= 0) return;

        int scanBytes = (int)Math.Min(chunkLength, (uint)MaxStrgScanBytes);
        byte[] chunkBytes = new byte[scanBytes];
        fs.Position = chunkOffset;
        int actualRead = fs.Read(chunkBytes, 0, scanBytes);
        if (actualRead < 8) return;

        for (int i = 0; i < maxStrings && output.Count < MaxSymbolsReturned; i++)
        {
            int ptrOff = 4 + i * 4;
            if (ptrOff + 4 > actualRead) break;
            uint absOffset = BinaryPrimitives.ReadUInt32LittleEndian(chunkBytes.AsSpan(ptrOff, 4));
            long rel = absOffset - chunkOffset;
            if (rel < 0 || rel + 4 >= actualRead) continue;
            int strLen = BinaryPrimitives.ReadInt32LittleEndian(chunkBytes.AsSpan((int)rel, 4));
            if (strLen is < 3 or > 48 || rel + 4 + strLen > actualRead) continue;

            // Only accept pure ASCII identifier tokens (GML variable / JSON key / object names)
            bool asciiIdent = true;
            for (int c = 0; c < strLen; c++)
            {
                byte b = chunkBytes[(int)rel + 4 + c];
                bool ok = (b >= (byte)'a' && b <= (byte)'z')
                    || (b >= (byte)'A' && b <= (byte)'Z')
                    || (b >= (byte)'0' && b <= (byte)'9' && c > 0)
                    || b == (byte)'_';
                if (!ok) { asciiIdent = false; break; }
            }
            if (!asciiIdent) continue;

            string token = Encoding.ASCII.GetString(chunkBytes, (int)rel + 4, strLen);
            if (IsUsefulGameplaySymbol(token) && seen.Add(token))
                output.Add(new GameMakerSymbolHint(token, "GML 符号 (Float64)", "STRG"));
        }
    }

    internal static bool IsUsefulGameplaySymbol(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length is < 3 or > 48) return false;
        if (!char.IsAsciiLetter(token[0]) && token[0] != '_') return false;
        string low = token.ToLowerInvariant();
        foreach (string noise in NoiseSymbolPrefixes)
        {
            if (low.StartsWith(noise, StringComparison.Ordinal)) return false;
        }
        // Require underscore or camelCase or exact known gameplay root so we don't scoop random English prose words
        bool looksStructured = token.Contains('_') || token.Any(char.IsUpper);
        foreach (string root in GameplayKeywordRoots)
        {
            if (low.Equals(root, StringComparison.Ordinal)) return true;
            if (looksStructured && low.Contains(root, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    static int ReadUInt32At(FileStream fs, long offset)
    {
        if (offset < 0 || offset + 4 > fs.Length) return 0;
        Span<byte> b = stackalloc byte[4];
        fs.Position = offset;
        return fs.Read(b) == 4 ? (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(b)) : 0;
    }

    static string ReadNullTerminatedUtf8(FileStream fs, uint fileOffset, int maxBytes)
    {
        if (fileOffset == 0 || fileOffset >= fs.Length) return "";
        fs.Position = fileOffset;
        int len = (int)Math.Min(maxBytes, fs.Length - fileOffset);
        byte[] buf = new byte[len];
        int read = fs.Read(buf, 0, len);
        int zero = Array.IndexOf(buf, (byte)0, 0, read);
        int count = zero >= 0 ? zero : read;
        if (count <= 0) return "";
        string s = Encoding.UTF8.GetString(buf, 0, count).Trim();
        return s.Any(char.IsControl) ? "" : s;
    }
}
