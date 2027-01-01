using System.Text.Json;
using CheatL.Assistant;

internal static class ScreenTranslationTests
{
    public static void Run(Action<bool,string> check)
    {
        var now=DateTimeOffset.UtcNow;var gate=new ScreenTextGate();
        check(gate.Observe("+10 Armor",now)=="" && gate.Observe("+10 Armor",now.AddMilliseconds(300))=="" && gate.Observe("+10 Armor",now.AddSeconds(2))=="+10 Armor","screen translation waits for stable text instead of sending each observation");
        gate.Complete("+10 Armor",new("+10 护甲",false));
        check(gate.Observe(" +10   Armor\n",now.AddSeconds(4))=="","normalized repeated text is not requested again");
        check(gate.Observe("",now.AddSeconds(6))=="" && gate.Observe("+10 Armor",now.AddSeconds(8))=="" && gate.Observe("+10 Armor",now.AddSeconds(10))=="+10 Armor" && gate.TryCache("+10 Armor",out var a) && a.Text=="+10 护甲","disappearing and reappearing text uses bounded session cache");
        check(new ScreenTextGate().Observe("new",now,true)=="new","explicit hotkey translation does not require stabilization delay");
        check(!new ScreenTextGate().TryCache("+10 Armor",out _),"new API/game session has no other session cached translation");
        for(int i=0;i<12;i++)check(gate.AllowRequest(now.AddSeconds(i)),"screen request budget accepts one of first twelve");
        check(!gate.AllowRequest(now.AddSeconds(12)) && gate.AllowRequest(now.AddMinutes(1)),"automatic requests stop at twelve per rolling minute and recover without a retry burst");
        for(int i=0;i<140;i++)gate.Complete("text"+i,new("译文"+i,false));
        check(!gate.TryCache("text0",out _) && gate.TryCache("text139",out _),"old cache entries are evicted at128");
        var draft=ScreenTranslation.Draft("+10 Armor\n-2% Damage","Synthetic Game","Armor=护甲");
        check(draft.System.Contains("仅返回译文") && draft.User.Contains("-2% Damage") && draft.User.Contains("Armor=护甲") && !draft.Preview.Contains("credential"),"screen draft contains selected original terms and game only, no credential or image");
        check(ScreenTranslation.SameNumbers("+10 Armor -2% Damage","+10 护甲 -2% 伤害") && !ScreenTranslation.SameNumbers("-2% Damage","+2% 伤害") && !ScreenTranslation.SameNumbers("2 Armor","护甲"),"numeric check detects dropped values and reversed signs without changing translated values");
        bool oversized=false;try{ScreenTranslation.Draft(new string('a',2401),"","");}catch(ArgumentException){oversized=true;}
        check(oversized,"screen input cap rejects before network instead of truncating data silently");
        check(!new ScreenRegion(double.NaN,0,.2,.2).Valid && !new ScreenRegion(.9,0,.2,.2).Valid && new ScreenRegion(.1,.2,.3,.4).Valid,"region validation rejects nonfinite and out-of-window crop");
        string dir=Path.Combine(Path.GetTempPath(),"CheatL-screen-test-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);string path=Path.Combine(dir,"screen.json");
        try
        {
            var store=new ScreenPreferencesStore(path);string key=ScreenPreferencesStore.GameKey("C:/synthetic-game.exe");
            var p=new ScreenPreferences(key,new(.1,.2,.3,.4),"test-profile",Glossary:"Armor=护甲",GameName:"Synthetic");
            check(store.Load(key)==null,"first-run screen preferences are empty without auto-start");store.Save(p);
            check(store.Load(key)==p,"game crop profile selection terms and appearance roundtrip without credentials");
            string first=File.ReadAllText(path);store.Save(p with{Mode=1});
            check(File.ReadAllText(Directory.GetFiles(dir,"screen.json.bak.*").Single())==first && store.Load(key)?.Mode==1,"explicit second save retains unique previous preferences backup");
            File.WriteAllText(path,"{\"Version\":99,\"Games\":[]}");string corrupt=File.ReadAllText(path);bool rejected=false;
            try{store.Save(p);}catch(InvalidDataException){rejected=true;}
            check(rejected && File.ReadAllText(path)==corrupt,"future configuration is preserved and not overwritten by save");
            File.WriteAllText(path,JsonSerializer.Serialize(new{Version=1,Games=new[]{p with{ProfileId=null!}}}));rejected=false;
            try{store.Load(key);}catch(InvalidDataException){rejected=true;}
            check(rejected,"corrupted nullable preference fields fail with explicit validation");
            check(!first.Contains("Source") && !first.Contains("Translation") && !first.Contains("\"Key\":"),"preference format omits translation history screenshots and API secret");
        }
        finally{Directory.Delete(dir,true);}
    }
}
