using CheatL.Core.DataTables;

namespace CheatL.Core.SaveFiles;

internal static class ConfigTableSaveReader
{
    internal static SaveLayout Read(byte[] data, string name)
    {
        var table = GameDataTableParser.Parse(name,new(data,DateTime.UnixEpoch,SaveFileSnapshot.Hash(data)));
        var format = table.Format switch
        {
            GameDataTableFormat.Toml => SaveFormat.Toml,
            GameDataTableFormat.Yaml => SaveFormat.Yaml,
            GameDataTableFormat.Csv => SaveFormat.Csv,
            GameDataTableFormat.Tsv => SaveFormat.Tsv,
            _ => throw new InvalidDataException("不支持的配置表格式。")
        };
        bool delimited = format is SaveFormat.Csv or SaveFormat.Tsv;
        var tree = new SaveTree(format,data);
        var roots = new List<SaveFieldNode>();
        var paths = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var record in table.Records)
        {
            string parent = SaveTree.Path("",record.StableId);
            var fields = new List<SaveFieldNode>();
            var occurrences = new Dictionary<string,int>(StringComparer.Ordinal);
            foreach (var field in record.Fields)
            {
                int n = occurrences.GetValueOrDefault(field.Name);
                occurrences[field.Name]=n+1;
                string key = n == 0 ? field.Name : $"{field.Name}[{n}]";
                string path = SaveTree.Path(parent,key);
                if (!paths.TryAdd(path,field.SlotId)) throw new InvalidDataException("配置表路径冲突。");
                if (field.ValueType == "Null" || field.OriginalValue.Length > SaveFormatDetector.MaximumTargetLength)
                    fields.Add(tree.Leaf(path,key,field.ValueType,field.OriginalValue));
                else
                    fields.Add(tree.Leaf(path,key,delimited && field.ValueType == "Text" ? "CsvText" : field.ValueType,field.OriginalValue,
                        s => (GameDataTableWriter.Normalize(table.Format,field,s),Array.Empty<byte>())));
            }
            roots.Add(tree.Branch(parent,record.Section,"Section",fields));
        }
        return tree.Finish(roots) with
        {
            Rewrite = edits => GameDataTableWriter.PatchAndValidate(table,
                edits.ToDictionary(e => paths[e.Path],e => e.After,StringComparer.Ordinal))
        };
    }
}
