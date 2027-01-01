using System.Windows;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;
public partial class MainWindow
{
    readonly GameGenreCatalog gameGenreCatalog = new();
    GameProfile gameProfile=new();
    GameGenreLookupResult? preStageGenre;
    CancellationTokenSource? preStageGenreCancellation;
    string profileToken="";
    IMemorySource? profileSource;
    bool profileGameplayConfirmed;
    int profileRevision;
    CancellationTokenSource? profileCancellation;
    void ObserveGameProfile()
    {
        if(trainerOffline || closing)return;
        var source = scanner?.Memory;
        ObserveStaticEngineProfile(source);
        string token = source is null ? "" : $"{source.ProcessId}:{source.StartTicks}";
        if (token != profileToken)
        {
            profileToken = token;
            profileCancellation?.Cancel();
            preStageGenreCancellation?.Cancel();
            preStageGenreCancellation?.Dispose();
            preStageGenreCancellation = null;
            preStageGenre = null;
            ResetGamePackIndex();
            ShowGameProfile(new());
        }
        if (!ReferenceEquals(profileSource, source))
        {
            profileSource = source;
            if (source != null)
            {
                int nextRevision = ++profileRevision;
                _ = LoadGameProfile(token, source, nextRevision);
                ObserveGamePackIndex(token, source, nextRevision);
            }
        }
        if (engineSnapshot is { } snapshot && source != null && snapshot.ProcessId == source.ProcessId
            && snapshot.StartTicks == source.StartTicks && gameProfile.Engine != snapshot.Engine)
        {
            gameProfile=gameProfile with{Engine=snapshot.Engine};ProfileEngine.Text=gameProfile.Engine;UpdateProfileSummary();
        }
    }
    async Task LoadGameProfile(string token,IMemorySource source,int revision)
    {
        GameProfile loaded;
        string? inspectedEngine = connectionInspection is { } inspection && ReferenceEquals(inspection.Source, source)
            ? inspection.Engine : null;
        string engine = inspectedEngine ?? "引擎待核对";
        string path = source.ExecutablePath;
        try
        {
            (loaded, engine) = await Task.Run(() =>
            {
                string detected = inspectedEngine ?? InspectEngine(source);
                try { return (GameProfiles.Inspect(path), detected); }
                catch (Exception) { return (new GameProfile(Source: "本机资料匹配失败；可手工补充"), detected); }
            });
        }
        catch(Exception){loaded=new(Source:"本机资料匹配失败；可手工补充");}
        if (closing || profileToken != token || profileRevision != revision || !ReferenceEquals(scanner?.Memory, source))
            return;
        if (engineSnapshot is { } snapshot && snapshot.ProcessId == source.ProcessId && snapshot.StartTicks == source.StartTicks)
            engine = snapshot.Engine;

        // Local inspection owns installation metadata. The text boxes may hold a newer draft.
        var profile = gameProfile with
        {
            LocalName = loaded.LocalName,
            AppId = loaded.AppId,
            BuildId = loaded.BuildId,
            FileVersion = loaded.FileVersion,
            Source = loaded.Source,
            Engine = engine
        };
        if (profileGameplayConfirmed)
            profile = profile.Confirm(profile.ChineseName, profile.EnglishName, profile.Version, profile.Gameplay);

        // Pre-stage genre lookup: instant offline lookup table + local cache (<1ms, 0 network).
        preStageGenre = gameGenreCatalog.TryLookupLocal(profile.AppId);
        trainerLastRanks = null;
        ShowGameProfileMetadata(profile);

        // If not in offline index or cache yet, silently try one read-only Steam AppID lookup in background (auto-cached).
        if (preStageGenre == null && profile.AppId.Length > 0 && !trainerOffline)
            _ = LookupPreStageGenreOnlineAsync(token, profile.AppId, revision);
    }

    async Task LookupPreStageGenreOnlineAsync(string token, string appId, int revision)
    {
        preStageGenreCancellation?.Cancel();
        preStageGenreCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        preStageGenreCancellation = cts;
        try
        {
            var found = await gameGenreCatalog.LookupOnlineSteamAsync(appId, cts.Token);
            if (found == null || closing || token != profileToken || revision != profileRevision || cts.IsCancellationRequested)
                return;
            preStageGenre = found;
            trainerLastRanks = null;
            RefreshTrainer();
        }
        catch (Exception)
        {
            // Offline or Steam unreachable: gracefully stay on local field inference.
        }
    }
    void UpdateProfileSummary(){ProfileSummary.Text=$"{gameProfile.Summary}　·　{gameProfile.Engine}";ProfileSummary.ToolTip=gameProfile.Reference;}
    void ShowGameProfile(GameProfile profile,bool gameplayConfirmed=false)
    {
        profileGameplayConfirmed=gameplayConfirmed;
        ProfileChinese.Text = profile.ChineseName;
        ProfileEnglish.Text = profile.EnglishName;
        ProfileVersion.Text = profile.Version;
        ProfileGameplay.Text = profile.Gameplay;
        ShowGameProfileMetadata(profile);
    }
    void ShowGameProfileMetadata(GameProfile profile)
    {
        gameProfile = profile;
        ProfileEngine.Text = profile.Engine;
        ProfileBuild.Text=$"Steam AppID：{(profile.AppId.Length>0?profile.AppId:"待确认")}　·　Steam BuildID：{(profile.BuildId.Length>0?profile.BuildId:"待确认")}　·　文件产品版本：{(profile.FileVersion.Length>0?profile.FileVersion:"待确认")}";
        ProfileSource.Text=profile.Source;MatchProfile.IsEnabled=profile.AppId.Length>0 && profileCancellation==null;UpdateProfileSummary();
        RefreshTrainer();
    }
    void ConfirmProfile_Click(object sender,RoutedEventArgs e)
    {
        profileCancellation?.Cancel();ShowGameProfile(gameProfile.Confirm(ProfileChinese.Text,ProfileEnglish.Text,ProfileVersion.Text,ProfileGameplay.Text),true);
        var confirmedGenre = AttributeRankingEngine.FromDescription(gameProfile.Gameplay);
        if (confirmedGenre != TrainerSubGenre.General && gameProfile.AppId.Length > 0)
        {
            string gk = AttributeRankingEngine.GenreKey(confirmedGenre);
            gameGenreCatalog.RecordKnownGenre(gameProfile.AppId, gk, "用户确认", gameProfile.Gameplay);
            preStageGenre = new(gk, "用户确认", gameProfile.Gameplay);
        }
        trainerLastRanks = null;
        Tell("本次游戏资料已确认，可复制或显式带入AI；未改变属性识别/写入规则。");
    }
    void CopyProfile_Click(object sender,RoutedEventArgs e)
    {
        try{Clipboard.SetText(gameProfile.Reference);Tell("已复制已确认/已匹配的游戏资料；未确认的输入需先点确认本次资料。");}
        catch(Exception){Tell("剪贴板暂不可用，可在资料文本框选择复制。");}
    }
    async void MatchProfile_Click(object sender,RoutedEventArgs e)
    {
        if(profileCancellation!=null)return;
        string token=profileToken;var original=gameProfile;var cancel=new CancellationTokenSource();profileCancellation=cancel;MatchProfile.IsEnabled=false;
        ProfileSource.Text="正在向Steam匹配中英文（仅发送AppID和语言，最多15秒）…";
        try
        {
            var matched=await GameProfiles.MatchSteamAsync(original,cancel.Token);
            if(closing || token!=profileToken || cancel.IsCancellationRequested)return;
            // Never overwrite text edited while the network request was in flight.
            if(ProfileChinese.Text!=original.ChineseName || ProfileEnglish.Text!=original.EnglishName || ProfileVersion.Text!=original.Version || ProfileGameplay.Text!=original.Gameplay)
            {ProfileSource.Text="输入已变化，未采用晚到的Steam资料；请确认资料或重新匹配。";return;}
            ShowGameProfile(matched with{Engine=gameProfile.Engine});
            var matchedGenre = AttributeRankingEngine.FromDescription(matched.Gameplay);
            if (matchedGenre != TrainerSubGenre.General && matched.AppId.Length > 0)
            {
                string gk = AttributeRankingEngine.GenreKey(matchedGenre);
                gameGenreCatalog.RecordKnownGenre(matched.AppId, gk, "在线查询", matched.Gameplay);
                preStageGenre = new(gk, "在线查询", matched.Gameplay);
                trainerLastRanks = null;
                RefreshTrainer();
            }
        }
        catch(OperationCanceledException){if(!closing && token==profileToken)ProfileSource.Text="资料匹配已取消或超时；保留当前资料。";}
        catch(Exception){if(!closing && token==profileToken)ProfileSource.Text="Steam公开资料暂不可用或格式不符；保留当前资料，可手工补充。";}
        finally{profileCancellation=null;cancel.Dispose();if(!closing)MatchProfile.IsEnabled=gameProfile.AppId.Length>0;}
    }
}
