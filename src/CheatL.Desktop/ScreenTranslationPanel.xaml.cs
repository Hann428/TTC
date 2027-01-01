using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CheatL.Assistant;

namespace CheatL.Desktop;

internal sealed record TranslationHistory(DateTimeOffset At,string Source,string Translation,string Note)
{public string Label=>$"{At:HH:mm:ss}　{Note}　{Source.Replace('\n',' ')}";}
public partial class ScreenTranslationPanel:UserControl
{
    AiSettingsStore? settings;ScreenPreferencesStore? preferences;
    readonly DispatcherTimer scanTimer=new(){Interval=TimeSpan.FromSeconds(2)};
    readonly DispatcherTimer focusTimer=new(){Interval=TimeSpan.FromMilliseconds(300)};
    readonly ObservableCollection<TranslationHistory> history=[];
    ScreenRegion? region;
    ScreenTarget? sessionTarget;
    AiConnection? connection;
    ScreenTextGate gate=new();
    CancellationTokenSource? lifetime,requestCancel;
    TranslationOverlay? overlay;
    RegionSelector? activeSelector;
    bool ready,offline,busy,automatic,hidden,hadFocus,positioned,savedPosition,loading,shutdown;
    int revision,focusRevision;
    string language="",game="",terms="",profile="",shownSource="";
    internal Func<ScreenTarget,bool> IsForeground=ScreenCapture.Foreground;
    internal Func<ScreenTarget,bool> IsAlive=ScreenCapture.Alive;
    internal Func<ScreenTarget,ScreenRegion,BitmapSource> Capture=ScreenCapture.Capture;
    internal Func<BitmapSource,string,CancellationToken,Task<string>> Recognize=ScreenCapture.Recognize;
    internal Func<AiConnection,AiDraft,CancellationToken,Task<AiAnswer>> Request=(c,d,t)=>AssistantClient.SendAsync(c,d,null,t);
    internal Func<string,AiConnection?>? ResolveConnection;
    public ScreenTranslationPanel()
    {
        InitializeComponent();History.ItemsSource=history;ready=true;
        scanTimer.Tick+=async(_,_)=>await ReadAndTranslate(false);
        focusTimer.Tick+=(_,_)=>ObserveFocus();
        PreviewMouseDown+=Panel_PreviewMouseDown;
    }
    public void Initialize(AiSettingsStore store,ScreenPreferencesStore layouts,bool test=false)
    {
        settings=store;preferences=layouts;offline=test;
        if(!test){RefreshProfiles();try{OcrLanguage.ItemsSource=ScreenCapture.Languages();OcrLanguage.SelectedItem=((string[]?)OcrLanguage.ItemsSource)?.FirstOrDefault(l=>l.StartsWith("en-"))??((string[]?)OcrLanguage.ItemsSource)?.FirstOrDefault();}catch{Say("系统OCR不可用；原修改器与AI助手仍可使用。");}}
    }
    void Say(string text)=>Status.Text=text;
    ScreenTarget? SelectedTarget=>Targets.SelectedItem as ScreenTarget;
    void RefreshWindows_Click(object sender,RoutedEventArgs e)
    {
        Stop();try{Targets.ItemsSource=ScreenCapture.Targets();Say("请选择游戏窗口；工具不连接进程、不自动截图。");}catch{Say("无法枚举窗口，请检查目标是否已打开。");}
    }
    void RefreshProfiles_Click(object sender,RoutedEventArgs e){Stop();RefreshProfiles();}
    void RefreshProfiles()
    {
        string? selected=(Profiles.SelectedItem as AiProfileInfo)?.Id;
        try{var list=settings?.Profiles()??[];Profiles.ItemsSource=list;Profiles.SelectedItem=list.FirstOrDefault(p=>p.Id==selected);if(list.Count==0)Say("还没有已保存API配置，请先在AI助手页保存。此页不会自动使用其它服务。");}
        catch{Say("API配置无法读取，原文件未覆盖；请在AI助手页检查。");}
    }
    void Target_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || loading)return;CancelShortcutRecording(restoreHotkeys:false);Stop();UnregisterHotkeys();Hotkeys.IsChecked=false;region=null;savedPosition=false;positioned=false;SourceText.Text=ResultText.Text="";history.Clear();GameName.Text="";
        for(int i=0;i<3;i++)shortcuts[i]=(System.Windows.Input.Key.F7+i,System.Windows.Input.ModifierKeys.Control|System.Windows.Input.ModifierKeys.Alt);RefreshShortcutLabels();
        if(SelectedTarget is {} target)
        {
            try
            {
                if(preferences?.Load(target.GameKey) is {} p)
                {
                    loading=true;region=p.Region;DisplayMode.SelectedIndex=p.Mode;FontScale.Value=p.FontSize;GlassOpacity.Value=p.Opacity;Original.IsChecked=p.Original;Glossary.Text=p.Glossary;GameName.Text=p.GameName;
                    if(p.Shortcuts is {Count:3})for(int i=0;i<3;i++)shortcuts[i]=((System.Windows.Input.Key)p.Shortcuts[i].Key,(System.Windows.Input.ModifierKeys)p.Shortcuts[i].Modifiers);
                    RefreshShortcutLabels();
                    Profiles.SelectedItem=(Profiles.ItemsSource as IEnumerable<AiProfileInfo>)?.FirstOrDefault(i=>i.Id==p.ProfileId);OcrLanguage.SelectedItem=p.OcrLanguage;
                    EnsureOverlay();overlay!.Width=p.Width;if(p.Left!=-1 && p.Top!=-1){overlay.Left=p.Left;overlay.Top=p.Top;savedPosition=true;}
                    Say("已载入本游戏布局；自动翻译与快捷键未自动开启。");
                }
                else{Glossary.Text="";Say("选择原文语言和翻译API配置，再框选文字区域。");}
            }
            catch{Say("本游戏汉化布局无法读取，原文件保留；可重新框选，未自动覆盖保存。");}
            finally{loading=false;}
        }
        RefreshRegion();ApplyAppearance();
    }
    void Context_Changed(object sender,RoutedEventArgs e)
    {if(!ready || loading)return;Stop();Say("配置已变化，旧请求已取消；请重新开始翻译。");}
    async void SelectRegion_Click(object sender,RoutedEventArgs e)=>await SelectRegion();
    internal async Task SelectRegion()
    {
        if(busy || shutdown || SelectedTarget is not {} target)return;
        Stop();
        int expected=revision;
        busy=true;SetUi();
        try
        {
            if(!IsAlive(target))throw new InvalidOperationException("目标窗口已关闭，请刷新窗口。");
            RegionSelector.SetForegroundWindow(target.Handle);await Task.Delay(180);
            if(shutdown || revision!=expected)return;
            if(!IsForeground(target))throw new InvalidOperationException("无法切到目标窗口，请先切回游戏，再用框选快捷键。");
            var selector=new RegionSelector(ScreenCapture.ClientBounds(target));
            activeSelector=selector;
            try { selector.ShowDialog(); }
            finally { if(ReferenceEquals(activeSelector,selector)) activeSelector=null; }
            if(shutdown || revision!=expected)return;
            if(selector.Region is {} selected){region=selected;positioned=savedPosition=false;Say("区域已选定；未截图或发送。切回游戏后可按翻译快捷键。");}else Say("已取消框选，原区域保留。");
        }
        catch(Exception) when(shutdown || expected!=revision){ }
        catch(Exception ex) when(ex is InvalidOperationException or ArgumentException){Say(ex.Message);}
        catch{Say("框选失败；请使用窗口化/无边框模式并重新选择。");}
        finally{if(expected==revision){busy=false;if(!shutdown)SetUi();}}
        if(expected==revision)RefreshRegion();
    }
    void RefreshRegion()=>RegionInfo.Text=region is {} r?$"区域：{r.Width:P0} × {r.Height:P0} · 随窗口大小定位":"尚未框选 · 首次请使用窗口化或无边框模式";
    void Save_Click(object sender,RoutedEventArgs e)
    {
        if(SelectedTarget is not {} t || region is not {} r){Say("先选择窗口并框选文字区域，再保存布局。");return;}
        try
        {
            EnsureOverlay();preferences?.Save(new(t.GameKey,r,(Profiles.SelectedItem as AiProfileInfo)?.Id??"",OcrLanguage.SelectedItem as string??"en-US",Glossary.Text,
                DisplayMode.SelectedIndex,FontScale.Value,GlassOpacity.Value,Original.IsChecked==true,(positioned||savedPosition)?overlay!.Left:-1,(positioned||savedPosition)?overlay!.Top:-1,Math.Clamp(overlay!.Width,280,1200),GameName.Text,shortcuts.Select(s=>new ScreenShortcut((int)s.Key,(int)s.Modifiers)).ToArray()));
            Say("本游戏区域、显示布局、术语及API配置选择已保存；没有保存密钥、截图或翻译历史。");
        }
        catch(ArgumentException ex){Say(ex.Message);}catch{Say("布局保存失败，原文件保留；请检查本机目录权限/配置版本。");}
    }
    bool Begin()
    {
        if(shutdown)return false;
        if(lifetime!=null)return true;
        try
        {
            var t=SelectedTarget??throw new ArgumentException("请先选择游戏窗口。");
            if(!IsAlive(t))throw new ArgumentException("游戏窗口已关闭，请刷新后重新选择。");
            if(region?.Valid!=true)throw new ArgumentException("请先框选文字区域。");
            var selected=Profiles.SelectedItem as AiProfileInfo??throw new ArgumentException("请选择翻译API配置；可在AI助手页添加并保存。");
            var c=(ResolveConnection!=null?ResolveConnection(selected.Id):settings?.Load(selected.Id))??throw new ArgumentException("该API配置已不存在，请刷新配置。");c.Validate();
            language=OcrLanguage.SelectedItem as string??throw new ArgumentException("请选择已安装的OCR原文语言；缺少时在Windows设置安装相应OCR功能。");
            game=GameName.Text;terms=Glossary.Text;ScreenTranslation.Draft("ready",game,terms);
            connection=c;profile=selected.Name;sessionTarget=t;gate=new();revision++;focusRevision=0;hadFocus=IsForeground(t);lifetime=new();hidden=false;shownSource="";focusTimer.Start();
            ModelReceipt.Text=$"配置：{profile} · 请求模型：{c.Model} · {ModelSelection.Description(c)}";UpdateUsage();return true;
        }
        catch(ArgumentException ex){Say(ex.Message);}catch{Say("该API配置无法读取或解密，请在AI助手中检查并保存；没有使用其它服务。");}
        return false;
    }
    async void Translate_Click(object sender,RoutedEventArgs e)=>await DelayedOnce();
    internal async Task DelayedOnce()
    {
        if(busy || automatic || !Begin())return;
        var token=lifetime!.Token;int expected=revision;busy=true;SetUi();
        try{for(int i=3;i>0;i--){Say($"{i}秒后识别并发送，请切回选定游戏；可停止取消。");await Task.Delay(1000,token);}token.ThrowIfCancellationRequested();}
        catch(OperationCanceledException){return;}
        finally{if(expected==revision){busy=false;SetUi();}}
        if(revision==expected)await ReadAndTranslate(true);
    }
    async void Auto_Click(object sender,RoutedEventArgs e)
    {
        if(busy || !Begin())return;automatic=true;SetUi();scanTimer.Start();Say("自动翻译已开启：请切回游戏；每2秒识别，文字稳定后发送，最多12次请求/分钟。");await ReadAndTranslate(false);
    }
    void Stop_Click(object sender,RoutedEventArgs e){Stop();Say("已停止截图与翻译，浮层已隐藏；服务端已接受的请求可能计费。");}
    public void Stop()
    {
        revision++; automatic=false; busy=false; scanTimer.Stop(); focusTimer.Stop();
        var pending=requestCancel; requestCancel=null;
        var active=lifetime; lifetime=null; connection=null; sessionTarget=null;
        pending?.Cancel(); active?.Cancel(); active?.Dispose();
        try{activeSelector?.Close();}catch{}
        overlay?.Hide();shownSource="";SetUi();
    }
    public void Shutdown(){if(shutdown)return;shutdown=true;CancelShortcutRecording(restoreHotkeys:false);Stop();UnregisterHotkeys();try{activeSelector?.Close();}catch{} activeSelector=null;overlay?.Close();overlay=null;}
    void SetUi()
    {
        if(!ready)return;
        SessionEditor.IsEnabled=!busy && !automatic;TranslateOnce.IsEnabled=AutoStart.IsEnabled=!busy && !automatic;
        StopButton.IsEnabled=lifetime!=null || busy;
    }
    void ObserveFocus()
    {
        if(sessionTarget is not {} target || lifetime==null)return;
        if(!IsAlive(target)){Stop();Say("目标游戏已关闭，已停止；重新选择后才会继续。");return;}
        bool current=IsForeground(target);
        if(!current && hadFocus){focusRevision++;requestCancel?.Cancel();gate.ResetObservation();shownSource="";}
        hadFocus=current;
        if(!current)overlay?.Hide();
        else if(!hidden && shownSource.Length>0 && overlay is {} o)
        {
            if(!o.IsVisible)o.Show();
            if(!savedPosition && region is {} r)
            {
                try { o.Place(target,r,DisplayMode.SelectedIndex); }
                catch(Exception ex) when(ex is InvalidOperationException or ArgumentException)
                {
                    o.Hide();
                    if(!IsAlive(target)){Stop();Say("目标游戏已关闭，已停止；重新选择后才会继续。");}
                }
            }
        }
    }
    async Task<string> Read(CancellationToken token)
    {
        if(sessionTarget is not {} target || region is not {} r || !IsForeground(target))throw new InvalidOperationException("请切回选定游戏窗口；切走期间不截图。");
        bool restore=overlay?.IsVisible==true;overlay?.Hide();
        BitmapSource frame;
        try{if(!offline)ScreenCapture.DwmFlush();frame=Capture(target,r);}
        finally{if(restore && !hidden && IsForeground(target))overlay?.Show();}
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(8));
        return await Recognize(frame,language,timeout.Token);
    }
    internal async Task ReadAndTranslate(bool manual)
    {
        if(shutdown || busy || lifetime==null || sessionTarget is not {} target || connection is not {} c)return;
        if(!IsForeground(target))
        {
            overlay?.Hide();
            if(automatic) Say("自动翻译等待游戏回到前台；没有截图或发送。");
            else { Stop(); Say("请先切回选定游戏窗口，再点击单次翻译。"); }
            return;
        }
        busy=true;SetUi();int expected=revision,focus=focusRevision;using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);requestCancel=cancel;
        try
        {
            string source=await Read(cancel.Token);cancel.Token.ThrowIfCancellationRequested();if(expected!=revision)return;
            if(!IsForeground(target))return;SourceText.Text=source;
            string key=gate.Observe(source,DateTimeOffset.UtcNow,manual);
            if(ScreenTranslation.Normalize(source)!=shownSource){overlay?.Hide();shownSource="";}
            if(key.Length==0){Say(source.Length==0?"区域内未识别到文字；请检查语言或重新框选。":"已本地识别，等待文字稳定；未发送重复内容。");return;}
            var draft=ScreenTranslation.Draft(source,game,terms);SendPreview.Text=draft.Preview;
            AiAnswer answer;bool cached=gate.TryCache(key,out answer!);
            if(!cached)
            {
                if(!gate.AllowRequest(DateTimeOffset.UtcNow)){Say("已达到每分钟12次请求上限；等待预算恢复，或停止自动翻译。");return;}
                UpdateUsage();Say("正在翻译识别文字，可停止取消（最长60秒）；截图未发送。");
                answer=await Request(c,draft,cancel.Token);cancel.Token.ThrowIfCancellationRequested();
                if(answer.Limited || string.IsNullOrWhiteSpace(answer.Text) || answer.Text.Length>6000)throw new AiFailure("TR-OUTPUT","译文为空、不完整或超过6000字符，未显示到游戏；请缩小区域。");
                if(expected!=revision || focus!=focusRevision || !IsForeground(target))return;
                if(automatic)
                {
                    string current=await Read(cancel.Token);
                    cancel.Token.ThrowIfCancellationRequested();
                    if(expected!=revision || focus!=focusRevision || !IsForeground(target))return;
                    if(ScreenTranslation.Normalize(current)!=key){SourceText.Text=current;gate.Observe(current,DateTimeOffset.UtcNow);Say("原文已变化，旧译文未显示；等待下一次稳定识别。");return;}
                }
                gate.Complete(key,answer);
            }
            if(expected!=revision || focus!=focusRevision || !IsForeground(target))return;
            string note=ScreenTranslation.SameNumbers(source,answer.Text)?"请核对术语":"数字或正负号可能不一致，请对照原文";
            ResultText.Text=answer.Text;ModelReceipt.Text=$"配置：{profile} · 请求模型：{c.Model} · 服务回报：{(answer.ReportedModel.Length>0?answer.ReportedModel:"未回报")} · 实际档位未独立确认";
            history.Insert(0,new(DateTimeOffset.Now,source,answer.Text,(cached?"缓存 · ":"")+note));while(history.Count>ScreenTranslation.HistoryLimit)history.RemoveAt(history.Count-1);
            EnsureOverlay();ApplyAppearance();overlay!.SetText(source,answer.Text,note);
            if(!hidden){overlay.Show();if(!positioned){overlay.Place(target,region!,DisplayMode.SelectedIndex,savedPosition);positioned=true;}}
            shownSource=key;Say((cached?"已复用本次缓存，没有发送请求。":"已收到AI机翻，截图未上传。")+" "+note);UpdateUsage();
        }
        catch(OperationCanceledException){if(expected==revision){if(!cancel.IsCancellationRequested){Stop();Say("本地识别超时，自动翻译已停止；请缩小区域后重新开始。");}else Say("本次识别/翻译已取消；不会采用晚到回复。");}}
        catch(Exception) when(expected!=revision || focus!=focusRevision || shutdown){ }
        catch(AiFailure ex){Stop();Say(ex.Code+"："+ex.Message+" 自动翻译已停止，未重试或切换服务。");}
        catch(ArgumentException ex){Stop();Say(ex.Message);}
        catch(InvalidOperationException ex){Stop();Say(ex.Message);}
        catch{Stop();Say("识别或翻译未完成，已停止；请检查OCR语言、窗口模式与API配置，未自动重试。");}
        finally
        {
            if(ReferenceEquals(requestCancel,cancel)){requestCancel=null;busy=false;SetUi();}
        }
    }
    void UpdateUsage()=>Usage.Text=$"请求 {gate.RequestCount} · 缓存 {gate.CacheHits} · 上限12次/分钟（非账单）";
    void EnsureOverlay(){if(overlay==null){overlay=new();overlay.UserPositionChanged+=()=>{positioned=savedPosition=true;};}}
    void Appearance_Changed(object sender,RoutedEventArgs e)
    {
        if(!ready)return;
        if(sender==DisplayMode)positioned=savedPosition=false;
        ApplyAppearance();
        if(overlay?.IsVisible==true && sessionTarget is {} t && region is {} r && !positioned)
        {
            try { overlay.Place(t,r,DisplayMode.SelectedIndex); positioned=true; }
            catch(Exception ex) when(ex is InvalidOperationException or ArgumentException) { overlay.Hide(); }
        }
    }
    void ApplyAppearance(){overlay?.SetLocked(Locked.IsChecked==true);overlay?.SetAppearance(FontScale.Value,GlassOpacity.Value,Original.IsChecked==true);}
    void Visibility_Click(object sender,RoutedEventArgs e)=>ToggleOverlay();
    void ToggleOverlay(){hidden=!hidden;if(hidden)overlay?.Hide();else if(shownSource.Length>0 && sessionTarget is {} t && IsForeground(t))overlay?.Show();}
    void ClearHistory_Click(object sender,RoutedEventArgs e){history.Clear();SourceText.Text=ResultText.Text="";Say("本次历史已清空；没有写入磁盘或上传日志。");}
    void History_Changed(object sender,SelectionChangedEventArgs e)
    {if(History.SelectedItem is TranslationHistory h){SourceText.Text=h.Source;ResultText.Text=h.Translation;}}
}
