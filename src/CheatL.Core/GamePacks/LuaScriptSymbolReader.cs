// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.RegularExpressions;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Clean-room, strictly read-only, zero-execution static symbol extractor for plaintext Lua (.lua) scripts
/// (Love2D, Factorio, Don't Starve, Balatro, Darkest Dungeon, Civilization, CryEngine, custom Lua VMs).
/// Extracts function declarations (global/local/table-method) and numeric/boolean scalar field assignments
/// while skipping Lua single-line (--) and multi-line (--[[ ... ]]) comments and compiled Lua bytecode (\x1bLua).
/// </summary>
public static class LuaScriptSymbolReader
{
    public const int MaxReadBytes = 256 * 1024;
    public const int DefaultMaxSymbols = 512;

    public sealed record LuaSymbol(string Name, string Kind, string Container, string ValuePreview = "");

    static readonly Regex FunctionDeclRegex = new(
        @"^\s*(?:local\s+)?function\s+([A-Za-z_][A-Za-z0-9_]*(?:[\.:][A-Za-z_][A-Za-z0-9_]*){0,4})\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex AssignedFuncRegex = new(
        @"^\s*(?:local\s+)?([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){0,4})\s*=\s*function\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex ScalarAssignRegex = new(
        @"^\s*(?:local\s+)?([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){0,4})\s*=\s*(-?(?:0[xX][0-9A-Fa-f]+|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)|true|false)(?:\s*[,;}\r\n]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex BracketScalarAssignRegex = new(
        @"^\s*\[\s*[""']([A-Za-z_][A-Za-z0-9_]{1,63})[""']\s*\]\s*=\s*(-?(?:0[xX][0-9A-Fa-f]+|\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)|true|false)(?:\s*[,;}\r\n]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly Regex TableOpenRegex = new(
        @"^\s*(?:local\s+)?([A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){0,3})\s*=\s*\{",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    static readonly HashSet<string> NoiseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "i", "j", "k", "n", "v", "x", "y", "z", "w", "h", "dx", "dy", "dt", "id", "ok", "err", "ret", "res", "tmp", "val", "idx"
    };

    /// <summary>
    /// Returns true if raw bytes appear to be compiled Lua bytecode (\x1bLua) or LuaJIT bytecode (\x1bLJ)
    /// rather than plaintext Lua source.
    /// </summary>
    public static bool IsCompiledLuaBytecode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0x1B && bytes[1] == (byte)'L' && bytes[2] == (byte)'u' && bytes[3] == (byte)'a')
            return true;
        if (bytes.Length >= 3 && bytes[0] == 0x1B && bytes[1] == (byte)'L' && bytes[2] == (byte)'J')
            return true;
        return false;
    }

    public static IReadOnlyList<LuaSymbol> ExtractSymbols(ReadOnlySpan<byte> bytes, int maxSymbols = DefaultMaxSymbols)
    {
        if (bytes.Length == 0 || bytes.Length > MaxReadBytes || maxSymbols <= 0)
            return [];
        if (IsCompiledLuaBytecode(bytes))
            return [];
        // Reject obvious binary blobs (NUL bytes inside first 512 bytes)
        int probeLen = Math.Min(bytes.Length, 512);
        for (int i = 0; i < probeLen; i++)
        {
            if (bytes[i] == 0) return [];
        }
        string text = Encoding.UTF8.GetString(bytes);
        return ExtractSymbols(text, maxSymbols);
    }

    public static IReadOnlyList<LuaSymbol> ExtractSymbols(string scriptText, int maxSymbols = DefaultMaxSymbols)
    {
        if (string.IsNullOrWhiteSpace(scriptText) || maxSymbols <= 0)
            return [];

        var result = new List<LuaSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string currentTable = "LuaScript";
        int tableBraceDepth = 0;
        bool inBlockComment = false;
        int blockCommentEqCount = 0;

        using var reader = new StringReader(scriptText);
        string? rawLine;
        int linesRead = 0;
        while ((rawLine = reader.ReadLine()) != null && result.Count < maxSymbols && linesRead++ < 8192)
        {
            string line = StripLuaComments(rawLine, ref inBlockComment, ref blockCommentEqCount);
            if (string.IsNullOrWhiteSpace(line)) continue;

            // Track simple top-level table scope (e.g. `PlayerStats = { ... }`) for better field attribution.
            var tm = TableOpenRegex.Match(line);
            if (tm.Success && tableBraceDepth == 0)
            {
                currentTable = tm.Groups[1].Value;
            }

            // 1. Named function declaration: `function Foo:TakeDamage(...)` or `local function calc(...)`
            var fm = FunctionDeclRegex.Match(line);
            if (fm.Success)
            {
                string full = fm.Groups[1].Value;
                SplitOwnerAndName(full, out string owner, out string name);
                if (name.Length >= 2 && seen.Add("F:" + owner + ":" + name))
                    result.Add(new LuaSymbol(name, "Function", owner));
                UpdateBraceDepth(line, ref tableBraceDepth, ref currentTable);
                continue;
            }

            // 2. Assigned function: `Player.AddGold = function(...)`
            var afm = AssignedFuncRegex.Match(line);
            if (afm.Success)
            {
                string full = afm.Groups[1].Value;
                SplitOwnerAndName(full, out string owner, out string name);
                if (name.Length >= 2 && seen.Add("F:" + owner + ":" + name))
                    result.Add(new LuaSymbol(name, "Function", owner));
                UpdateBraceDepth(line, ref tableBraceDepth, ref currentTable);
                continue;
            }

            // 3. Scalar assignment: `max_health = 100` or `Player.gold = 500`
            var sm = ScalarAssignRegex.Match(line);
            if (sm.Success)
            {
                string full = sm.Groups[1].Value;
                string val = sm.Groups[2].Value;
                SplitOwnerAndName(full, out string owner, out string name);
                if (owner == "LuaScript" && tableBraceDepth > 0)
                    owner = currentTable;
                if (name.Length >= 2 && !NoiseKeys.Contains(name) && seen.Add("V:" + owner + ":" + name))
                    result.Add(new LuaSymbol(name, "Scalar", owner, val));
                UpdateBraceDepth(line, ref tableBraceDepth, ref currentTable);
                continue;
            }

            // 4. Bracketed key scalar assignment: `["max_hp"] = 250`
            var bm = BracketScalarAssignRegex.Match(line);
            if (bm.Success)
            {
                string name = bm.Groups[1].Value;
                string val = bm.Groups[2].Value;
                string owner = tableBraceDepth > 0 ? currentTable : "LuaScript";
                if (name.Length >= 2 && !NoiseKeys.Contains(name) && seen.Add("V:" + owner + ":" + name))
                    result.Add(new LuaSymbol(name, "Scalar", owner, val));
            }

            UpdateBraceDepth(line, ref tableBraceDepth, ref currentTable);
        }

        return result;
    }

    static void SplitOwnerAndName(string full, out string owner, out string name)
    {
        int sep = full.LastIndexOfAny([':', '.']);
        if (sep > 0 && sep + 1 < full.Length)
        {
            owner = full[..sep];
            name = full[(sep + 1)..];
        }
        else
        {
            owner = "LuaScript";
            name = full;
        }
    }

    static void UpdateBraceDepth(string line, ref int depth, ref string currentTable)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (c == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (inSingle || inDouble) continue;
            if (c == '{') depth++;
            else if (c == '}' && depth > 0)
            {
                depth--;
                if (depth == 0) currentTable = "LuaScript";
            }
        }
    }

    static string StripLuaComments(string line, ref bool inBlockComment, ref int blockEqCount)
    {
        if (string.IsNullOrEmpty(line)) return "";
        int i = 0;
        var sb = new StringBuilder(line.Length);
        bool inSingle = false, inDouble = false;

        while (i < line.Length)
        {
            if (inBlockComment)
            {
                if (line[i] == ']')
                {
                    int eq = 0;
                    int j = i + 1;
                    while (j < line.Length && line[j] == '=') { eq++; j++; }
                    if (eq == blockEqCount && j < line.Length && line[j] == ']')
                    {
                        inBlockComment = false;
                        i = j + 1;
                        continue;
                    }
                }
                i++;
                continue;
            }

            char c = line[i];
            if (c == '\\' && (inSingle || inDouble))
            {
                sb.Append(c);
                if (i + 1 < line.Length) sb.Append(line[++i]);
                i++;
                continue;
            }
            if (c == '\'' && !inDouble) { inSingle = !inSingle; sb.Append(c); i++; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; sb.Append(c); i++; continue; }
            if (!inSingle && !inDouble && c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                // Check for block comment start `--[=*[`
                if (i + 2 < line.Length && line[i + 2] == '[')
                {
                    int eq = 0;
                    int j = i + 3;
                    while (j < line.Length && line[j] == '=') { eq++; j++; }
                    if (j < line.Length && line[j] == '[')
                    {
                        inBlockComment = true;
                        blockEqCount = eq;
                        i = j + 1;
                        continue;
                    }
                }
                // Single-line comment: rest of line is comment
                break;
            }
            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }
}
