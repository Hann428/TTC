using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.DataTables;

public static class GameDataTableParser
{
    public const int MaximumBytes = SaveFormatDetector.MaximumBytes;
    internal static int Budget(string path) => Path.GetExtension(path).ToLowerInvariant() is ".csv" or ".tsv" ? MaximumBytes : 4*1024*1024;
    public const int MaximumZipArchiveBytes = 64 * 1024 * 1024;
    public const string ZipEntrySeparator = "::";
    const int MaximumFields = 100_000;
    static readonly JsonSerializerOptions LiteralText = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static bool TrySplitZipEntryPath(string path, out string zipPath, out string entryPath)
    {
        zipPath = "";
        entryPath = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        int sep = path.IndexOf(ZipEntrySeparator, Math.Min(3, path.Length), StringComparison.Ordinal);
        if (sep <= 0 || sep + ZipEntrySeparator.Length >= path.Length) return false;
        string candidateZip = path[..sep];
        string candidateEntry = path[(sep + ZipEntrySeparator.Length)..];
        if (!candidateZip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
        if (candidateZip.Split('/','\\').Contains("..") || candidateZip.Contains("::",StringComparison.Ordinal)
            || !ArchiveEntryPolicy.SafeName(candidateEntry)) return false;
        zipPath = candidateZip;
        entryPath = candidateEntry;
        return true;
    }

    public static GameDataTableDocument Open(string path)
    {
        if (TrySplitZipEntryPath(path, out string zipPath, out string entryPath))
        {
            string normZip = SavePaths.Normalize(zipPath);
            SavePaths.CheckLinks(normZip);
            if (new FileInfo(normZip).Length > MaximumZipArchiveBytes)
                throw new InvalidDataException("ZIP 数据包超过 64 MiB 上限。");
            var archiveSnapshot = SaveFormatDetector.ReadSnapshot(normZip, MaximumZipArchiveBytes);
            byte[] entryBytes = ReadZipEntryBytes(archiveSnapshot.Bytes, entryPath);
            var entrySnapshot = new SaveFileSnapshot(entryBytes, archiveSnapshot.LastWriteUtc, SaveFileSnapshot.Hash(entryBytes));
            string virtualPath = normZip + ZipEntrySeparator + entryPath;
            var doc = Parse(virtualPath, entrySnapshot);
            return new GameDataTableDocument(doc.FilePath, doc.Snapshot, doc.Text, doc.Format, doc.Records, doc.Slots)
            {
                ArchiveSnapshot = archiveSnapshot,
                ZipArchivePath = normZip,
                ZipEntryPath = entryPath
            };
        }

        if (path.Contains(ZipEntrySeparator,StringComparison.Ordinal)) throw new InvalidDataException("压缩包路径无效。");
        path = SavePaths.Normalize(path);
        SavePaths.CheckLinks(path);
        if (new FileInfo(path).Length > Budget(path)) throw new InvalidDataException("数据表超出此格式大小上限。");
        var snapshot = SaveFormatDetector.ReadSnapshot(path);
        return Parse(path, snapshot);
    }

    internal static byte[] ReadZipEntryBytes(byte[] zipBytes, string entryPath)
    {
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        if (!ArchiveEntryPolicy.SafeName(entryPath) || archive.Entries.Count > ArchiveEntryPolicy.MaximumEntries)
            throw new InvalidDataException("压缩包中的路径无效或文件过多。");
        var matches = archive.Entries.Where(e => e.FullName.Equals(entryPath,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches is not [var entry] || entry.Length <= 0)
            throw new InvalidDataException("压缩包内的数据表不存在、重名或为空。");
        return ArchiveEntryPolicy.Read(entry,MaximumBytes);
    }

    internal static GameDataTableDocument Parse(string path, SaveFileSnapshot snapshot)
    {
        if (snapshot.Bytes.Length > Budget(path)) throw new InvalidDataException("数据表超出此格式大小上限。");
        try
        {
            var text = TableText.Decode(snapshot.Bytes);
            string extSource = TrySplitZipEntryPath(path, out _, out string entryPath) ? entryPath : path;
            string extension = Path.GetExtension(extSource).ToLowerInvariant();
            string start = text.Value.TrimStart();
            var builder = new Builder(path, snapshot, text);
            if (extension is ".csv" or ".tsv") return builder.Delimited(extension == ".tsv" ? '\t' : CsvDelimiter(text.Value));
            if (extension == ".toml") return builder.Toml();
            if (extension is ".yaml" or ".yml") return builder.Yaml();
            if (extension == ".json" || start.StartsWith('{') || start.StartsWith('[') && LooksLikeJson(start)) return builder.Json();
            if (extension == ".xml" || start.StartsWith('<')) return builder.Xml();
            if (!start.StartsWith('[') && !text.Value.Contains('='))
            {
                string first = text.Value.Split('\n', 2)[0];
                if (first.Contains('\t')) return builder.Delimited('\t');
                if (first.Contains('|')) return builder.Delimited('|');
                if (first.Contains(',')) return builder.Delimited(',');
            }
            return builder.Kv();
        }
        catch (Exception ex) when (ex is JsonException or XmlException or ArgumentException or InvalidOperationException)
        { throw new InvalidDataException("数据表格式或编码不完整，未开放写入。", ex); }
    }

    static char CsvDelimiter(string source)
    {
        bool quoted=false;
        char delimiter='\0';
        foreach (char c in source)
        {
            if (c=='"') quoted=!quoted; // doubled quotes toggle twice, including in multiline headers
            if (quoted) continue;
            if (c is '\r' or '\n')
            {
                if (delimiter!=0) break;
                continue;
            }
            if (c is not (',' or ';')) continue;
            if (delimiter!=0 && delimiter!=c)
                throw new InvalidDataException("表头混用了逗号和分号，无法确定分列方式。");
            delimiter=c;
        }
        return delimiter==0 ? ',' : delimiter;
    }

    static bool LooksLikeJson(string value) => value.Length > 1 && value.AsSpan(1).TrimStart() is var next
        && (next.IsEmpty || next[0] is '{' or '[' or '"' or ']' || char.IsAsciiDigit(next[0]));

    sealed class Builder(string path, SaveFileSnapshot snapshot, TableText text)
    {
        readonly List<GameDataTableRecord> records = [];
        readonly Dictionary<string, TableSlot> slots = new(StringComparer.Ordinal);
        readonly Dictionary<string, int> sections = new(StringComparer.Ordinal);
        int byteCursor;
        int fieldBudget = MaximumFields;

        sealed class Record(int index, string id, string section)
        {
            internal int Index = index;
            internal string Id = id, Section = section;
            internal List<GameDataTableField> Fields = [];
        }

        Record New(string section)
        {
            int n = sections.GetValueOrDefault(section);
            sections[section] = n + 1;
            return new(records.Count, $"{section}[{n}]", section);
        }

        static readonly string[] TitleFields = ["code","name","id","title","defName","index"];

        void Finish(Record record)
        {
            if (record.Fields.Count == 0) return;
            string? title = null;
            foreach (string key in TitleFields)
            {
                foreach (var field in record.Fields)
                {
                    if (!field.Name.Equals(key,StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrWhiteSpace(field.OriginalValue)) title=field.OriginalValue;
                    break;
                }
                if (title!=null) break;
            }
            records.Add(new(records.Count, record.Id, record.Section, title ?? $"[{record.Section}] #{records.Count + 1}", record.Fields.AsReadOnly()));
        }

        void Add(Record record, string name, string value, int line, int column, int offset, int length, Func<string, byte[]> encode, string? type = null)
        {
            if (slots.Count >= fieldBudget || name.Length > 1024 || value.Length > MaximumBytes)
                throw new InvalidDataException("数据表字段数量或长度超出范围。");
            string id = record.Id + "/" + record.Fields.Count.ToString(CultureInfo.InvariantCulture);
            var field = new GameDataTableField(id, name, type ?? GameDataTableField.Classify(value), value, line, column);
            record.Fields.Add(field);
            slots.Add(id, new(field, offset, length, encode));
        }

        GameDataTableDocument Document(GameDataTableFormat format)
        {
            if (slots.Count == 0) throw new InvalidDataException("未发现结构化标量字段。");
            return new(path, snapshot, text, format, records.AsReadOnly(), new ReadOnlyDictionary<string, TableSlot>(slots));
        }

        internal GameDataTableDocument Kv()
        {
            Record? current = null;
            int pos = 0, lineNumber = 1;
            byteCursor = text.Bom.Length;
            while (pos < text.Value.Length)
            {
                int end = pos;
                while (end < text.Value.Length && text.Value[end] is not ('\r' or '\n')) end++;
                string line = text.Value[pos..end], trim = line.Trim();
                if (trim.Length > 0 && !trim.StartsWith(';') && !trim.StartsWith('#') && !trim.StartsWith("//", StringComparison.Ordinal))
                {
                    if (trim.StartsWith('['))
                    {
                        int close = trim.IndexOf(']');
                        if (close <= 1 || string.IsNullOrWhiteSpace(trim[1..close])
                            || trim[(close + 1)..].TrimStart() is var tail && tail.Length > 0
                            && !tail.StartsWith(';') && !tail.StartsWith('#') && !tail.StartsWith("//", StringComparison.Ordinal))
                            throw new InvalidDataException("分节头不完整。");
                        if (current != null) Finish(current);
                        current = New(trim[1..close].Trim());
                    }
                    else
                    {
                        int equal = line.IndexOf('=');
                        if (equal > 0)
                        {
                            current ??= New("Global");
                            string key = line[..equal].Trim();
                            if (key.Length == 0) throw new InvalidDataException("空字段名。");
                            int first = equal + 1;
                            while (first < line.Length && char.IsWhiteSpace(line[first])) first++;
                            int last = CommentStart(line, first);
                            while (last > first && char.IsWhiteSpace(line[last - 1])) last--;
                            string value = line[first..last];
                            bool touchesInlineComment = first == last && last < line.Length && !char.IsWhiteSpace(line[last]);
                            int offset = byteCursor + text.Encoding.GetByteCount(line.AsSpan(0, first));
                            Add(current, key, value, lineNumber, -1, offset, text.Encoding.GetByteCount(value), v =>
                            {
                                if (v != v.Trim() || v.Any(char.IsControl) || CommentStart(v, 0) != v.Length)
                                    throw new InvalidDataException("KV 目标不能引入新行、注释或两端空白。");
                                string encoded = touchesInlineComment && v.Length > 0 ? v + " " : v;
                                return text.Encoding.GetBytes(encoded);
                            });
                        }
                    }
                }
                int next = end;
                // Preserve even legacy CR CR LF exactly; the entire terminator is one source line.
                while (next < text.Value.Length && text.Value[next] == '\r') next++;
                if (next < text.Value.Length && text.Value[next] == '\n') next++;
                byteCursor += text.Encoding.GetByteCount(text.Value.AsSpan(pos, next - pos));
                pos = next; lineNumber++;
            }
            if (current != null) Finish(current);
            return Document(GameDataTableFormat.SectionKeyValue);
        }

        static int CommentStart(string line, int start)
        {
            char quote = '\0';
            for (int i = start; i < line.Length; i++)
            {
                char ch = line[i];
                if (quote != '\0') { if (ch == '\\') i++; else if (ch == quote) quote = '\0'; }
                else if (ch is '"' or '\'' && (i == start || char.IsWhiteSpace(line[i - 1]))) quote = ch;
                else if ((ch is ';' or '#' || ch == '/' && i + 1 < line.Length && line[i + 1] == '/')
                    && (i == start || char.IsWhiteSpace(line[i - 1]))) return i;
            }
            if (quote != '\0') throw new InvalidDataException("KV 引号未闭合。");
            return line.Length;
        }

        readonly record struct Cell(string Value, int Offset, int Length, int Line, bool Quoted);

        internal GameDataTableDocument Delimited(char delimiter)
        {
            fieldBudget = delimiter is ',' or ';' or '\t' ? 1_000_000 : 2*MaximumFields;
            var rows = new List<List<Cell>>();
            var row = new List<Cell>();
            int pos = 0, line = 1, bytes = text.Bom.Length;
            int cellsRead = 0;
            while (pos < text.Value.Length)
            {
                if (++cellsRead > fieldBudget + (rows.Count==0 ? 0 : rows[0].Count)) throw new InvalidDataException("表格单元格过多。");
                int begin = pos, beginLine = line;
                bool quoted = text.Value[pos] == '"';
                string decoded;
                if (quoted)
                {
                    var value = new StringBuilder();
                    pos++; bool closed = false;
                    while (pos < text.Value.Length)
                    {
                        char ch = text.Value[pos++];
                        if (ch == '"')
                        {
                            if (pos < text.Value.Length && text.Value[pos] == '"') { value.Append('"'); pos++; }
                            else { closed = true; break; }
                        }
                        else { value.Append(ch); if (ch == '\n') line++; }
                    }
                    decoded=value.ToString();
                    if (!closed || pos < text.Value.Length && text.Value[pos] != delimiter && text.Value[pos] is not ('\r' or '\n'))
                        throw new InvalidDataException("表格引号未闭合或包含意外后缀。");
                }
                else
                {
                    while (pos < text.Value.Length && text.Value[pos] != delimiter && text.Value[pos] is not ('\r' or '\n'))
                    {
                        if (text.Value[pos] == '"') throw new InvalidDataException("表格引号只能出现在单元格开头。");
                        pos++;
                    }
                    decoded=text.Value[begin..pos];
                }
                int length = text.Encoding.GetByteCount(text.Value.AsSpan(begin, pos - begin));
                row.Add(new(decoded, bytes, length, beginLine, quoted)); bytes += length;
                if (pos < text.Value.Length && text.Value[pos] == delimiter)
                {
                    bytes += text.Encoding.GetByteCount(text.Value.AsSpan(pos++, 1));
                    if (pos == text.Value.Length || text.Value[pos] is '\r' or '\n') row.Add(new("", bytes, 0, line, false));
                    else continue;
                }
                int newline = pos;
                while (pos < text.Value.Length && text.Value[pos] == '\r') pos++;
                if (pos < text.Value.Length && text.Value[pos] == '\n') pos++;
                bytes += text.Encoding.GetByteCount(text.Value.AsSpan(newline, pos - newline));
                if (pos > newline) line++;
                if (row.Count > 1 || row.Any(c => c.Value.Length > 0)) rows.Add(row);
                row = [];
            }
            bool ids = delimiter == '|' && rows.Count > 0
                && rows.All(r => r.Count == 2 && long.TryParse(r[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
            if (rows.Count < (ids ? 1 : 2) || rows[0].Count < 2) throw new InvalidDataException("表格缺少表头或数据行。");
            string[] headers = ids ? ["id", "name"] : rows[0].Select(c => c.Value).ToArray();
            if (!ids && (headers.Any(string.IsNullOrWhiteSpace) || headers.Distinct(StringComparer.Ordinal).Count()!=headers.Length))
                throw new InvalidDataException("表头不能为空或重复。");
            int rowCount = rows.Count - (ids ? 0 : 1);
            if ((long)rowCount*headers.Length > fieldBudget) throw new InvalidDataException("表格单元格过多。");
            records.EnsureCapacity(rowCount);
            slots.EnsureCapacity(rowCount*headers.Length);
            foreach (var cells in rows.Skip(ids ? 0 : 1))
            {
                if (cells.Count != headers.Length) throw new InvalidDataException("表格列数与表头不一致。");
                var record = New("row");
                for (int i = 0; i < cells.Count; i++)
                {
                    var cell = cells[i];
                    Add(record, headers[i], cell.Value, cell.Line, i, cell.Offset, cell.Length, target =>
                    {
                        string escaped = cell.Quoted || target.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0
                            ? "\"" + target.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : target;
                        return text.Encoding.GetBytes(escaped);
                    });
                }
                Finish(record);
            }
            return Document(ids ? GameDataTableFormat.IdNames : delimiter == '\t' ? GameDataTableFormat.Tsv : GameDataTableFormat.Csv);
        }

        // TOML 1.0 numeric configuration subset. Only single-line values, inline tables and arrays
        // get source spans. Reject ambiguous paths, unsupported literal types and incomplete arrays.
        static readonly System.Text.RegularExpressions.Regex TomlNumber = new(
            @"\A[+-]?(0|[1-9](_?[0-9])*)(\.[0-9](_?[0-9])*)?([eE][+-]?[0-9](_?[0-9])*)?\z",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);

        internal GameDataTableDocument Toml()
        {
            if (text.Encoding.CodePage != Encoding.UTF8.CodePage) throw InvalidConfig();
            var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
            var ordinal = new Dictionary<string, int>(StringComparer.Ordinal);
            string section = "";
            Record record = New("root");
            foreach (var row in ConfigLines())
            {
                string line = row.Text;
                int pos = row.Indent;
                bool header = line[pos] == '[';
                bool arrayTable = header && line.AsSpan(pos).StartsWith("[[", StringComparison.Ordinal);
                if (header) pos += arrayTable ? 2 : 1;
                string prefix = header ? "" : section;
                var keys = new List<string>();
                while (true)
                {
                    Spaces();
                    if (pos == line.Length || keys.Count == 32) throw InvalidConfig();
                    string key;
                    if (line[pos] is '"' or '\'') key = Quoted();
                    else
                    {
                        int begin = pos;
                        while (pos < line.Length && (char.IsAsciiLetterOrDigit(line[pos]) || line[pos] is '_' or '-')) pos++;
                        key = line[begin..pos];
                    }
                    if (key.Length is 0 or > 256 || key.Any(c => c is '/' or '[' or ']' || char.IsControl(c)))
                        throw InvalidConfig();
                    string path = prefix + "/" + key;
                    if (path.Length > 768 || definitions.Count >= MaximumFields) throw InvalidConfig();
                    keys.Add(key);
                    Spaces();
                    string? prior = definitions.GetValueOrDefault(path);
                    if (Eat('.'))
                    {
                        if (prior == "value" || !header && prior is "table" or "array") throw InvalidConfig();
                        if (prior == null || !header && prior == "implicit")
                            definitions[path] = header ? "implicit" : "dotted";
                        prefix = prior == "array" ? path + $"[{ordinal[path]}]" : path;
                        continue;
                    }
                    if (header)
                    {
                        if (!Eat(']') || arrayTable && !Eat(']')) throw InvalidConfig();
                        End();
                        if (arrayTable)
                        {
                            if (prior is not (null or "array")) throw InvalidConfig();
                            int index = ordinal[path] = ordinal.GetValueOrDefault(path) + 1;
                            section = path + $"[{index}]";
                            definitions[path] = "array";
                        }
                        else
                        {
                            if (prior is not (null or "implicit")) throw InvalidConfig();
                            section = path;
                            definitions[path] = "table";
                        }
                        Finish(record);
                        record = New(section[1..]);
                    }
                    else
                    {
                        if (prior != null || !Eat('=')) throw InvalidConfig();
                        definitions[path] = "value";
                        string field = string.Join(".", keys);
                        int cursor = 0, offset = row.Offset;
                        Value(field,0,ref cursor,ref offset);
                        End();
                    }
                    break;
                }

                bool Eat(char ch)
                {
                    if (pos >= line.Length || line[pos] != ch) return false;
                    pos++;
                    return true;
                }

                void Spaces()
                {
                    while (pos < line.Length && line[pos] is ' ' or '\t') pos++;
                }

                void End()
                {
                    Spaces();
                    if (pos < line.Length && line[pos] != '#') throw InvalidConfig();
                }

                string Quoted()
                {
                    int start = pos;
                    char quote = line[pos++];
                    while (pos < line.Length)
                    {
                        char c = line[pos++];
                        if (c == quote)
                            return quote == '\'' ? line[(start + 1)..(pos - 1)] : JsonSerializer.Deserialize<string>(line[start..pos])!;
                        if (c == '\\' && quote == '"' && (pos >= line.Length || line[pos++] == '/')) throw InvalidConfig();
                    }
                    throw InvalidConfig();
                }

                void Value(string name,int depth,ref int cursor,ref int offset)
                {
                    if (depth>24 || name.Length>768) throw InvalidConfig();
                    Spaces();
                    bool table=Eat('{');
                    if (!table && !Eat('[')) { Scalar(name,ref cursor,ref offset); return; }
                    var members = table ? new HashSet<string>(StringComparer.Ordinal) : null;
                    char end=table ? '}' : ']';
                    int index=0;
                    Spaces();
                    if (Eat(end)) return;
                    while (true)
                    {
                        string child;
                        if (table)
                        {
                            int begin=pos;
                            while (pos<line.Length && (char.IsAsciiLetterOrDigit(line[pos]) || line[pos] is '_' or '-')) pos++;
                            string key=line[begin..pos];
                            if (key.Length is 0 or >256 || !members!.Add(key)) throw InvalidConfig();
                            Spaces();
                            if (!Eat('=')) throw InvalidConfig();
                            child=name+"."+key;
                        }
                        else child=name+$"[{index++}]";
                        Value(child,depth+1,ref cursor,ref offset);
                        Spaces();
                        if (Eat(end)) break;
                        if (!Eat(',')) throw InvalidConfig();
                        Spaces();
                        if (!table && Eat(end)) break;
                    }
                }

                void Scalar(string name, ref int cursor, ref int offset)
                {
                    if (pos == line.Length) throw InvalidConfig();
                    int start = pos;
                    string value, type;
                    if (line[pos] is '"' or '\'')
                    {
                        type = "Text";
                        value = Quoted();
                    }
                    else
                    {
                        while (pos < line.Length && line[pos] is not (' ' or '\t' or '#' or ',' or ']' or '}')) pos++;
                        string raw = line[start..pos];
                        if (raw is "true" or "false") { value = raw; type = "Boolean"; }
                        else
                        {
                            if (!TomlNumber.IsMatch(raw)) throw InvalidConfig();
                            value = raw.Replace("_", "", StringComparison.Ordinal);
                            type = value.AsSpan().IndexOfAny('.', 'e', 'E') < 0 ? "Integer" : "Float";
                            if (type == "Integer" && !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                                || type == "Float" && GameDataTableField.Classify(value) != "Float") throw InvalidConfig();
                        }
                    }
                    offset += text.Encoding.GetByteCount(line.AsSpan(cursor, start - cursor));
                    cursor = start;
                    Add(record, name, value, row.Number, -1, offset, text.Encoding.GetByteCount(line.AsSpan(start, pos - start)),
                        target => text.Encoding.GetBytes(type == "Text" ? TomlString(target) : target), type);
                }
            }
            Finish(record);
            return Document(GameDataTableFormat.Toml);
        }

        static string TomlString(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal) + "\"";

        // Keep source byte offsets. No implicit objects, aliases, directives, flow values or block strings.
        sealed record ConfigLine(string Text, int Number, int Offset, int Indent);

        IEnumerable<ConfigLine> ConfigLines()
        {
            int cursor = text.Bom.Length, number = 0, pos = 0, count = 0;
            while (pos < text.Value.Length)
            {
                number++;
                int end = pos;
                while (end < text.Value.Length && text.Value[end] is not ('\r' or '\n')) end++;
                if (end - pos > 65536) throw InvalidConfig();
                string line = text.Value[pos..end];
                int next = end;
                if (next < text.Value.Length && text.Value[next] == '\r') next++;
                if (next < text.Value.Length && text.Value[next] == '\n') next++;
                int offset = cursor;
                cursor += text.Encoding.GetByteCount(text.Value.AsSpan(pos, next - pos));
                pos = next;
                if (line.Any(c => char.IsControl(c) && c != '\t')) throw InvalidConfig();
                int indent = line.Length - line.TrimStart(' ', '\t').Length;
                if (indent == line.Length || line[indent] == '#') continue;
                if (++count > MaximumFields) throw InvalidConfig();
                yield return new(line, number, offset, indent);
            }
        }

        static InvalidDataException InvalidConfig() => new("数据表键名、缩进或标量超出支持范围。");

        static bool ContainsReference(string line)
        {
            char quote='\0';
            for (int i=0;i<line.Length;i++)
            {
                char c=line[i];
                if (quote!=0)
                {
                    if (c=='\\' && quote=='"') i++;
                    else if (c==quote) quote='\0';
                    continue;
                }
                bool start=i==0 || char.IsWhiteSpace(line[i-1]) || line[i-1] is ':' or '[' or '{' or ',';
                if (!start) continue;
                if (c=='#') break;
                if (c is '&' or '*') return true;
                if (c is '\'' or '"') quote=c;
            }
            return false;
        }

        internal GameDataTableDocument Yaml()
        {
            var lines = ConfigLines().ToList();
            // The same value can have multiple consumers. Do not offer even adjacent edits.
            foreach (var line in lines)
                if (ContainsReference(line.Text))
                    throw new InvalidDataException("只读。多处内容可能引用同一组数值，请保留原文件。");
            int at = 0, document = 0;
            while (at < lines.Count)
            {
                if (Marker("---")) at++;
                if (at == lines.Count || lines[at].Indent != 0 || Marker("---") || Marker("...")) throw InvalidConfig();
                ParseBlock(0, ++document == 1 ? "row" : $"doc{document}", 0);
                if (Marker("...")) at++;
                if (at < lines.Count && !Marker("---")) throw InvalidConfig();
            }
            return Document(GameDataTableFormat.Yaml);

            bool Marker(string marker) => at < lines.Count && lines[at].Indent == 0 &&
                (lines[at].Text.TrimEnd() == marker || lines[at].Text.StartsWith(marker + " #", StringComparison.Ordinal));

            void ParseBlock(int indent, string path, int depth)
            {
                if (depth > 32 || path.Length > 768) throw InvalidConfig();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                bool sequence = lines[at].Text.AsSpan(indent).StartsWith("- ", StringComparison.Ordinal);
                int contentIndent = indent + (sequence ? 2 : 0), item = -1;
                Record? record = null;
                while (at < lines.Count && !Marker("---") && !Marker("..."))
                {
                    var current = lines[at];
                    string line = current.Text;
                    if (current.Indent < indent) break;
                    if (line.Contains('\t')) throw InvalidConfig();
                    bool first = current.Indent == indent && line.AsSpan(indent).StartsWith("- ", StringComparison.Ordinal);
                    if (first)
                    {
                        if (!sequence) throw InvalidConfig();
                        item++;
                        keys.Clear();
                        if (record != null) Finish(record);
                        record = null;
                    }
                    else if (current.Indent != contentIndent || sequence && item < 0) throw InvalidConfig();
                    int start = contentIndent;
                    if (line.Length <= start || char.IsWhiteSpace(line[start])) throw InvalidConfig();
                    int colon = line.IndexOf(':', start);
                    if (colon <= start || colon + 1 < line.Length && line[colon + 1] != ' ') throw InvalidConfig();
                    string key = line[start..colon].TrimEnd();
                    if (key.Length is 0 or > 256 || !key.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.')
                        || !keys.Add(key)) throw InvalidConfig();
                    at++;
                    int begin = colon + 1;
                    while (begin < line.Length && line[begin] == ' ') begin++;
                    if ((begin == line.Length || line[begin] == '#') && at < lines.Count && lines[at].Indent > contentIndent)
                    {
                        string parent = sequence ? $"{path}[{item}]" : path;
                        ParseBlock(lines[at].Indent, parent + "/" + key, depth + 1);
                        continue;
                    }
                    record ??= New(path);
                    YamlValue(record, key, current, begin);
                }
                if (record != null) Finish(record);
            }
        }

        void YamlValue(Record record, string key, ConfigLine current, int begin)
        {
            var (line, number, lineOffset, _) = current;
            int stop = begin;
            char quote = begin < line.Length && line[begin] is '\'' or '"' ? line[begin] : '\0';
            if (quote != '\0')
            {
                stop++;
                bool closed = false;
                while (stop < line.Length)
                {
                    char c = line[stop++];
                    if (quote == '"' && c == '\\' && stop < line.Length) { stop++; continue; }
                    if (c != quote) continue;
                    if (quote == '\'' && stop < line.Length && line[stop] == '\'') { stop++; continue; }
                    closed = true; break;
                }
                if (!closed || (stop < line.Length && line[stop] != ' ') ||
                    line[stop..].Trim() is { Length: > 0 } tail && !tail.StartsWith('#'))
                    throw new InvalidDataException("YAML 引号或注释不完整。");
            }
            else
            {
                while (stop < line.Length && !(line[stop] == '#' && (stop == begin || line[stop - 1] == ' '))) stop++;
                while (stop > begin && line[stop - 1] == ' ') stop--;
            }
            string token = line[begin..stop];
            if (quote == '\0' && token.Length > 0 && ("!&*|>{[}%@".Contains(token[0])
                || token.Contains(": ", StringComparison.Ordinal) || token.StartsWith("- ", StringComparison.Ordinal)
                || token.EndsWith(':') || token.Contains('\t')))
                throw new InvalidDataException("YAML 复杂节点不开放编辑。");
            string value = quote switch
            {
                '"' => JsonSerializer.Deserialize<string>(token)!,
                '\'' => token[1..^1].Replace("''", "'", StringComparison.Ordinal),
                _ => token
            };
            string type = quote != '\0' ? "Text" : token is "" or "~" or "null" or "Null" or "NULL"
                ? "Null" : GameDataTableField.Classify(token);
            int offset = lineOffset + text.Encoding.GetByteCount(line.AsSpan(0, begin));
            Add(record, key, value, number, -1, offset, text.Encoding.GetByteCount(token), target =>
            {
                if (type == "Null") throw new InvalidDataException("YAML 空节点不可更改类型。");
                return text.Encoding.GetBytes(type != "Text" ? target : quote == '\'' && !target.Any(char.IsControl)
                    ? "'" + target.Replace("'", "''", StringComparison.Ordinal) + "'" : JsonSerializer.Serialize(target, LiteralText));
            }, type);
        }

        // Map UTF-8 token offsets to source bytes in one pass, including UTF-16 and legacy encodings.
        Queue<(int Offset, int Size)> JsonSpans()
        {
            byte[] data = Encoding.UTF8.GetBytes(text.Value);
            var reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 48 });
            var positions = new Queue<(int, int)>();
            int utf8 = 0, source = text.Bom.Length, chars = 0;
            int Advance(int end)
            {
                int count = Encoding.UTF8.GetCharCount(data, utf8, end - utf8);
                source += text.Encoding.GetByteCount(text.Value.AsSpan(chars, count));
                chars += count;
                utf8 = end;
                return source;
            }
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.StartArray or JsonTokenType.EndArray
                    or JsonTokenType.StartObject or JsonTokenType.EndObject) continue;
                if (positions.Count >= fieldBudget) throw new InvalidDataException("JSON 字段过多。");
                int offset = Advance((int)reader.TokenStartIndex);
                positions.Enqueue((offset, Advance((int)reader.BytesConsumed) - offset));
            }
            return positions;
        }

        // Flat UTF-8 arrays need neither a JsonNode graph nor a second queue of offsets.
        // Confirm shape and exact capacities before mutating this builder so a nested row
        // can still fall back to the full grammar without any partially registered slots.
        GameDataTableDocument? FlatRows()
        {
            if (text.Encoding.CodePage != Encoding.UTF8.CodePage) return null;
            int bom = text.Bom.Length;
            var input = snapshot.Bytes.AsSpan(bom);
            var scan = new Utf8JsonReader(input, new JsonReaderOptions { MaxDepth = 48 });
            if (!scan.Read() || scan.TokenType != JsonTokenType.StartArray) return null;
            int count=0, fields=0;
            while (scan.Read())
            {
                switch (scan.TokenType)
                {
                    case JsonTokenType.StartObject when scan.CurrentDepth == 1: count++; break;
                    case JsonTokenType.EndObject when scan.CurrentDepth == 1:
                    case JsonTokenType.EndArray when scan.CurrentDepth == 0:
                    case JsonTokenType.PropertyName when scan.CurrentDepth == 2: break;
                    case JsonTokenType.StartObject or JsonTokenType.StartArray: return null;
                    default:
                        if (scan.CurrentDepth != 2) return null;
                        if (++fields > fieldBudget) throw new InvalidDataException("JSON 字段过多。");
                        break;
                }
            }
            if (fields==0 || count>fieldBudget) throw new InvalidDataException("没有有效数据或记录超限。");
            records.EnsureCapacity(count);
            slots.EnsureCapacity(fields);
            Func<string,byte[]> rawEncoder = text.Encoding.GetBytes;
            Func<string,byte[]> stringEncoder = target => text.Encoding.GetBytes(JsonSerializer.Serialize(target,LiteralText));
            var reader = new Utf8JsonReader(input, new JsonReaderOptions { MaxDepth = 48 });
            var names = new HashSet<string>(StringComparer.Ordinal);
            reader.Read();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var record=New("record");
                names.Clear();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    string key=reader.GetString()!;
                    if (!names.Add(key) || !reader.Read()) throw new InvalidDataException("重复或残缺的 JSON 列。");
                    bool quoted=reader.TokenType==JsonTokenType.String;
                    string value=quoted ? reader.GetString()! : Encoding.UTF8.GetString(reader.ValueSpan);
                    string type=reader.TokenType switch
                    {
                        JsonTokenType.True or JsonTokenType.False => "Boolean",
                        JsonTokenType.String => "Text",
                        JsonTokenType.Null => "Null",
                        _ => GameDataTableField.Classify(value)
                    };
                    if (!quoted && type=="Text") throw new InvalidDataException("JSON 数值超出有限标量范围。");
                    int start=checked((int)reader.TokenStartIndex);
                    Add(record,key,value,0,-1,bom+start,checked((int)reader.BytesConsumed-start),
                        quoted ? stringEncoder : rawEncoder,type);
                }
                Finish(record);
            }
            return Document(GameDataTableFormat.Json);
        }

        internal GameDataTableDocument Json()
        {
            fieldBudget = 2*MaximumFields;
            if (FlatRows() is { } flat) return flat;
            var options = new JsonNodeOptions { PropertyNameCaseInsensitive = false };
            var root = JsonNode.Parse(text.Value, options, new JsonDocumentOptions { MaxDepth = 48 })
                ?? throw new InvalidDataException("JSON 空节点没有记录。");
            var spans = JsonSpans();
            slots.EnsureCapacity(spans.Count);
            void Walk(JsonNode? node, Record record, string name, int depth)
            {
                if (depth > 48) throw new InvalidDataException("JSON 层级超出上限。");
                if (node is JsonObject obj)
                {
                    foreach (var entry in obj) Walk(entry.Value, record, name.Length == 0 ? entry.Key : name + "/" + entry.Key, depth + 1);
                }
                else if (node is JsonArray array)
                {
                    for (int i = 0; i < array.Count; i++) Walk(array[i], record, name + $"[{i}]", depth + 1);
                }
                else
                {
                    string raw = node is JsonValue scalar && scalar.TryGetValue<string>(out string? s) ? s :
                        node is JsonValue v && v.TryGetValue<JsonElement>(out var element) ? element.GetRawText() :
                        node?.ToJsonString() ?? "null";
                    bool top = ReferenceEquals(node,root);
                    string type = node == null ? "Null" : node.GetValueKind() switch
                    { JsonValueKind.String => "Text", JsonValueKind.True or JsonValueKind.False => "Boolean", _ => GameDataTableField.Classify(raw) };
                    if (node?.GetValueKind() == JsonValueKind.Number && type == "Text")
                        throw new InvalidDataException("JSON 数值超出有限标量范围。");
                    var (offset, size) = spans.Dequeue();
                    Add(record, name, raw, 0, -1, offset, size, target =>
                    {
                        if (top) throw new InvalidDataException("顶层标量不支持写入。");
                        return text.Encoding.GetBytes(type == "Text" ? JsonSerializer.Serialize(target, LiteralText) : target);
                    }, type);
                }
            }
            if (root is JsonArray recordsArray)
            {
                for (int i = 0; i < recordsArray.Count; i++) { var r = New("record"); Walk(recordsArray[i], r, "", 0); Finish(r); }
            }
            else if (root is JsonObject map && map.Count > 0 && map.All(p => p.Value is JsonObject))
            {
                foreach (var entry in map) { var r = New(entry.Key); Walk(entry.Value, r, "", 0); Finish(r); }
            }
            else { var r = New("record"); Walk(root, r, "", 0); Finish(r); }
            if (spans.Count != 0) throw new InvalidDataException("JSON 字段定位不一致。");
            return Document(GameDataTableFormat.Json);
        }

        internal GameDataTableDocument Xml()
        {
            XDocument Load()
            {
                using var input = new StringReader(text.Value);
                using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null, MaxCharactersInDocument = MaximumBytes, IgnoreWhitespace = false });
                return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
            }
            var xml = Load();
            var root = xml.Root ?? throw new InvalidDataException("XML 缺少根节点。");
            int scan = 0, currentLine = 1, previous = 0;
            byteCursor = text.Bom.Length;
            void AddLeaf(XElement element, Record record, string name)
            {
                var info = (IXmlLineInfo)element;
                string src = text.Value;
                while (currentLine < info.LineNumber && scan < src.Length)
                {
                    char c = src[scan++];
                    if (c == '\r' && scan < src.Length && src[scan] == '\n') scan++;
                    if (c is '\r' or '\n') currentLine++;
                }
                int label = scan + info.LinePosition - 1;
                int close = label;
                char quote = '\0';
                while (close < src.Length)
                {
                    char c = src[close];
                    if (quote != '\0') { if (c == quote) quote = '\0'; }
                    else if (c is '\'' or '"') quote = c;
                    else if (c == '>') break;
                    close++;
                }
                if (label < 1 || close >= src.Length || src[label - 1] != '<') throw new InvalidDataException("XML 节点无法定位。");
                bool empty = src[close - 1] == '/';
                int begin = empty ? close - 1 : close + 1;
                int end = empty ? close + 1 : src.IndexOf('<', begin);
                if (end < begin || begin < previous) throw new InvalidDataException("XML 文本定位不一致。");
                int nameEnd = label;
                while (nameEnd < close && !char.IsWhiteSpace(src[nameEnd]) && src[nameEnd] != '/') nameEnd++;
                string qualified = src[label..nameEnd];
                byteCursor += text.Encoding.GetByteCount(src.AsSpan(previous, begin - previous));
                previous = begin;
                Add(record, name, element.Value, info.LineNumber, -1, byteCursor, text.Encoding.GetByteCount(src.AsSpan(begin, end - begin)), v =>
                {
                    if (v.Contains('\r')) throw new InvalidDataException("XML 文本值不支持原始回车符。");
                    string escaped = XmlConvert.VerifyXmlChars(v).Replace("&", "&amp;").Replace("<", "&lt;")
                        .Replace(">", "&gt;").Replace("\n", text.NewLine);
                    return text.Encoding.GetBytes(empty ? $">{escaped}</{qualified}>" : escaped);
                });
            }
            void Walk(XElement element, Record record, string name, int depth)
            {
                if (depth > 48) throw new InvalidDataException("XML 层级超出上限。");
                var children = element.Elements().ToArray();
                if (children.Length == 0)
                {
                    if (element.Nodes().Any(n => n is not XText || n is XCData)) throw new InvalidDataException("XML 混合节点或 CDATA 不提供安全编辑。");
                    AddLeaf(element, record, name);
                }
                else for (int i = 0; i < children.Length; i++)
                    Walk(children[i], record, name.Length == 0 ? children[i].Name.LocalName : name + "/" + children[i].Name.LocalName, depth + 1);
            }
            var entries = root.Elements().ToArray();
            if (entries.Length > 0 && entries.All(e => e.HasElements))
                for (int i = 0; i < entries.Length; i++) { var r = New(entries[i].Name.LocalName); Walk(entries[i], r, "", 0); Finish(r); }
            else { var r = New(root.Name.LocalName); Walk(root, r, "", 0); Finish(r); }
            return Document(GameDataTableFormat.Xml);
        }
    }
}
