// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;

namespace CheatL.Core.GamePacks;

public sealed record GodotScriptSymbol(string Name, string Kind);

public sealed record GodotSceneSymbol(string Name, string Kind, string Container, string ValuePreview);

/// <summary>
/// Clean-room, strictly read-only, bounded reader for:
/// 1. Godot 3/4 compiled GDScript bytecode (.gdc, magic "GDSC") identifier tables (supports both plain UTF-8 and 0xB6-XOR'd identifier payloads);
/// 2. Plaintext GDScript (.gd) top-level and member declarations (class_name, var, const, func, signal, enum).
/// Never executes scripts or writes to disk.
/// </summary>
public static class GodotGdscBytecodeReader
{
    public const int MaxReadBytes = 512 * 1024;
    const uint GdscMagic = 0x43534447u; // "GDSC"

    public static IReadOnlyList<string> TryParseGdcIdentifiers(ReadOnlySpan<byte> data, int maxIdentifiers = 2048)
    {
        if (data.Length < 24 || data.Length > MaxReadBytes)
            return [];
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != GdscMagic)
            return [];

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        if (version == 0 || version > 200)
            return [];

        uint idCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        if (idCount == 0 || idCount > 65536)
            return [];

        maxIdentifiers = Math.Clamp(maxIdentifiers, 1, 4096);
        int pos = 24; // GDSC (4) + version (4) + idCount (4) + constCount (4) + lineCount (4) + tokenCount (4)
        var results = new List<string>((int)Math.Min(idCount, (uint)maxIdentifiers));
        var seen = new HashSet<string>(StringComparer.Ordinal);

        Span<byte> scratch = stackalloc byte[256];
        for (uint i = 0; i < idCount && results.Count < maxIdentifiers; i++)
        {
            if (pos + 4 > data.Length)
                break;
            uint rawLen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (rawLen == 0 || rawLen > 256 || pos + rawLen > data.Length)
                break;

            int len = (int)rawLen;
            ReadOnlySpan<byte> slice = data.Slice(pos, len);
            pos += len;
            // Godot GDSC identifiers are 4-byte aligned in standard bytecode exports; tolerate unaligned synthetic buffers too
            int pad = (4 - (len & 3)) & 3;
            if (pad > 0 && pos + pad <= data.Length)
            {
                bool allZero = true;
                for (int p = 0; p < pad; p++)
                    if (data[pos + p] != 0) { allZero = false; break; }
                if (allZero) pos += pad;
            }

            // Trim trailing NUL if present
            int effLen = len;
            while (effLen > 0 && slice[effLen - 1] == 0) effLen--;
            if (effLen <= 0) continue;

            if (TryDecodeIdentifier(slice[..effLen], scratch, out string? ident) && ident != null && seen.Add(ident))
                results.Add(ident);
        }

        return results;
    }

    static bool TryDecodeIdentifier(ReadOnlySpan<byte> bytes, Span<byte> scratch, out string? ident)
    {
        ident = null;
        if (bytes.Length == 0 || bytes.Length > scratch.Length) return false;

        // Pass 1: plain ASCII/UTF-8 identifier
        if (IsValidIdentBytes(bytes))
        {
            ident = Encoding.UTF8.GetString(bytes);
            return true;
        }

        // Pass 2: Godot 3/4 standard 0xB6 XOR mask on GDSC identifier strings
        for (int i = 0; i < bytes.Length; i++)
            scratch[i] = (byte)(bytes[i] ^ 0xB6);
        int trimmed = bytes.Length;
        while (trimmed > 0 && scratch[trimmed - 1] == 0) trimmed--;
        if (trimmed > 0 && IsValidIdentBytes(scratch[..trimmed]))
        {
            ident = Encoding.UTF8.GetString(scratch[..trimmed]);
            return true;
        }
        return false;
    }

    static bool IsValidIdentBytes(ReadOnlySpan<byte> s)
    {
        if (s.Length < 2 || s.Length > 128) return false;
        byte first = s[0];
        if (!((first is >= (byte)'A' and <= (byte)'Z') || (first is >= (byte)'a' and <= (byte)'z') || first == (byte)'_'))
            return false;
        for (int i = 1; i < s.Length; i++)
        {
            byte b = s[i];
            if (!((b is >= (byte)'A' and <= (byte)'Z') || (b is >= (byte)'a' and <= (byte)'z')
                || (b is >= (byte)'0' and <= (byte)'9') || b == (byte)'_'))
                return false;
        }
        return true;
    }

    public static IReadOnlyList<GodotScriptSymbol> ExtractGdScriptSymbols(string sourceText, int maxSymbols = 512)
    {
        if (string.IsNullOrWhiteSpace(sourceText)) return [];
        maxSymbols = Math.Clamp(maxSymbols, 1, 1024);
        var results = new List<GodotScriptSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        using var reader = new StringReader(sourceText);
        string? line;
        int linesRead = 0;
        while ((line = reader.ReadLine()) != null && results.Count < maxSymbols && linesRead < 8000)
        {
            linesRead++;
            ReadOnlySpan<char> span = line.AsSpan().TrimStart();
            if (span.IsEmpty || span[0] == '#') continue;

            // Strip Godot 4 annotations (@export, @export_range(...), @onready) and static keyword
            while (span.StartsWith("@", StringComparison.Ordinal))
            {
                int skip = SkipAnnotation(span);
                if (skip <= 0 || skip >= span.Length) { span = []; break; }
                span = span[skip..].TrimStart();
            }
            if (span.StartsWith("static ", StringComparison.Ordinal))
                span = span[7..].TrimStart();
            if (span.StartsWith("export ", StringComparison.Ordinal))
                span = span[7..].TrimStart();
            if (span.StartsWith("onready ", StringComparison.Ordinal))
                span = span[8..].TrimStart();

            if (TryMatchKeyword(span, "class_name ", "Class", out var sym)
                || TryMatchKeyword(span, "var ", "Field", out sym)
                || TryMatchKeyword(span, "const ", "Const", out sym)
                || TryMatchKeyword(span, "func ", "Method", out sym)
                || TryMatchKeyword(span, "signal ", "Signal", out sym)
                || TryMatchKeyword(span, "enum ", "Enum", out sym))
            {
                if (sym != null && seen.Add(sym.Kind + ":" + sym.Name))
                    results.Add(sym);
            }
        }
        return results;
    }

    static int SkipAnnotation(ReadOnlySpan<char> span)
    {
        int i = 1;
        while (i < span.Length && (char.IsLetterOrDigit(span[i]) || span[i] == '_')) i++;
        if (i < span.Length && span[i] == '(')
        {
            int depth = 1;
            i++;
            while (i < span.Length && depth > 0)
            {
                if (span[i] == '(') depth++;
                else if (span[i] == ')') depth--;
                i++;
            }
        }
        return i;
    }

    static bool TryMatchKeyword(ReadOnlySpan<char> line, string keyword, string kind, out GodotScriptSymbol? symbol)
    {
        symbol = null;
        if (!line.StartsWith(keyword, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> rest = line[keyword.Length..].TrimStart();
        if (rest.IsEmpty) return false;
        int end = 0;
        while (end < rest.Length && (char.IsLetterOrDigit(rest[end]) || rest[end] == '_')) end++;
        if (end < 2 || end > 128) return false;
        char first = rest[0];
        if (!(char.IsLetter(first) || first == '_')) return false;
        symbol = new GodotScriptSymbol(rest[..end].ToString(), kind);
        return true;
    }

    static readonly HashSet<string> NoisyScenePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "position", "rotation", "rotation_degrees", "scale", "skew", "transform", "global_position",
        "offset_left", "offset_top", "offset_right", "offset_bottom",
        "anchor_left", "anchor_top", "anchor_right", "anchor_bottom",
        "grow_horizontal", "grow_vertical", "size", "custom_minimum_size", "layout_mode", "anchors_preset",
        "modulate", "self_modulate", "z_index", "z_as_relative", "visible", "show_behind_parent",
        "clip_contents", "mouse_filter", "focus_mode", "size_flags_horizontal", "size_flags_vertical",
        "script", "texture", "material", "mesh", "shape", "stream", "bus", "volume_db", "pitch_scale",
        "collision_layer", "collision_mask", "layers", "light_mask", "visibility_layer",
        "process_mode", "unique_name_in_owner", "editor_description", "resource_name", "resource_local_to_scene"
    };

    /// <summary>
    /// Clean-room bounded parser for Godot text scene (.tscn) and text resource (.tres) files.
    /// Extracts [node name="..." type="..."] declarations and gameplay-relevant exported scalar properties
    /// (numbers, booleans, short strings) while skipping transform/layout/rendering boilerplate.
    /// </summary>
    public static IReadOnlyList<GodotSceneSymbol> ExtractTscnTresSymbols(string text, int maxSymbols = 512)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        maxSymbols = Math.Clamp(maxSymbols, 1, 1024);

        var results = new List<GodotSceneSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool headerSeen = false;
        string currentContainer = "";
        int linesRead = 0;

        using var reader = new StringReader(text);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) != null && results.Count < maxSymbols && linesRead < 10_000)
        {
            linesRead++;
            ReadOnlySpan<char> line = rawLine.AsSpan().Trim();
            if (line.IsEmpty || line[0] == ';') continue;

            if (!headerSeen)
            {
                if (line.StartsWith("[gd_scene", StringComparison.Ordinal) || line.StartsWith("[gd_resource", StringComparison.Ordinal))
                {
                    headerSeen = true;
                    continue;
                }
                return [];
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                if (line.StartsWith("[node ", StringComparison.Ordinal))
                {
                    string nodeName = ExtractBracketAttribute(line, "name=");
                    string nodeType = ExtractBracketAttribute(line, "type=");
                    currentContainer = nodeName.Length > 0 ? nodeName : "Node";
                    if (nodeName.Length >= 2 && seen.Add("Node:" + nodeName))
                        results.Add(new GodotSceneSymbol(nodeName, "SceneNode", nodeType.Length > 0 ? nodeType : "Node", ""));
                }
                else if (line.Equals("[resource]", StringComparison.Ordinal))
                {
                    currentContainer = "Resource";
                }
                else if (line.StartsWith("[sub_resource ", StringComparison.Ordinal))
                {
                    string subType = ExtractBracketAttribute(line, "type=");
                    currentContainer = subType.Length > 0 ? "SubResource:" + subType : "SubResource";
                }
                else
                {
                    currentContainer = "";
                }
                continue;
            }

            if (currentContainer.Length == 0) continue;
            int eq = line.IndexOf('=');
            if (eq <= 1 || eq >= line.Length - 1) continue;

            ReadOnlySpan<char> keySpan = line[..eq].Trim();
            if (keySpan.Length < 2 || keySpan.Length > 96) continue;
            if (!IsValidPropertyIdent(keySpan)) continue;
            string key = keySpan.ToString();
            if (NoisyScenePropertyNames.Contains(key)
                || key.StartsWith("theme_override_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("metadata/", StringComparison.OrdinalIgnoreCase))
                continue;

            ReadOnlySpan<char> valSpan = line[(eq + 1)..].Trim();
            if (valSpan.IsEmpty || valSpan.Length > 64) continue;
            if (valSpan.StartsWith("ExtResource(", StringComparison.Ordinal)
                || valSpan.StartsWith("SubResource(", StringComparison.Ordinal)
                || valSpan.StartsWith("Packed", StringComparison.Ordinal)
                || valSpan.StartsWith("NodePath(", StringComparison.Ordinal)
                || valSpan.StartsWith("Color(", StringComparison.Ordinal)
                || valSpan.StartsWith("Vector", StringComparison.Ordinal)
                || valSpan.StartsWith("Transform", StringComparison.Ordinal)
                || valSpan.StartsWith("Rect2(", StringComparison.Ordinal))
                continue;

            if (!LooksLikeScalarValue(valSpan)) continue;
            string valPreview = valSpan.ToString();
            if (seen.Add("Prop:" + currentContainer + ":" + key))
                results.Add(new GodotSceneSymbol(key, "SceneProperty", currentContainer, valPreview));
        }

        return results;
    }

    static string ExtractBracketAttribute(ReadOnlySpan<char> header, string attrPrefix)
    {
        int idx = header.IndexOf(attrPrefix, StringComparison.Ordinal);
        if (idx < 0) return "";
        int start = idx + attrPrefix.Length;
        if (start >= header.Length || header[start] != '"') return "";
        start++;
        int end = header[start..].IndexOf('"');
        if (end <= 0 || end > 128) return "";
        return header.Slice(start, end).ToString();
    }

    static bool IsValidPropertyIdent(ReadOnlySpan<char> s)
    {
        char first = s[0];
        if (!(char.IsLetter(first) || first == '_')) return false;
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '/')) return false;
        }
        return true;
    }

    static bool LooksLikeScalarValue(ReadOnlySpan<char> v)
    {
        if (v.Equals("true", StringComparison.Ordinal) || v.Equals("false", StringComparison.Ordinal))
            return true;
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
            return v.Length <= 48;
        int i = 0;
        if (v[0] is '+' or '-') i++;
        if (i >= v.Length) return false;
        bool hasDigit = false;
        bool hasDot = false;
        for (; i < v.Length; i++)
        {
            char c = v[i];
            if (c is >= '0' and <= '9') { hasDigit = true; continue; }
            if (c == '.' && !hasDot) { hasDot = true; continue; }
            return false;
        }
        return hasDigit;
    }
}
