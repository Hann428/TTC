using System.Text.Json;

namespace CheatL.Core.SaveFiles;

// ES3 types are inert identifiers. Never resolve a CLR type or instantiate a serializer.
internal static class Es3SaveReader
{
    internal static SaveLayout Read(byte[] data)
    {
        int start = data.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom) ? 3 : 0;
        while (start < data.Length && data[start] is 9 or 10 or 13 or 32) start++;
        if (start >= data.Length) throw Invalid();
        if (data[start] != '{')
            return SaveLayout.ReadOnly(SaveFormat.EasySave3, "ES3 已加密只读，或不是可识别的 JSON 包装。");
        var json = JsonSaveReader.Read(data);
        if (json.Format != SaveFormat.EasySave3) throw Invalid();
        return json;
    }

    internal static SaveLayout Project(SaveLayout json)
    {
        var tree = new SaveTree(SaveFormat.EasySave3,json.Payload);
        var list = new List<SaveFieldNode>();
        foreach (var member in json.Fields)
        {
            if (member.DisplayKey.Length==0 || member.ValueType!="Object" || member.Children.Count!=2) throw Invalid();
            var meta=member.Children.FirstOrDefault(c=>c.DisplayKey=="__type");
            var value=member.Children.FirstOrDefault(c=>c.DisplayKey=="value");
            if (meta is not { ValueType:"String",RawValue.Length: <=512 } || value==null) throw Invalid();
            string declared=JsonSerializer.Deserialize<string>(meta.RawValue)?.Split(',')[0].Trim() ?? throw Invalid();
            int rank = 0;
            while (declared.EndsWith("[]", StringComparison.Ordinal))
            {
                declared = declared[..^2];
                if (++rank > 24) throw Invalid();
            }
            string? type = declared switch
            {
                "int" or "Int32" or "System.Int32" => "Int32",
                "long" or "Int64" or "System.Int64" => "Int64",
                "ulong" or "UInt64" or "System.UInt64" => "UInt64",
                "uint" or "UInt32" or "System.UInt32" => "UInt32",
                "decimal" or "Decimal" or "System.Decimal" => "Decimal",
                "float" or "Single" or "System.Single" => "Float32",
                "double" or "Double" or "System.Double" => "Float64",
                "bool" or "Boolean" or "System.Boolean" => "Boolean",
                "string" or "String" or "System.String" => "String",
                _ => null
            };
            if (type == null)
            {
                if (value.Children.Count == 0)
                {
                    list.Add(tree.Leaf(member.Path, member.DisplayKey, declared, value.RawValue,
                        reason: $"ES3 未知标量类型只读（{declared}）。"));
                    continue;
                }
                // Tolerant recursive projection for custom classes, Dictionary, List<T>, Vector3, etc.:
                // keep __type untouched and expose inner JSON scalar leaves directly using their exact JSON slots.
                SaveFieldNode ProjectComposite(SaveFieldNode item, string path, string name)
                {
                    if (item.Children.Count > 0)
                    {
                        var children = item.Children
                            .Where(c => c.DisplayKey != "__type")
                            .Select(c => ProjectComposite(c, SaveTree.Path(path, c.DisplayKey), c.DisplayKey))
                            .ToList();
                        return tree.Branch(path, name, item.ValueType, children);
                    }
                    if (json.Slots.TryGetValue(item.Path, out var slot))
                        return tree.Leaf(path, name, item.ValueType, item.RawValue, slot.Encode, slot.Offset, slot.Length);
                    return tree.Leaf(path, name, item.ValueType, item.RawValue, reason: $"ES3 复合类型成员只读（{declared}）。");
                }
                list.Add(ProjectComposite(value, member.Path, member.DisplayKey));
                continue;
            }
            SaveFieldNode ProjectItem(SaveFieldNode item, string path, string name, int depth)
            {
                if (depth > 0)
                {
                    if (item.ValueType != "Array") throw Invalid();
                    return tree.Branch(path,name,"Array",item.Children.Select(child =>
                        ProjectItem(child,SaveTree.Path(path,child.DisplayKey),child.DisplayKey,depth-1)).ToList());
                }
                if (!json.Slots.TryGetValue(item.Path,out var slot)) throw Invalid();
                Check(type,item.RawValue);
                return tree.Leaf(path,name,type,item.RawValue,input =>
                {
                    var encoded=slot.Encode(input);
                    Check(type,encoded.Item1);
                    return encoded;
                },slot.Offset,slot.Length);
            }
            list.Add(ProjectItem(value,member.Path,member.DisplayKey,rank));
        }
        if (list.Count==0) throw Invalid();
        return tree.Finish(list, "Easy Save 3",json.Wrap);
    }

    static void Check(string type,string raw)
    {
        using var doc=JsonDocument.Parse(raw);
        var n=doc.RootElement;
        bool valid=n.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => type=="Boolean",
            JsonValueKind.String => type=="String",
            JsonValueKind.Number => type switch
            {
                "Int32" => n.TryGetInt32(out _),
                "Int64" => n.TryGetInt64(out _),
                "UInt32" => n.TryGetUInt32(out _),
                "UInt64" => n.TryGetUInt64(out _),
                "Decimal" => n.TryGetDecimal(out var d0) && d0.ToString(System.Globalization.CultureInfo.InvariantCulture) == raw,
                "Float32" => n.TryGetSingle(out var f) && float.IsFinite(f) && (f!=0 || !SaveTree.NonzeroMantissa(raw)),
                "Float64" => n.TryGetDouble(out var d) && double.IsFinite(d) && (d!=0 || !SaveTree.NonzeroMantissa(raw)),
                _ => false
            },
            _ => false
        };
        if (!valid) throw Invalid();
    }

    static InvalidDataException Invalid() => new("ES3 声明类型、标量范围或包装不受支持，已停止写入。");
}
