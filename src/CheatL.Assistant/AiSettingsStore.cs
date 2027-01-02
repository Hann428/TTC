using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CheatL.Assistant;

public sealed record AiProfileInfo(string Id,string Name);
[SupportedOSPlatform("windows")]
public sealed class AiSettingsStore(string path)
{
    sealed record Legacy(int Version,string Endpoint,string Model,bool Streaming,string? ProtectedKey,bool WebSearch=false);
    sealed record Profile(string Id,string Name,string Endpoint,string Model,bool Streaming,string? ProtectedKey,bool WebSearch=false,string Thinking="default",string Effort="default",string ParameterProtocol="auto",string ToolConfirmMode="ask");
    sealed record Disk(int Version,string ActiveId,List<Profile> Profiles);
    static byte[] Entropy(string endpoint)=>SHA256.HashData(Encoding.UTF8.GetBytes("CheatL.BYOK.v1\n"+endpoint));
    public bool RecoverCorruptSettings() => UserDataPaths.RecoverJson(path, 2, () => Read());

    Disk Read()
    {
        if(!File.Exists(path))return new(2,"",[]);
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("AI配置目标不能是链接。");
        if(new FileInfo(path).Length>262144)throw new InvalidDataException("AI配置文件过大。");
        string text=UserDataPaths.StrictText(File.ReadAllBytes(path));using var json=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=16});
        if(json.RootElement.ValueKind!=JsonValueKind.Object || !json.RootElement.TryGetProperty("Version",out var verEl) || verEl.ValueKind!=JsonValueKind.Number || !AssistantProtocol.Unique(json.RootElement) || !verEl.TryGetInt32(out int version))
            throw new InvalidDataException("AI配置版本字段缺失或无效。");
        if(version==1)
        {
            var old=JsonSerializer.Deserialize<Legacy>(text)??throw new InvalidDataException("旧AI配置格式错误。");
            if(old.Endpoint==null || old.Model==null)throw new InvalidDataException("旧AI配置缺少必要字段。");
            return new(2,"legacy",[new("legacy","默认配置（旧版）",old.Endpoint,old.Model,old.Streaming,old.ProtectedKey,old.WebSearch)]);
        }
        if(version!=2)throw new InvalidDataException("AI配置版本尚不支持。");
        var disk=JsonSerializer.Deserialize<Disk>(text)??throw new InvalidDataException("AI配置格式错误。");
        // Only a single unambiguous old profile can supply an omitted active id.
        if (!json.RootElement.TryGetProperty("ActiveId", out _) && disk.Profiles is [{ } single])
            disk = disk with { ActiveId = single.Id };
        if(disk.Profiles==null || disk.Profiles.Count>20 || disk.Profiles.Any(p=>p==null || string.IsNullOrWhiteSpace(p.Id) || p.Id.Length>64 || p.Id.Any(char.IsControl) || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length>80 || p.Name.Any(char.IsControl) || string.IsNullOrWhiteSpace(p.Endpoint) || string.IsNullOrWhiteSpace(p.Model) || p.Thinking==null || p.Effort==null || p.ParameterProtocol==null)
            || disk.Profiles.Select(p=>p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=disk.Profiles.Count
            || disk.Profiles.Select(p=>p.Id).Distinct().Count()!=disk.Profiles.Count || disk.Profiles.Count>0 && !disk.Profiles.Any(p=>p.Id==disk.ActiveId))throw new InvalidDataException("AI配置清单不完整或重复，未修改原文件。");
        return disk;
    }
    public IReadOnlyList<AiProfileInfo> Profiles()=>Read().Profiles.Select(p=>new AiProfileInfo(p.Id,p.Name)).ToArray();
    public string ActiveId=>Read().ActiveId;
    public AiConnection? Load(string? id=null)
    {
        var disk=Read();var stored=disk.Profiles.FirstOrDefault(p=>p.Id==(id??disk.ActiveId));
        if(stored==null)return null;
        string key="";
        if(stored.ProtectedKey is {Length:>0})
        {
            var bytes=ProtectedData.Unprotect(Convert.FromBase64String(stored.ProtectedKey),Entropy(stored.Endpoint),DataProtectionScope.CurrentUser);
            try{key=Encoding.UTF8.GetString(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
        }
        var settings=new AiConnection(stored.Endpoint,stored.Model,key,stored.Streaming,stored.WebSearch,stored.Thinking,stored.Effort,stored.ParameterProtocol,AiToolConfirmModes.Normalize(stored.ToolConfirmMode));
        settings.Validate(requireCredential:false);return settings;
    }
    public void Save(AiConnection settings,bool rememberKey)=>SaveProfile("default","默认配置",settings,rememberKey);
    public string SaveProfile(string? id,string name,AiConnection settings,bool rememberKey)
    {
        settings.Validate(requireCredential:false);name=name.Trim();
        if(name.Length is 0 or >80 || name.Any(char.IsControl))throw new ArgumentException("请填写配置名称（最多80字符）。");
        var disk=Read();id??=Guid.NewGuid().ToString("N");
        if(string.IsNullOrWhiteSpace(id) || id.Length>64 || id.Any(char.IsControl))throw new ArgumentException("配置编号不支持。");
        var entries=disk.Profiles.Where(p=>p.Id!=id).ToList();if(entries.Count>=20)throw new ArgumentException("最多保存20套API配置。");
        if(entries.Any(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("已有同名API配置，请使用不同名称，避免选错服务。");
        string? ciphertext=null;
        if(rememberKey && settings.Key.Length>0)
        {
            var bytes=Encoding.UTF8.GetBytes(settings.Key);
            try{ciphertext=Convert.ToBase64String(ProtectedData.Protect(bytes,Entropy(settings.Endpoint),DataProtectionScope.CurrentUser));}
            finally{CryptographicOperations.ZeroMemory(bytes);}
        }
        var entry=new Profile(id,name,settings.Endpoint,settings.Model,settings.Streaming,ciphertext,settings.WebSearch,settings.Thinking,settings.Effort,settings.ParameterProtocol,settings.ToolConfirmMode);
        int index=disk.Profiles.FindIndex(p=>p.Id==id);if(index<0)entries.Add(entry);else entries.Insert(index,entry);
        Write(new(2,id,entries));return id;
    }
    public void Select(string id)
    {
        var disk=Read();if(!disk.Profiles.Any(p=>p.Id==id))throw new ArgumentException("所选配置不存在。");
        Write(disk with{ActiveId=id});
    }
    public void Delete(string id)
    {
        var disk=Read();var entries=disk.Profiles.Where(p=>p.Id!=id).ToList();
        Write(new(2,disk.ActiveId==id?entries.FirstOrDefault()?.Id??"":disk.ActiveId,entries));
    }
    void Write(Disk disk)
    {
        string full=Path.GetFullPath(path),directory=Path.GetDirectoryName(full)!;Directory.CreateDirectory(directory);
        if(File.Exists(full) && (File.GetAttributes(full)&FileAttributes.ReparsePoint)!=0)throw new IOException("AI配置目标不能是链接。");
        string temp=full+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            string serialized=JsonSerializer.Serialize(disk);if(Encoding.UTF8.GetByteCount(serialized)>262144)throw new InvalidDataException("AI配置总大小超过256KiB，未修改原文件。");
            File.WriteAllText(temp,serialized);
            _=JsonSerializer.Deserialize<Disk>(File.ReadAllText(temp))??throw new InvalidDataException("新AI配置校验失败。");
            if(File.Exists(full))
            {
                using var old=JsonDocument.Parse(File.ReadAllText(full),new JsonDocumentOptions{MaxDepth=16});
                if(old.RootElement.ValueKind==JsonValueKind.Object && old.RootElement.TryGetProperty("Version",out var oldVer) && oldVer.TryGetInt32(out int ov) && ov==1)
                    File.Copy(full,full+".v1-"+DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")+"-"+Guid.NewGuid().ToString("N")+".bak",false);
            }
            File.Move(temp,full,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    public void Forget(){if(File.Exists(path))File.Delete(path);}

    sealed record WebCompanionDisk(int Version, string SiteId, string CustomUrl, string RecentProviderId = "");

    string WebCompanionPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "web-companion.json");

    public (string SiteId, string CustomUrl) LoadWebCompanionPreference()
    {
        var full = LoadAssistantQuickPreferences();
        return (full.SiteId, full.CustomUrl);
    }

    public (string SiteId, string CustomUrl, string RecentProviderId) LoadAssistantQuickPreferences()
    {
        try
        {
            string full = WebCompanionPath;
            if (!File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return ("", "", "");
            if (new FileInfo(full).Length > 8192) return ("", "", "");
            string text = UserDataPaths.StrictText(File.ReadAllBytes(full));
            var disk = JsonSerializer.Deserialize<WebCompanionDisk>(text);
            if (disk == null || disk.Version != 1) return ("", "", "");
            string siteId = string.IsNullOrWhiteSpace(disk.SiteId) ? "" : WebAiCompanion.FindSite(disk.SiteId).Id;
            string customUrl = (disk.CustomUrl ?? "").Trim();
            if (customUrl.Length > 500 || customUrl.Any(char.IsControl)) customUrl = "";
            string recentProvider = AiProviderPresets.FindById(disk.RecentProviderId)?.Id ?? "";
            return (siteId, customUrl, recentProvider);
        }
        catch
        {
            return ("", "", "");
        }
    }

    public void SaveWebCompanionPreference(string siteId, string? customUrl, string? recentProviderId = null)
    {
        try
        {
            string full = WebCompanionPath;
            string directory = Path.GetDirectoryName(full)!;
            Directory.CreateDirectory(directory);
            if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return;
            var existing = LoadAssistantQuickPreferences();
            string safeSite = string.IsNullOrWhiteSpace(siteId) ? existing.SiteId : WebAiCompanion.FindSite(siteId).Id;
            string safeCustom = customUrl == null ? existing.CustomUrl : customUrl.Trim();
            if (safeCustom.Length > 500 || safeCustom.Any(char.IsControl)) safeCustom = "";
            string safeProvider = recentProviderId == null
                ? existing.RecentProviderId
                : (AiProviderPresets.FindById(recentProviderId)?.Id ?? "");
            string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new WebCompanionDisk(1, safeSite, safeCustom, safeProvider)));
                File.Move(temp, full, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch { }
    }
}
