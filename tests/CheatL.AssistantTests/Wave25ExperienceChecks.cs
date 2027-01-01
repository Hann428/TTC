using CheatL.Assistant;
using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;

namespace CheatL.AssistantTests;

internal static class Wave25ExperienceChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var dir = Directory.CreateTempSubdirectory("cheatl-mem25-");
        try
        {
            string path = Path.Combine(dir.FullName,"exp.sqlite");
            var store = new LocalExperienceStore(path);
            const string privateText = @"C:\Users\PrivateUser\local-name";
            var example = new FewShotMemoryExample("Owner","Health","Int32","生命","health","none",2,0,true);
            string fp = store.TouchGameFingerprint(privateText,1,1,"unity");
            store.TryRecordVerifiedField(fp,privateText,privateText,privateText,"engine_field",privateText,
                privateText,privateText,privateText,antiSnapbackMethod:privateText);
            store.RecordPatchOutcome(fp,privateText,privateText,false,true,privateText);
            string output = Path.Combine(dir.FullName,"feedback.jsonl");
            foreach (var export in new Func<string,int>[] {store.ExportDesensitizedJsonl,store.ExportDesensitizedFeedbackJsonl})
            {
                check(export(output)==2 && !File.ReadAllText(output).Contains("PrivateUser"), "both exports reject non-category text");
            }
            check(LocalMemoryFewShotBuilder.FormatExamples([example],1).ExampleCount==0, "tiny prompt budget");
            foreach (int limit in new[] { -1, 0, 1, 18, 60, 85, 100, 160, 320, 640 })
            {
                var ctx = LocalMemoryFewShotBuilder.FormatExamples([example,example],maxTokens:limit);
                check(Encoding.UTF8.GetByteCount(ctx.PromptSnippet) <= Math.Max(0,limit) &&
                    (ctx.ExampleCount == 0 ? ctx == LocalMemoryFewShotBuilder.Empty : ctx.PromptSnippet.EndsWith(')')),
                    "budget includes header and never cuts an example " + limit);
            }
            check(LocalMemoryFewShotBuilder.FormatExamples([example],maxTokens:160).ExampleCount==1 &&
                LocalMemoryFewShotBuilder.SanitizeSnippet("1234",2)=="12", "nonempty under fitting budgets");

            string[] lines = File.ReadAllLines(output);
            File.WriteAllLines(output,lines.Concat(lines));
            var other = new LocalExperienceStore(Path.Combine(dir.FullName,"import.sqlite"));
            check(other.ImportDesensitizedJsonl(output)==2 && other.ImportDesensitizedJsonl(output)==0,
                "dedup across lines and replays");
            check(other.ListAllExperiences().Count==0 && other.QueryFewShotExamples(fp,"unity").Count==0,
                "import cannot synthesize verified local experience");
            string rejected = Path.Combine(dir.FullName,"rejected.sqlite");
            foreach (var bad in new[] {
                lines[0].Replace("\"other\"", "\"PrivateUser\""),
                lines[0].Replace("\"success_count\":1","\"success_count\":-1"),
                lines[0].Insert(1,"\"kind\":\"field_experience\","),
                lines[0].Insert(1,"\"path\":\"PrivateUser\","),
                lines[1].Replace("\"motif_key\":null","\"motif_key\":\"game\""),
                lines[0][..^1], new string('x',2049) })
            {
                File.WriteAllLines(output,[lines[0],bad]);
                try { new LocalExperienceStore(rejected).ImportDesensitizedJsonl(output); check(false,"bad import"); }
                catch (InvalidDataException) { check(!File.Exists(rejected),"whole batch rejected before mutation"); }
            }

            bool Record(LocalExperienceStore db,string sig,string type="Int32",bool ok=true) =>
                db.TryRecordVerifiedField(fp,"unity","health","生命","engine_field",sig,type,"user_manual",succeeded:ok);
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writers = Enumerable.Range(0,3).Select(async i =>
            {
                var peer = new LocalExperienceStore(path);
                await barrier.Task;
                for (int j=0;j<20;j++)
                {
                    if (!Record(peer,"Owner.Health")) return false;
                    if (j%5==0) peer.ExportDesensitizedJsonl(output);
                    if (peer.QueryFieldExperiences(fp).Count==0) return false;
                }
                return true;
            }).ToArray();
            barrier.SetResult();
            check((await Task.WhenAll(writers)).All(x=>x),"concurrent per-instance writers/readers");
            check(!Record(store,"Owner.Health","Float32") &&
                store.QueryFieldExperiences(fp).Single(x=>x.LocatorSignature=="Owner.Health").SuccessCount==60,
                "one row, no lost votes, reject conflicting type");
            check(File.ReadLines(output).All(line => JsonSerializer.Deserialize<JsonElement>(line).ValueKind==JsonValueKind.Object),
                "racing export does not tear lines");

            Record(store,"aged");
            Record(store,"ancient");
            Record(store,"negative",ok:false);
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path,Pooling=false }.ToString()))
            {
                sql.Open();
                using var cmd = sql.CreateCommand();
                cmd.CommandText = """
                    UPDATE verified_field_experiences SET last_verified_utc =
                        datetime('now',CASE locator_signature WHEN 'aged' THEN '-100 days' ELSE '-200 days' END);
                    """;
                cmd.ExecuteNonQuery();
            }
            var clean = new LocalExperienceStore(path);
            _ = clean.ListAllExperiences();
            check(clean.QueryFieldExperiences(fp).Count==5,"review remains non-mutating");
            Record(clean,"fresh");
            var rows = clean.QueryFieldExperiences(fp,includeStale:true);
            check(rows.Single(x=>x.LocatorSignature=="aged").VersionStatus=="stale_version" &&
                rows.All(x=>x.LocatorSignature!="ancient"),"quarantine at 90 days and expire at 180");
            check(rows.Any(x=>x.SuccessCount==60) && rows.Any(x=>x.FailureCount==1),
                "preserve confirmed fields and negative evidence");
            Record(clean,"aged");
            check(clean.QueryFieldExperiences(fp).Any(x=>x.LocatorSignature=="aged"),"explicit revalidation");
            byte[] broken = "this is a truncated synthetic sqlite fixture"u8.ToArray();
            File.WriteAllBytes(path,broken);
            check(Record(clean,"after.recovery"),"write after corrupt header");
            check(dir.GetFiles("exp.sqlite.corrupt.*").Any(p=>File.ReadAllBytes(p.FullName).SequenceEqual(broken)),
                "verbatim corrupt bytes backed up");
            check(clean.QueryFieldExperiences(fp).Single().LocatorSignature=="after.recovery","new store independent");
        }
        finally { dir.Delete(true); }
    }
}
