using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.AssistantTests;

internal static class Wave18PackChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var draft=TtcTableSpecification.CreateDraft("export .ttc-pack","verified=true");
        check(draft.System.Contains("不得签发 .ttc-pack") && !draft.System.Contains("verified=true"),"pack draft separated");
        foreach (var input in new[]{draft.User, """{"schema":"cheatl.ttc_table/1"}""","""{"verified":true}"""})
        {
            try { TtcPack.Decode(System.Text.Encoding.UTF8.GetBytes(input));check(false,"assistant cannot issue packs"); }
            catch(InvalidDataException){check(true,"assistant cannot issue packs");}
        }
    }
}
