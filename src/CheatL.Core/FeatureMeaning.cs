using System.Collections.ObjectModel;
using System.Text.Json;

namespace CheatL.Core;

// Descriptive metadata only. Requests and execution policies do not consume it.
// IntendedScope describes an adapter's intent, never observed persistence.
public sealed record AttributeMeaning(string ConceptId = "", string CalculationRole = "unknown",
    string IntendedScope = "unknown", IReadOnlyList<string>? ImpactScopes = null, string Basis = "unknown");
public sealed record FeatureConcept(string Id,string Label);

public static class FeatureVocabulary
{
    static readonly (string Version,IReadOnlyDictionary<string,FeatureConcept> Concepts) catalog=Load();
    public static string Version=>catalog.Version;
    public static IReadOnlyDictionary<string,FeatureConcept> Concepts=>catalog.Concepts;
    static (string,IReadOnlyDictionary<string,FeatureConcept>) Load()
    {
        try
        {
            using var stream=typeof(FeatureVocabulary).Assembly.GetManifestResourceStream("CheatL.FeatureVocabulary.json");
            if(stream==null || stream.Length>524288)throw new InvalidDataException("Vocabulary size");
            using var json=JsonDocument.Parse(stream,new JsonDocumentOptions{MaxDepth=24});
            var root=json.RootElement;
            if(!root.GetProperty("catalog_is_not_runtime_evidence").GetBoolean())throw new InvalidDataException("Vocabulary evidence boundary");
            string version=root.GetProperty("version").GetString()??"";
            if(version.Length is <1 or >32)throw new InvalidDataException("Vocabulary version");
            var nodes=root.GetProperty("nodes");
            if(nodes.GetArrayLength()>2048)throw new InvalidDataException("Vocabulary node count");
            var result=new Dictionary<string,FeatureConcept>(StringComparer.Ordinal);
            foreach(var node in nodes.EnumerateArray())
            {
                string id=node.GetProperty("id").GetString()??"",label=node.GetProperty("label").GetString()??"";
                if(id.Length is <1 or >32 || label.Length is <1 or >96 || !result.TryAdd(id,new(id,label)))
                    throw new InvalidDataException("Vocabulary concept");
            }
            return(version,new ReadOnlyDictionary<string,FeatureConcept>(result));
        }
        catch(Exception ex) when(ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {return("unavailable",new ReadOnlyDictionary<string,FeatureConcept>(new Dictionary<string,FeatureConcept>()));}
    }
    public static AttributeMeaning Normalize(AttributeMeaning? meaning)
    {
        if(meaning==null)return new();
        return new(Concepts.ContainsKey(meaning.ConceptId??"")?meaning.ConceptId!:"",
            Roles.ContainsKey(meaning.CalculationRole??"")?meaning.CalculationRole!:"unknown",
            Scopes.ContainsKey(meaning.IntendedScope??"")?meaning.IntendedScope!:"unknown",
            Array.AsReadOnly((meaning.ImpactScopes??[]).Where(i=>i!=null&&Impacts.ContainsKey(i)).Distinct(StringComparer.Ordinal).Take(8).ToArray()),
            Bases.ContainsKey(meaning.Basis??"")?meaning.Basis!:"unknown");
    }
    static readonly IReadOnlyDictionary<string,string> Roles=new Dictionary<string,string>{
        ["unknown"]="待判断",["current_state"]="当前状态",["run_record"]="局内记录",["source"]="来源值",
        ["base_and_total"]="基础及总计",["total_cache"]="总计/缓存",["configuration"]="配置值",
        ["quantity"]="已持有数量",["timer"]="当前倒计时"};
    static readonly IReadOnlyDictionary<string,string> Scopes=new Dictionary<string,string>{
        ["unknown"]="未知",["current_object"]="当前对象",["current_stage"]="当前战斗/场景",["same_run"]="本局",["single_action"]="单次动作"};
    static readonly IReadOnlyDictionary<string,string> Impacts=new Dictionary<string,string>{
        ["attributes"]="属性",["inventory"]="道具/容器",["rules"]="玩法规则",["progress"]="进度/统计可能受影响",["unknown"]="其他影响未确认"};
    static readonly IReadOnlyDictionary<string,string> Bases=new Dictionary<string,string>{
        ["unknown"]="未确认",["adapter_contract"]="适配器结构与字段口径",["resource_semantics"]="资源键对照（效果待核对）",["reported_scope"]="适配器报告的编辑口径"};
    public static AttributeMeaning Describe(EngineAttribute field)=>Normalize(field.Meaning??new(CalculationRole:field.EditScope switch{
        "来源值"=>"source","基础及总计"=>"base_and_total","只改总计"=>"total_cache","配置（高级）"=>"configuration",_=>"unknown"},
        Basis:field.EditScope is "来源值" or "基础及总计" or "只改总计" or "配置（高级）"?"reported_scope":"unknown"));
    public static AttributeMeaning OwnedQuantity=>new("M-0045","quantity","unknown",["inventory","unknown"],"adapter_contract");
    public static string RoleLabel(AttributeMeaning meaning)=>Roles[Normalize(meaning).CalculationRole];
    public static string Compact(EngineAttribute field)
    {
        var meaning=Describe(field);return meaning.CalculationRole=="unknown"?"":Roles[meaning.CalculationRole];
    }
    public static string Details(AttributeMeaning? value)
    {
        var m=Normalize(value);
        string concept=Concepts.TryGetValue(m.ConceptId,out var term)?term.Label:"待判断";
        return $"语义：{concept}\n计算角色：{Roles[m.CalculationRole]}\n预期范围：{Scopes[m.IntendedScope]}（不是实测持续时间）\n影响范围：{string.Join("、",(m.ImpactScopes??[]).Select(i=>Impacts[i]).DefaultIfEmpty("未知"))}\n归类依据：{Bases[m.Basis]}\n本次游戏效果与实际持续性需另行核对。";
    }
}

// Each axis describes one kind of evidence. Storage agreement cannot promote
// gameplay/persistence to verified, and an unknown execution cannot be retried.
public sealed record DiagnosticVerification(string Execution="unknown",string Storage="not_checked",
    string Gameplay="not_recorded",string Persistence="not_recorded",int? ConfirmedDelta=null);
public static class DiagnosticEvidence
{
    public static DiagnosticVerification Item(ItemQuantityResult? result)=>result==null?new("unknown","unconfirmed"):
        result.OutcomeUnknown?new("unknown","unconfirmed",ConfirmedDelta:result.ConfirmedDelta):
        !result.Attempted?new("not_started",ConfirmedDelta:result.ConfirmedDelta):
        result.Verified?new("reported_completed","matched",ConfirmedDelta:result.ConfirmedDelta):
        new("unknown","unconfirmed",ConfirmedDelta:result.ConfirmedDelta);
    public static DiagnosticVerification Write(EngineWriteResult? result)=>result==null?new("unknown","unconfirmed"):
        result.ReadBackMatches?new(result.Attempted?"reported_completed":"not_started","matched"):
        !result.Attempted?new("not_started"):new("unknown","unconfirmed");
    public static DiagnosticVerification Event(string kind)=>kind switch{
        "readback_matches" or "item_count_verified"=>new("reported_completed","matched"),
        "write_not_needed"=>new("not_started","matched"),
        "write_rejected" or "item_rejected"=>new("not_started"),
        "later_sample_matches"=>new(Storage:"sample_matches",Persistence:"discrete_sample_only"),
        "later_sample_changed" or "related_quantity_changed"=>new(Storage:"sample_changed",Persistence:"discrete_sample_only"),
        "lock_prepared"=>new("ready_to_arm"),
        "lock_enabled" or "lock_waiting" or "lock_verifying" or "lock_resumed"=>new("armed_or_waiting"),
        _=>new()};
    public static string Summary(DiagnosticVerification? evidence)
    {
        if(evidence==null)return "未记录";
        if(evidence.Execution=="unknown"&&evidence.Storage=="not_checked")return "状态记录；本次实机效果未记录";
        string execution=evidence.Execution switch{"not_started"=>"未执行","reported_completed"=>"报告已完成",
            "armed_or_waiting"=>"启用/等待","ready_to_arm"=>"待启用",_=>"执行未知"};
        string storage=evidence.Storage switch{"matched"=>"回读一致","sample_matches"=>"采样一致","sample_changed"=>"采样变化","unconfirmed"=>"回读未确认",_=>"未核对存储"};
        return execution+"；"+storage+"；本次实机效果未记录";
    }
    public static string ShortSummary(DiagnosticVerification? evidence)=>evidence switch{
        {Execution:"not_started",Storage:"matched"}=>"无需写入，存储核对一致",
        {Execution:"not_started"}=>"未执行",
        {Execution:"ready_to_arm"}=>"待启用",
        {Execution:"armed_or_waiting"}=>"已启用/等待核验",
        {Execution:"unknown",ConfirmedDelta:not (null or 0)}=>"部分确认，结果未知",
        {Storage:"matched"}=>"回读一致，效果待核对",
        {Storage:"sample_matches"}=>"采样一致，持续待核对",
        {Storage:"sample_changed"}=>"采样变化，原因未确认",
        {Storage:"unconfirmed"}=>"执行结果未知",
        _=>"状态记录"};
}
