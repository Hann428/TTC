using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CheatL.Core.SaveFiles;

internal static class SqliteSaveReader
{
    const int MaximumTables = 64;
    const int MaximumColumns = 128;
    const int MaximumRows = 2048;
    const int MaximumCells = 32768;
    const int NativeProgressInterval = 1000;
    const int NativeProgressAllowance = 12000;
    static readonly TimeSpan NativeQueryTimeout = TimeSpan.FromSeconds(5);
    const string ReadOnlySchema = "此数据库包含触发器、外键、生成列或其它无法保证单格更新的结构。";
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    enum ScalarKind { Integer, Real, Boolean, Blob, Json, NumericText }
    sealed record Column(string Name, ScalarKind? Kind, bool PrimaryKey, bool Hidden);
    sealed record Table(string Name, bool WithoutRowId, bool Virtual);
    sealed record Locator(string Table, string[] Columns, object[] Values);
    sealed record Cell(Locator Row, string Column, ScalarKind Kind, string? Original = null);

    sealed class NativeQueryBudget
    {
        readonly long started = Stopwatch.GetTimestamp();
        int remaining = NativeProgressAllowance;

        internal bool CanContinue() => --remaining > 0 && Stopwatch.GetElapsedTime(started) < NativeQueryTimeout;
    }

    internal static bool HasMagic(ReadOnlySpan<byte> bytes) => bytes.StartsWith("SQLite format 3\0"u8);
    internal static bool HasSidecar(string path) =>
        File.Exists(path + "-wal") || File.Exists(path + "-shm") || File.Exists(path + "-journal");

    internal static SaveLayout Read(byte[] bytes)
    {
        if (!HasMagic(bytes) || bytes.Length is < 512 or > SaveFormatDetector.MaximumBytes)
            throw new InvalidDataException("只读（SQLite 文件大小或标头无效）。");
        int pageSize = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(16, 2));
        if (pageSize == 1) pageSize = 65536;
        if (pageSize is < 512 or > 65536 || (pageSize & (pageSize - 1)) != 0 || bytes.Length % pageSize != 0
            || bytes[18] is < 1 or > 2 || bytes[19] is < 1 or > 2)
            throw new InvalidDataException("只读（SQLite 页大小、页边界或日志版本无效）。");

        try
        {
            if (bytes[18]!=2 || bytes[19]!=2)
                return WithCopy(bytes,writable:false,(db,_)=>ReadTables(db,bytes));

            // Only replay a committed image. Rollback mode belongs to the isolated transaction
            // copy; publish a checkpointed database with the original WAL format versions.
            var temp=(byte[])bytes.Clone();
            temp[18]=temp[19]=1;
            var parsed=WithCopy(temp,writable:false,(db,_)=>ReadTables(db,temp));
            if (parsed.Rewrite is not { } edit) return parsed with { Payload=bytes };
            return parsed with
            {
                Payload=bytes,
                Rewrite=edits=>
                {
                    var updated=edit(edits);
                    updated[18]=updated[19]=2;
                    return updated;
                }
            };
        }
        catch (SqliteException error)
        {
            throw new InvalidDataException("只读（SQLite 损坏、被锁定或超出解析预算）。", error);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            throw new InvalidDataException("只读（SQLite 运行库不可用，需核对 TTC 安装完整性）。", error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("只读（无法创建或读取 SQLite 临时副本）。", error);
        }
    }

    static SaveLayout ReadTables(SqliteConnection db, byte[] bytes)
    {
        using (var check = Command(db, "PRAGMA main.quick_check(1)"))
            if (check.ExecuteScalar() is not "ok")
                throw new InvalidDataException("只读（SQLite 完整性校验失败）。");

        bool guarded = bytes[18] == 1 && bytes[19] == 1;
        using (var triggers = Command(db, "SELECT 1 FROM main.sqlite_schema WHERE type = 'trigger' LIMIT 1"))
            guarded &= triggers.ExecuteScalar() == null;
        var tables = new List<Table>();
        using (var query = Command(db, """
            SELECT name, wr, type FROM pragma_table_list
            WHERE schema = 'main' AND type IN ('table','virtual','shadow')
              AND substr(lower(name), 1, 7) <> 'sqlite_'
            ORDER BY name LIMIT 65
            """))
        using (var result = query.ExecuteReader())
        {
            while (result.Read())
                tables.Add(new(result.GetString(0), result.GetInt64(1) != 0, result.GetString(2) != "table"));
        }
        if (tables.Count > MaximumTables) guarded = false;
        var schema = new List<(Table Table, List<Column> Columns)>();
        foreach (var table in tables.Take(MaximumTables))
        {
            if (table.Virtual || !ValidIdentifier(table.Name)) { guarded = false; continue; }
            var columns = ReadColumns(db, table.Name);
            if (columns.Count > MaximumColumns || columns.Any(column => column.Hidden || !ValidIdentifier(column.Name)))
            { guarded = false; continue; }
            using var fk = Command(db, "SELECT 1 FROM pragma_foreign_key_list($table, 'main') LIMIT 1");
            fk.Parameters.AddWithValue("$table", table.Name);
            guarded &= fk.ExecuteScalar() == null;
            schema.Add((table, columns));
        }

        var tree = new SaveTree(SaveFormat.Sqlite, bytes);
        var fields = new List<SaveFieldNode>();
        var targets = new Dictionary<string, Cell>(StringComparer.Ordinal);
        int cells = 0;
        foreach (var (table, columns) in schema)
        {
            if (cells >= MaximumCells) break;
            string? rowAlias = table.WithoutRowId ? null : new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(alias =>
                !columns.Any(column => column.Name.Equals(alias, StringComparison.OrdinalIgnoreCase)));
            var scalar = columns.Where(column => column.Kind != null).ToArray();
            if (scalar.Length == 0) continue;
            string tablePath = SaveTree.Path("", table.Name);
            var rows = new List<SaveFieldNode>();
            string projection = string.Join(", ", scalar.Select(column => Quote(column.Name)));
            // A rowid can be reassigned by VACUUM. Use it for display only, never as
            // authority to change a row. Every component of the declared key must bind.
            string[] keys = columns.Where(c => c.PrimaryKey).Select(c => c.Name).ToArray();
            string orderedKeys = string.Join(", ", keys.Select(Quote));
            string display = rowAlias is null ? "" : Quote(rowAlias);
            string identity = string.Join(", ", new[] { display, orderedKeys }.Where(x => x.Length > 0));
            string order = identity.Length == 0 ? "" : " ORDER BY " + identity;
            string keyColumn = identity.Length == 0 ? "" : identity + ", ";
            using var values = Command(db, $"SELECT {keyColumn}{projection} FROM main.{Quote(table.Name)}{order} LIMIT {MaximumRows}");
            using var reader = values.ExecuteReader();
            int number = 0;
            while (cells < MaximumCells && reader.Read())
            {
                number++;
                int firstKey = rowAlias == null ? 0 : 1;
                int shift = firstKey + keys.Length;
                var locator = new Locator(table.Name, keys, Enumerable.Range(firstKey, keys.Length).Select(reader.GetValue).ToArray());
                bool located = keys.Length != 0 && locator.Values.All(v => v is long or string { Length: <= 512 });
                string key = (rowAlias == null ? number : reader.GetInt64(0)).ToString(Invariant);
                string rowPath = SaveTree.Path(tablePath, key);
                var columnsForRow = new List<SaveFieldNode>();
                for (int i = 0; i < scalar.Length && cells < MaximumCells; i++)
                {
                    var column = scalar[i];
                    var kind = column.Kind!.Value;
                    string path = SaveTree.Path(rowPath, column.Name);
                    string reason = !guarded ? ReadOnlySchema : !located
                        ? "此行没有完整可核对的主键，仅供查看。" : column.PrimaryKey
                        ? "主键只读，允许修改普通标量列。" : "";
                    if (kind == ScalarKind.Json)
                    {
                        var rawObj = reader.GetValue(i + shift);
                        if (rawObj is string text)
                        {
                            if (text.AsSpan().TrimStart().StartsWith("{"))
                            {
                                var cell = new Cell(locator, column.Name, kind, text);
                                if (ExpandJson(tree, path, cell, targets, reason, ref cells) is { } json)
                                {
                                    columnsForRow.Add(json);
                                    continue;
                                }
                            }
                            if (Numeric(text))
                            {
                                kind = ScalarKind.NumericText;
                            }
                            else
                            {
                                // Expose bounded plain TEXT label columns read-only so players can tell which item/hero each row belongs to.
                                string displayText = text.Length <= 160 ? text : text[..160] + "…";
                                if (displayText.Length > 0 && !displayText.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                                {
                                    columnsForRow.Add(tree.Leaf(path, column.Name, "Text", displayText, reason: "普通文本列仅供辨认条目（只读）。"));
                                    cells++;
                                }
                                continue;
                            }
                        }
                        else continue;
                    }
                    if (!TryDecode(reader.GetValue(i + shift), kind, out string value)) continue;
                    if (reason.Length == 0)
                    {
                        targets.Add(path, new(locator, column.Name, kind));
                        columnsForRow.Add(tree.Leaf(path, column.Name, kind.ToString(), value, target => Encode(target, kind)));
                    }
                    else columnsForRow.Add(tree.Leaf(path, column.Name, kind.ToString(), value, reason: reason));
                    cells++;
                }
                if (columnsForRow.Count > 0) rows.Add(tree.Branch(rowPath, key, "Row", columnsForRow));
            }
            if (rows.Count > 0) fields.Add(tree.Branch(tablePath, table.Name, "Table", rows));
        }
        var layout = tree.Finish(fields);
        return targets.Count == 0 ? layout : layout with { Rewrite = edits => ChangeCopy(bytes, targets, edits) };
    }

    static SaveFieldNode? ExpandJson(SaveTree tree, string path, Cell cell, Dictionary<string, Cell> targets,
        string reason, ref int cells)
    {
        if (cell.Original!.Length > 1024 * 1024) return null;
        SaveLayout json;
        try { json = JsonSaveReader.Read(SaveFormatDetector.Utf8.GetBytes(cell.Original)); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            // An object-like string with invalid structure or duplicate keys is never an edit target.
            return null;
        }
        int leaves = 0;
        List<SaveFieldNode> Children(IReadOnlyList<SaveFieldNode> source)
        {
            var fields = new List<SaveFieldNode>();
            foreach (var node in source)
            {
                string child = path + node.Path;
                if (node.Children.Count != 0)
                {
                    var items = Children(node.Children);
                    if (items.Count > 0) fields.Add(tree.Branch(child, node.DisplayKey, node.ValueType, items));
                }
                else if (node.ValueType is "Number" or "Boolean" && json.Slots.TryGetValue(node.Path, out var slot))
                {
                    if (++leaves > MaximumCells) throw new InvalidDataException("SQLite JSON 字段超出预算。");
                    if (reason.Length == 0) targets.Add(child, cell);
                    fields.Add(tree.Leaf(child, node.DisplayKey, node.ValueType, node.RawValue,
                        reason.Length == 0 ? slot.Encode : null, slot.Offset, slot.Length, reason));
                }
            }
            return fields;
        }
        var values = Children(json.Fields);
        if (cells + leaves > MaximumCells) throw new InvalidDataException("SQLite JSON 字段超出预算。");
        cells += leaves;
        return leaves == 0 ? null : tree.Branch(path, cell.Column, "JSON", values);
    }

    static string RewriteJson(string original, IEnumerable<SaveEdit> edits)
    {
        var utf8 = SaveFormatDetector.Utf8.GetBytes(original);
        using var buffer = new MemoryStream();
        int cursor = 0;
        foreach (var edit in edits.OrderBy(x => x.Offset))
        {
            if (edit.Offset < cursor || edit.Offset + edit.Length > utf8.Length ||
                SaveFormatDetector.Utf8.GetString(utf8, edit.Offset, edit.Length) != edit.Before)
                throw new InvalidDataException("SQLite JSON 字段原值不匹配。");
            buffer.Write(utf8, cursor, edit.Offset - cursor);
            buffer.Write(edit.Replacement);
            cursor = edit.Offset + edit.Length;
        }
        buffer.Write(utf8, cursor, utf8.Length - cursor);
        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        // JsonElement writes number tokens verbatim, including integers above 2^53.
        return JsonSerializer.Serialize(document.RootElement);
    }

    static List<Column> ReadColumns(SqliteConnection db, string table)
    {
        var columns = new List<Column>();
        using var query = Command(db, "SELECT name, type, pk, hidden FROM pragma_table_xinfo($table, 'main') ORDER BY cid LIMIT 129");
        query.Parameters.AddWithValue("$table", table);
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var kind = rows.GetString(1).Trim().ToUpperInvariant() switch
            {
                "INT" or "INTEGER" or "INT64" or "BIGINT" or "SMALLINT" or "TINYINT" => ScalarKind.Integer,
                "REAL" or "FLOAT" or "DOUBLE" or "DOUBLE PRECISION" => ScalarKind.Real,
                "BLOB" => ScalarKind.Blob,
                "TEXT" or "JSON" or "VARCHAR" or "CLOB" => ScalarKind.Json,
                var t when t.StartsWith("VARCHAR(", StringComparison.Ordinal) => ScalarKind.Json,
                "BOOL" or "BOOLEAN" => ScalarKind.Boolean,
                _ => (ScalarKind?)null
            };
            columns.Add(new(rows.GetString(0), kind, rows.GetInt64(2) != 0, rows.GetInt64(3) != 0));
        }
        return columns;
    }

    static bool Numeric(object value) =>
        value is string { Length: > 0 and <= SaveFormatDetector.MaximumTargetLength } s
        && s.All(c => char.IsAsciiDigit(c) || c is '-' or '+' or '.' or 'E' or 'e')
        && double.TryParse(s, NumberStyles.Float, Invariant, out double n) && double.IsFinite(n);

    static bool TryDecode(object number, ScalarKind kind, out string raw)
    {
        raw = (kind, number) switch
        {
            (ScalarKind.Blob, byte[] { Length: > 0 and <= SaveFormatDetector.MaximumTargetLength / 2 } bytes)
                => Convert.ToHexString(bytes),
            (ScalarKind.NumericText, string text) when Numeric(text) => text,
            (ScalarKind.Integer, long value) => value.ToString(Invariant),
            (ScalarKind.Boolean, 0L) => "false",
            (ScalarKind.Boolean, 1L) => "true",
            (ScalarKind.Real, double value) when double.IsFinite(value) => value.ToString("R", Invariant),
            _ => ""
        };
        return raw.Length > 0;
    }

    static (string, byte[]) Encode(string target, ScalarKind kind)
    {
        var value = ParseScalar(target.Trim(), kind);
        if (!TryDecode(value, kind, out string raw)) throw new InvalidDataException("输入须与 SQLite 标量类型一致。");
        return (raw, SaveFormatDetector.Utf8.GetBytes(raw));
    }

    static object ParseScalar(string text, ScalarKind kind) => kind switch
    {
        ScalarKind.NumericText when Numeric(text) => text,
        ScalarKind.Blob when text.Length > 0 && text.Length % 2 == 0 && text.All(Uri.IsHexDigit)
            => Convert.FromHexString(text),
        ScalarKind.Integer when long.TryParse(text, NumberStyles.Integer, Invariant, out long value) => (object)value,
        ScalarKind.Real when double.TryParse(text, NumberStyles.Float, Invariant, out double value) && double.IsFinite(value) => value,
        ScalarKind.Boolean when text is "false" or "0" => 0L,
        ScalarKind.Boolean when text is "true" or "1" => 1L,
        _ => throw new InvalidDataException("请输入与 SQLite 列类型匹配的有限标量或等长十六进制字节。")
    };

    static byte[] ChangeCopy(byte[] source, Dictionary<string, Cell> targets, IReadOnlyList<SaveEdit> edits)
    {
        if (edits.Count == 0 || edits.Any(e => !targets.ContainsKey(e.Path)))
            throw new InvalidDataException("SQLite 修改缺少可核验的列。");
        try
        {
            return WithCopy(source, writable: true, (db, path) =>
            {
                using (var tx = db.BeginTransaction())
                {
                    foreach (var row in edits.GroupBy(e => targets[e.Path].Row))
                    {
                        var locator = row.Key;
                        var table = Quote(locator.Table);
                        var keys = string.Join(" AND ", locator.Columns.Select((name, i) => $"{Quote(name)} IS $k{i}"));
                        using var edit = Command(db, "");
                        using var confirm = Command(db, "");
                        edit.Transaction = confirm.Transaction = tx;
                        for (int i = 0; i < locator.Values.Length; i++)
                        {
                            edit.Parameters.AddWithValue($"$k{i}", locator.Values[i]);
                            confirm.Parameters.AddWithValue($"$k{i}", locator.Values[i]);
                        }
                        var assignments = new List<string>();
                        var expected = new List<string>();
                        var columns = new List<string>();
                        var written = new List<object>();
                        foreach (var group in row.GroupBy(e => targets[e.Path]))
                        {
                            var cell = group.Key;
                            var first = group.First();
                            if (cell.Kind == ScalarKind.Blob && first.After.Length != first.Before.Length)
                                throw new InvalidDataException("SQLite BLOB 只支持等长十六进制字节替换。");
                            object before = cell.Original ?? ParseScalar(first.Before, cell.Kind);
                            object after = cell.Original is { } raw ? RewriteJson(raw, group) : ParseScalar(first.After, cell.Kind);
                            string column = Quote(cell.Column);
                            int i = written.Count;
                            assignments.Add($"{column} = $v{i}");
                            expected.Add($"{column} COLLATE BINARY IS $b{i}");
                            columns.Add(column);
                            edit.Parameters.AddWithValue($"$v{i}", after);
                            edit.Parameters.AddWithValue($"$b{i}", before);
                            written.Add(after);
                        }
                        // Identifiers are quoted from validated schema metadata. All values use typed parameters.
                        edit.CommandText = $"UPDATE OR ABORT main.{table} SET {string.Join(", ", assignments)} WHERE {keys} AND {string.Join(" AND ", expected)}";
                        if (edit.ExecuteNonQuery() != 1) throw new InvalidDataException("SQLite 行键或原值未唯一匹配。");
                        confirm.CommandText = $"SELECT {string.Join(", ", columns)} FROM main.{table} WHERE {keys}";
                        using var result = confirm.ExecuteReader();
                        if (!result.Read()) throw new InvalidDataException("SQLite 写后行缺失。");
                        for (int i = 0; i < written.Count; i++)
                            if (written[i] is byte[] blob ? result.GetValue(i) is not byte[] actual || !actual.SequenceEqual(blob)
                                : !Equals(result.GetValue(i), written[i]))
                                throw new InvalidDataException("SQLite 事务回读不一致。");
                        if (result.Read()) throw new InvalidDataException("SQLite 行键不唯一。");
                    }
                    using var integrity = Command(db, "PRAGMA main.integrity_check");
                    integrity.Transaction = tx;
                    if (integrity.ExecuteScalar() is not "ok") throw new InvalidDataException("SQLite 写后完整性检查失败。");
                    tx.Commit();
                }
                db.Close();
                if (HasSidecar(path)) throw new InvalidDataException("SQLite 临时副本仍有日志，不能生成安全替换。");
                return SaveFormatDetector.ReadSnapshot(path).Bytes;
            });
        }
        catch (SqliteException error)
        {
            throw new InvalidDataException("SQLite 暂存事务未通过，原存档未修改。", error);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            throw new InvalidDataException("SQLite 运行库不可用，原存档未修改。", error);
        }
    }

    static T WithCopy<T>(byte[] bytes, bool writable, Func<SqliteConnection, string, T> read)
    {
        string localTemp = SavePaths.Normalize(Path.GetTempPath());
        SavePaths.CheckLinks(localTemp);
        var folder = Directory.CreateDirectory(Path.Combine(localTemp, $"cheatl-save-sqlite-{Guid.NewGuid():N}"));
        string copy = Path.Combine(folder.FullName, "snapshot.sqlite");
        try
        {
            SavePaths.CheckLinks(copy);
            using (var file = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy, Mode = writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 2
            }.ToString());
            db.Open();
            var handle = db.Handle ?? throw new InvalidDataException("无法打开 SQLite 临时副本。");
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, SaveFormatDetector.MaximumBytes);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_SQL_LENGTH, 64 * 1024);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_EXPR_DEPTH, 64);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_VDBE_OP, 65_536);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_ATTACHED, 0);
            raw.sqlite3_progress_handler(handle, NativeProgressInterval,
                static state => state is NativeQueryBudget budget && budget.CanContinue() ? 0 : 1, new NativeQueryBudget());
            using (var setup = Command(db, writable ? "PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON;"
                : "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;"))
                setup.ExecuteNonQuery();
            return read(db, copy);
        }
        finally
        {
            try
            {
                SavePaths.CheckLinks(folder.FullName);
                foreach (var path in new[] { copy, copy + "-wal", copy + "-shm", copy + "-journal" })
                {
                    try { File.Delete(path); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                try { folder.Delete(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    }

    static bool ValidIdentifier(string name) => name.Length is > 0 and <= 128 && !name.Any(char.IsControl);
    static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    static SqliteCommand Command(SqliteConnection db, string text)
    {
        var command = db.CreateCommand();
        command.CommandText = text;
        return command;
    }
}
