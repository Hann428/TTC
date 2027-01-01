using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CheatL.Core.SaveFiles;

namespace CheatL.Core;

public sealed record GameConfigCandidate(string Path, string Format, bool Editable, string Status);
public sealed record GameConfigDiscovery(IReadOnlyList<GameConfigCandidate> Files, int VisitedFiles, bool Limited, string Status);
public sealed record GameConfigField(string Pointer, string Kind, string RawValue);
public sealed record GameConfigDocument(string Path, string Sha256, IReadOnlyList<GameConfigField> Fields);
public sealed class GameConfigChange
{
    internal GameConfigChange(string owner, GameConfigDocument document, GameConfigField field, string target, byte[] bytes)
    { Owner=owner;Document=document;Field=field;Target=target;Bytes=bytes; }
    internal string Owner { get; }
    internal byte[] Bytes { get; }
    public GameConfigDocument Document { get; }
    public GameConfigField Field { get; }
    public string Target { get; }
    public string Preview
    {
        get
        {
            string formatNote=GameConfigSession.IsIni(Document.Path) ? "保留原编码和其余内容。" : "JSON 排版可能重新整理。";
            return $"文件：{Document.Path}\n键：{Field.Pointer}\n原值：{Field.RawValue}\n目标：{Target}\n\n{formatNote} 写入前核对文件哈希和原值。备份放在原文件旁。";
        }
    }
}

public sealed record GameConfigBackupDifference(string Path, SaveFieldNode? Before, SaveFieldNode? After);

public static class GameConfigReview
{
    public static bool SupportsStructure(SaveFormat format) =>
        format is SaveFormat.Json or SaveFormat.Base64Json or SaveFormat.Ini or SaveFormat.Sqlite
            or SaveFormat.Xml or SaveFormat.Plist or SaveFormat.GodotText
            or SaveFormat.RpgMakerMv or SaveFormat.RpgMakerMz or SaveFormat.UnrealGvas
            or SaveFormat.UnrealGvasModern or SaveFormat.Compressed or SaveFormat.StructuredBinary
            or SaveFormat.MessagePack or SaveFormat.Bson or SaveFormat.Cbor or SaveFormat.Nbt or SaveFormat.Nrbf or SaveFormat.GodotVariant
            or SaveFormat.RubyMarshal or SaveFormat.KeyValues or SaveFormat.Clausewitz
            or SaveFormat.LuaTable or SaveFormat.BinaryPlist or SaveFormat.Toml or SaveFormat.Yaml
            or SaveFormat.Csv or SaveFormat.Tsv or SaveFormat.PhpSerialized or SaveFormat.Pickle or SaveFormat.Properties
            or SaveFormat.EasySave3 or SaveFormat.Sol or SaveFormat.JsonLines or SaveFormat.UnityYaml or SaveFormat.Protobuf or SaveFormat.OdinBinary
        or SaveFormat.Sjson or SaveFormat.GodotResource;

    public static IReadOnlyList<GameConfigBackupDifference> CompareBackup(
        SaveDocument current, SaveBackupManager history, SaveBackupInfo backup)
    {
        if (!SupportsStructure(current.Format))
            throw new InvalidDataException("此格式不支持备份结构对照。");
        var restored = history.ReadBackupForReview(current, backup);

        var before = Index(current.Fields);
        var after = Index(restored.Fields);
        var differences = new List<GameConfigBackupDifference>();
        foreach (var key in before.Keys.Union(after.Keys)
            .OrderBy(key => key.Path, StringComparer.Ordinal).ThenBy(key => key.Occurrence))
        {
            before.TryGetValue(key, out var oldField);
            after.TryGetValue(key, out var newField);
            if (oldField != null && newField != null
                && oldField.DisplayKey == newField.DisplayKey
                && oldField.ValueType == newField.ValueType && oldField.RawValue == newField.RawValue)
                continue;
            differences.Add(new(key.Path, oldField, newField));
        }
        return differences.AsReadOnly();
    }

    static Dictionary<(string Path, int Occurrence), SaveFieldNode> Index(IEnumerable<SaveFieldNode> fields)
    {
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var index = new Dictionary<(string, int), SaveFieldNode>();
        Add(fields);
        return index;

        void Add(IEnumerable<SaveFieldNode> nodes)
        {
            foreach (var node in nodes)
            {
                int occurrence = occurrences.GetValueOrDefault(node.Path) + 1;
                occurrences[node.Path] = occurrence;
                index.Add((node.Path, occurrence), node);
                Add(node.Children);
            }
        }
    }
}
public sealed class GameConfigReceipt
{
    internal GameConfigReceipt(string owner,string path,string backup,string original,string applied)
    { Owner=owner;Path=path;BackupPath=backup;OriginalSha256=original;AppliedSha256=applied; }
    internal string Owner { get; }
    public bool Restored { get; internal set; }
    public string Path { get; }
    public string BackupPath { get; }
    public string OriginalSha256 { get; }
    public string AppliedSha256 { get; }
}

// File discovery is only a directory association, never a promise that the game consumes a key.
// No process memory access, game launch, resource-pack or save-file writes live here.
public sealed class GameConfigSession
{
    internal const int MaximumBytes=1048576;
    const int MaximumFiles=80;
    readonly string root, executable, executableSha, owner=Guid.NewGuid().ToString("N");
    readonly string containmentRoot;
    readonly string[] configDirectories;
    static readonly HashSet<string> extensions=new(StringComparer.OrdinalIgnoreCase){".json",".ini",".cfg",".toml"};
    static readonly string[] credentialKeys=["password","secret","token","credential","api_key","apikey"];
    public GameConfigSession(string executable)
    {
        string full=System.IO.Path.GetFullPath(executable);
        if(!File.Exists(full) || !System.IO.Path.GetExtension(full).Equals(".exe",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("请选择当前已连接游戏的EXE。");
        root=System.IO.Path.GetDirectoryName(full)!;
        containmentRoot=EngineDetector.UnrealPackagedProjectDirectory(full)??root;
        if(containmentRoot!=root)
        {
            string config=Path.Combine(containmentRoot,"Config");
            if(Directory.Exists(config))PackagedConfigDirectory=config;
        }
        configDirectories=PackagedConfigDirectory is { } directory ? [root,directory] : [root];
        EnsurePath(full);
        this.executable=full;executableSha=ExecutableHash();
    }
    public string Root => root;
    public string? PackagedConfigDirectory { get; }
    string ExecutableHash()
    {
        EnsurePath(executable);
        using var file=new FileStream(executable,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(file.Length>128L*1048576)throw new InvalidDataException("EXE指纹超过128MiB预算；本版未开放此文件配置会话。");
        return Convert.ToHexString(SHA256.HashData(file));
    }
    void VerifyExecutable(){if(ExecutableHash()!=executableSha)throw new InvalidDataException("游戏EXE已变化，请重新建立配置会话。");}
    static bool Excluded(string name)
    {
        string lower=name.ToLowerInvariant();
        return new[]{"save","存档","log","日志","credential","secret","password","token","account","profile","steam_autocloud","package-lock","package.json",".deps.json",".runtimeconfig.json"}.Any(lower.Contains)
            || lower.StartsWith('.') || lower.Contains("cheatl-");
    }
    string EnsurePath(string path)
    {
        string full = Path.GetFullPath(path);
        foreach (string directory in configDirectories)
        {
            string relative = Path.GetRelativePath(directory,full);
            if (relative==".." || relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)
                || Path.IsPathRooted(relative)) continue;

            for (string? current=full; current!=null; current=Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                    throw new InvalidDataException("不跟随符号链接或目录联接。");
                if (current.Equals(containmentRoot,StringComparison.OrdinalIgnoreCase)) return relative;
            }
        }
        throw new InvalidDataException("文件不在当前游戏的配置搜索范围内。");
    }
    public GameConfigDiscovery Discover(CancellationToken cancellationToken=default)
    {
        var result=new List<GameConfigCandidate>();
        var queue=new Queue<(string Path,int Depth)>(configDirectories.Select(directory=>(directory,0)));
        int visited=0,folders=0,entries=0;bool limited=false;var watch=System.Diagnostics.Stopwatch.StartNew();
        while(queue.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(++folders>200 || watch.Elapsed>TimeSpan.FromSeconds(3)){limited=true;break;}
            try
            {
                EnsurePath(item.Path);
                foreach(var entry in Directory.EnumerateFileSystemEntries(item.Path))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if(++entries>10000 || watch.Elapsed>TimeSpan.FromSeconds(3)){limited=true;break;}
                    string name=System.IO.Path.GetFileName(entry);if(Excluded(name))continue;
                    var attributes=File.GetAttributes(entry);if((attributes&FileAttributes.ReparsePoint)!=0)continue;
                    if((attributes&FileAttributes.Directory)!=0){if(item.Depth<2)queue.Enqueue((entry,item.Depth+1));continue;}
                    if(!extensions.Contains(System.IO.Path.GetExtension(entry)))continue;
                    if(visited>=MaximumFiles || watch.Elapsed>TimeSpan.FromSeconds(3)){limited=true;break;}
                    visited++;
                    string format=System.IO.Path.GetExtension(entry).TrimStart('.').ToUpperInvariant();
                    if(format is not ("JSON" or "INI")){result.Add(new(entry,format,false,"此格式仅列出文件。"));continue;}
                    try
                    {
                        var document=Load(entry);
                        string supported=format=="INI" ? "INI 布尔值和数字" : "JSON 标量";
                        result.Add(new(entry,format,document.Fields.Count>0,$"{supported} · {document.Fields.Count} 项可预览"));
                    }
                    catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                    {result.Add(new(entry,format,false,error.Message));}
                }
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or InvalidDataException){ }
            if(limited)break;
        }
        return new(result,visited,limited,$"在 {configDirectories.Length} 个游戏文件夹及其两层子目录中检查了 {visited} 个候选文件"+(limited?"，已达扫描上限。":"。"));
    }
    internal static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    internal static bool IsIni(string path)=>Path.GetExtension(path).Equals(".ini",StringComparison.OrdinalIgnoreCase);
    byte[] ReadFile(string path)
    {
        string relative=EnsurePath(path);
        if(relative.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Any(Excluded)
           || (!IsIni(path) && !Path.GetExtension(path).Equals(".json",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("该文件路径或格式不在可编辑范围。");
        return ReadBoundedFile(path);
    }
    byte[] ReadBoundedFile(string path)
    {
        EnsurePath(path);
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return ReadConfigBytes(file);
    }
    internal static byte[] ReadConfigBytes(FileStream file)
    {
        if(file.Length is <=0 or >MaximumBytes)throw new InvalidDataException("文件为空或超过1MiB预算。");
        var bytes=new byte[(int)file.Length];file.ReadExactly(bytes);return bytes;
    }
    static string Escape(string key)=>key.Replace("~","~0").Replace("/","~1");
    internal static string Unescape(string key)=>key.Replace("~1","/").Replace("~0","~");
    static bool IsCredential(string key)=>credentialKeys.Any(s=>key.Contains(s,StringComparison.OrdinalIgnoreCase));
    static IReadOnlyList<GameConfigField> Validate(string path,byte[] bytes)=>
        IsIni(path) ? ReadIni(bytes).Values.Select(entry=>entry.Field).ToArray() : ValidateJson(bytes);
    internal static List<GameConfigField> ValidateJson(byte[] bytes)
    {
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{AllowTrailingCommas=false,CommentHandling=JsonCommentHandling.Disallow,MaxDepth=32});
        if(document.RootElement.ValueKind is not(JsonValueKind.Object or JsonValueKind.Array))throw new InvalidDataException("配置根节点必须是对象或数组。");
        var fields=new List<GameConfigField>();int nodes=0;
        void Walk(JsonElement value,string pointer)
        {
            if(++nodes>20000)throw new InvalidDataException("JSON节点超过预算。");
            if(value.ValueKind==JsonValueKind.Object)
            {
                var keys=new HashSet<string>(StringComparer.Ordinal);
                foreach(var child in value.EnumerateObject())
                {
                    if(!keys.Add(child.Name))throw new InvalidDataException("JSON包含重复键；禁止不确定的重写。");
                    if(IsCredential(child.Name))throw new InvalidDataException("检测到凭据类字段，不在本版配置编辑范围。");
                    Walk(child.Value,pointer+"/"+Escape(child.Name));
                }
            }
            else if(value.ValueKind==JsonValueKind.Array){int index=0;foreach(var child in value.EnumerateArray())Walk(child,pointer+"/"+index++);}
            else if(value.ValueKind!=JsonValueKind.Null)
            {
                if(fields.Count>=512 || pointer.Length>512)throw new InvalidDataException("配置标量超过512项或键路径超过512字符；本版未开放编辑，不提供截断列表。");
                fields.Add(new(pointer,value.ValueKind is JsonValueKind.True or JsonValueKind.False?"Boolean":value.ValueKind.ToString(),value.GetRawText()));
            }
        }
        Walk(document.RootElement,"");return fields;
    }
    public GameConfigDocument Load(string path)
    {
        string full=Path.GetFullPath(path);var bytes=ReadFile(full);return new(full,Hash(bytes),Validate(full,bytes));
    }
    public GameConfigChange Preview(GameConfigDocument document,string pointer,string target)
    {
        VerifyExecutable();
        var bytes=ReadFile(document.Path);if(Hash(bytes)!=document.Sha256)throw new InvalidDataException("文件已变化，请重新读取后再预览。");
        if(target.Length>4096)throw new InvalidDataException("目标值超过4096字符。");
        var (original,normalized,updated)=IsIni(document.Path) ? PreviewIni(bytes,pointer,target) : PreviewJson(bytes,pointer,target);
        if(!document.Fields.Contains(original))throw new InvalidDataException("所选字段与读取快照不一致。");
        if(updated.Length>MaximumBytes)throw new InvalidDataException("修改后文件超过1MiB预算。");
        Validate(document.Path,updated);return new(owner,document,original,normalized,updated);
    }
    internal static (GameConfigField Original,string Target,byte[] Bytes) PreviewJson(byte[] bytes,string pointer,string target)
    {
        var original=ValidateJson(bytes).SingleOrDefault(f=>f.Pointer==pointer)??throw new InvalidDataException("所选标量已不存在。");
        using var scalar=JsonDocument.Parse(target,new JsonDocumentOptions{MaxDepth=2});
        string targetKind=scalar.RootElement.ValueKind is JsonValueKind.True or JsonValueKind.False?"Boolean":scalar.RootElement.ValueKind.ToString();
        if(targetKind!=original.Kind || scalar.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null)
            throw new InvalidDataException("目标必须是与原值同类型的JSON标量；字符串保留双引号。");
        if(scalar.RootElement.ValueKind==JsonValueKind.Number && (!scalar.RootElement.TryGetDouble(out double number)||!double.IsFinite(number)))throw new InvalidDataException("目标数字必须有限。");
        var rootNode=JsonNode.Parse(bytes)!;var parts=pointer.Split('/').Skip(1).Select(Unescape).ToArray();JsonNode parent=rootNode;
        foreach(string part in parts[..^1])parent=parent is JsonArray array?array[int.Parse(part,CultureInfo.InvariantCulture)]!:parent[part]!;
        JsonNode replacement=JsonNode.Parse(target)!;
        if(parent is JsonArray parentArray)parentArray[int.Parse(parts[^1],CultureInfo.InvariantCulture)]=replacement;else parent[parts[^1]]=replacement;
        var updated=Encoding.UTF8.GetBytes(rootNode.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
        return (original,scalar.RootElement.GetRawText(),updated);
    }

    sealed record IniValue(GameConfigField Field,int Offset);
    sealed record IniDocument(string Text,Encoding Encoding,IReadOnlyList<IniValue> Values);

    static string? IniKind(ReadOnlySpan<char> value)
    {
        if(bool.TryParse(value,out _))return "Boolean";
        if(double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double number) && double.IsFinite(number))return "Number";
        return null;
    }

    static IniDocument ReadIni(byte[] bytes)
    {
        var content=bytes.AsSpan();
        Encoding encoding=content switch
        {
            [0xEF,0xBB,0xBF,..] => new UTF8Encoding(true,true),
            [0xFF,0xFE,..] => new UnicodeEncoding(false,true,true),
            [0xFE,0xFF,..] => new UnicodeEncoding(true,true,true),
            _ => new UTF8Encoding(false,true),
        };
        string text;
        try{text=encoding.GetString(content[encoding.Preamble.Length..]);}
        catch(DecoderFallbackException error){throw new InvalidDataException("无法用 UTF-8 或带 BOM 的 UTF-16 读取 INI。",error);}
        if(text.Contains('\0'))throw new InvalidDataException("该 INI 包含空字符。");

        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values=new Dictionary<string,IniValue>(StringComparer.OrdinalIgnoreCase);
        string section="";
        for(int position=0;position<text.Length;)
        {
            int lineStart=position;
            int length=text.AsSpan(position).IndexOfAny('\r','\n');
            if(length<0)length=text.Length-position;
            var line=text.AsSpan(position,length);
            position+=length;
            if(position<text.Length && text[position]=='\r')position++;
            if(position<text.Length && text[position]=='\n')position++;

            var trimmed=line.Trim();
            if(trimmed.IsEmpty || trimmed[0] is ';' or '#')continue;
            if(trimmed[0]=='[')
            {
                if(trimmed.Length<3 || trimmed[^1]!=']')throw new InvalidDataException("INI 节标题不完整。");
                string name=trimmed[1..^1].Trim().ToString();
                if(name.Length==0 || name.Contains('[') || name.Contains(']'))throw new InvalidDataException("INI 节名称无效。");
                section="/"+Escape(name);
                continue;
            }

            int separator=line.IndexOf('=');
            if(separator<0)continue;
            var key=line[..separator].Trim();
            if(key.IsEmpty)continue;
            // Unreal array operations share the same logical key as the plain assignment.
            bool operatorPrefix=key[0] is '+' or '-' or '.' or '!';
            if(operatorPrefix)key=key[1..].TrimStart();
            if(key.IsEmpty)continue;
            string keyText=key.ToString();
            if(IsCredential(keyText))throw new InvalidDataException("检测到凭据类字段，不在本版配置编辑范围。");
            string pointer=section+"/"+Escape(keyText);
            if(!seen.Add(pointer))
            {
                values.Remove(pointer);
                continue;
            }
            if(seen.Count>20000)throw new InvalidDataException("INI 键数量超过读取预算。");
            if(operatorPrefix)continue;
            var right=line[(separator+1)..];
            var raw=right.TrimStart();
            string? kind=IniKind(raw.TrimEnd());
            if(kind==null)continue;
            if(pointer.Length>512)throw new InvalidDataException("INI 配置键路径超过 512 字符。");
            values.Add(pointer,new IniValue(new GameConfigField(pointer,kind,raw.TrimEnd().ToString()),
                lineStart+separator+1+right.Length-raw.Length));
        }
        if(values.Count>512)throw new InvalidDataException("INI 可编辑标量超过 512 项，不提供截断列表。");
        return new(text,encoding,values.Values.OrderBy(value=>value.Offset).ToArray());
    }

    static (GameConfigField Original,string Target,byte[] Bytes) PreviewIni(byte[] bytes,string pointer,string target)
    {
        var ini=ReadIni(bytes);
        var entry=ini.Values.SingleOrDefault(value=>value.Field.Pointer==pointer)
            ?? throw new InvalidDataException("没有找到唯一的 INI 标量。");
        string normalized=target.Trim();
        if(normalized.Contains('\0') || IniKind(normalized)!=entry.Field.Kind)
            throw new InvalidDataException("目标须为与原值同类的 INI 布尔值或有限数字。");

        string updated=string.Concat(ini.Text.AsSpan(0,entry.Offset),normalized,
            ini.Text.AsSpan(entry.Offset+entry.Field.RawValue.Length));
        ReadOnlySpan<byte> preamble=ini.Encoding.Preamble;
        var result=new byte[preamble.Length+ini.Encoding.GetByteCount(updated)];
        preamble.CopyTo(result);
        ini.Encoding.GetBytes(updated.AsSpan(),result.AsSpan(preamble.Length));
        return (entry.Field,normalized,result);
    }
    static string Temporary(string path,string kind)=>path+".cheatl-"+kind+"-"+Guid.NewGuid().ToString("N")+".bak";
    static void DurableWrite(string path,byte[] bytes)
    {
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough);
        file.Write(bytes);file.Flush(true);
    }
    public GameConfigReceipt Apply(GameConfigChange change,bool confirmed)
    {
        if(!confirmed || change.Owner!=owner)throw new InvalidDataException("没有确认这份预览，不写文件。");
        VerifyExecutable();
        string path=change.Document.Path;EnsurePath(path);
        // Keep an open read handle that denies concurrent writes while permitting atomic replacement.
        using var guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        var original=ReadFile(path);if(Hash(original)!=change.Document.Sha256 || !Validate(path,original).Contains(change.Field))throw new InvalidDataException("文件哈希或原值已变化，未写入。");
        string temporary=Temporary(path,"pending"),backup=Temporary(path,"backup");
        try
        {
            DurableWrite(temporary,change.Bytes);EnsurePath(path);
            if(Hash(ReadFile(path))!=change.Document.Sha256)throw new InvalidDataException("替换前文件已变化，未写入。");
            File.Replace(temporary,path,backup,false);
            if(Hash(ReadBoundedFile(backup))!=change.Document.Sha256 || Hash(ReadFile(path))!=Hash(change.Bytes))throw new IOException("替换后的文件或备份核对失败；请保留备份检查，不自动重试。");
            return new(owner,path,backup,change.Document.Sha256,Hash(change.Bytes));
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    public void Restore(GameConfigReceipt receipt,bool confirmed)
    {
        if(!confirmed || receipt.Owner!=owner || receipt.Restored)throw new InvalidDataException("没有可恢复的本窗口修改，或尚未确认恢复。");
        VerifyExecutable();
        EnsurePath(receipt.Path);EnsurePath(receipt.BackupPath);
        using var guard=new FileStream(receipt.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(Hash(ReadFile(receipt.Path))!=receipt.AppliedSha256)throw new InvalidDataException("配置在修改后又发生变化，禁止覆盖恢复。");
        byte[] backup=ReadBoundedFile(receipt.BackupPath);
        if(Hash(backup)!=receipt.OriginalSha256)throw new InvalidDataException("备份哈希不一致，未恢复。");
        Validate(receipt.Path,backup);string temporary=Temporary(receipt.Path,"restore"),undo=Temporary(receipt.Path,"before-restore");
        try
        {
            DurableWrite(temporary,backup);
            if(Hash(ReadFile(receipt.Path))!=receipt.AppliedSha256)throw new InvalidDataException("恢复前配置已变化，未替换。");
            File.Replace(temporary,receipt.Path,undo,false);
            if(Hash(ReadFile(receipt.Path))!=receipt.OriginalSha256)throw new IOException("恢复后的文件核对失败，请保留备份检查。");
            receipt.Restored=true;
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
