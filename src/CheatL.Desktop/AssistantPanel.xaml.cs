using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Input;
using System.Diagnostics;
using CheatL.Assistant;
using CheatL.Core;

namespace CheatL.Desktop;

public sealed record AssistantContext(string Token,string Text,bool LocalOnly=false)
{
    public CandidateObservation? RecommendedObservation { get; init; }
    internal string? CandidateEvidenceStamp { get; init; }
    internal AssistantPriorContext? Prior { get; init; }
    internal AssistantAdvisoryContext? Advisory { get; init; }
}
public partial class AssistantPanel:UserControl
{
    AiSettingsStore? store;
    Func<AssistantContext?>? fieldContext,diagnosticContext;
    string targetToken="",referenceToken="";
    AssistantContext? candidateEvidence;
    CustomTablePack? parsedTtcPack;
    CancellationTokenSource? cancellation, discardedRequest;
    bool ready,loading,referenceLocalOnly,candidateReferenceExpired;
    internal Func<AssistantContext?>? CandidateContext { get; set; }
    internal Func<AssistantContext?>? TableContext { get; set; }
    internal Action<CustomTablePack>? ImportTtcPack { get; set; }
    public Func<AssistantContext?>? ProfileContext {get;set;}
    public Func<GameProfile>? CurrentProfile {get;set;}
    internal Func<AiConnection,AiDraft,Action<string>?,CancellationToken,Task<AiAnswer>> Request= (c,d,p,t)=>AssistantClient.SendAsync(c,d,p,t);
    internal Func<AiConnection,AiDraft,CancellationToken,Task<GuideAnswer>> GuideRequest=(c,d,t)=>GuideClient.SearchAsync(c,d,t);
    internal Action<Uri> OpenLink=uri=>Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});
    public AssistantPanel()
    {
        InitializeComponent();
        Question.PreviewKeyDown += SendKey;
        Context.PreviewKeyDown += SendKey;
        // Bubble after the focused editor and its popup have had first refusal.
        KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && Keyboard.Modifiers == ModifierKeys.None &&
                !e.IsRepeat && CancelFromKeyboard(e.OriginalSource)) e.Handled = true;
        };
        // Keep the original zh-CN / en-US shortcut order, then use the shell's native names.
        LanguageChoice.ItemsSource = UiLanguageService.Supported
            .OrderBy(l => l.Code switch { "zh-CN" => 0, "en-US" => 1, _ => 2 }).ToArray();
        LanguageChoice.SelectedIndex = 0;
        InitializeProviderPresetsAndWebCompanion();
        ready = true;
        System.ComponentModel.PropertyChangedEventManager.AddHandler(PanelLanguage.Current, OnPanelLanguage, nameof(PanelLanguage.Code));
        RefreshPreview();
    }
    void OnPanelLanguage(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        RefreshSmartOrderingForCurrentLocale();
        InvalidateReply();
        RefreshPreview();
    }

    // A reply, including a proposed tool call, belongs to its request context.
    void InvalidateReply()
    {
        if (cancellation != null)
        {
            discardedRequest = cancellation;
            cancellation.Cancel();
        }
        if (toolActionBusy || activePendingProposal != null || toolStepRows.Count != 0) ClearPendingToolState();
        if (ModelReceipt.Visibility == Visibility.Visible || replyIncomplete || Answer.Text.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase))
            ClearResponse();
    }

    public void Initialize(AiSettingsStore settings,Func<AssistantContext?> field,Func<AssistantContext?> diagnostics,bool load)
    {
        store=settings;fieldContext=field;diagnosticContext=diagnostics;
        if(load)
        {
            LoadProfiles();
            LoadWebCompanionPreference();
        }
        RefreshSelectionControls();
    }

    internal void PrefillFormatInquiry(string question, string redactedFingerprint)
    {
        InvalidateReply();
        Question.Text = question;
        Context.Text = redactedFingerprint;
        RefreshPreview();
        Question.Focus();
        Question.CaretIndex = Question.Text.Length;
    }
    public void ObserveTarget(string token)
    {
        if (targetToken == token) return;
        targetToken = token;
        bool discardResponse = referenceToken.Length > 0 && cancellation != null;
        if (discardResponse) discardedRequest = cancellation;
        Stop();
        ClearPendingToolState();
        ResetWebCompanionTask();
        sessionApprovedMutationKeys.Clear();
        RemoveProbe();
        SearchSources.ItemsSource = null;
        if (referenceToken.Length == 0)
        {
            if (Answer.Text.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase)) ClearResponse();
            return;
        }
        ClearResponse();
        ResetReference();
        AiStatus.Text = discardResponse
            ? "游戏/玩家上下文已变化，已取消旧请求。请重新带入参考。"
            : "游戏/玩家上下文已变化，旧参考已清除，请重新带入。";
        TargetNotice.Text = "上下文已失效";
    }
    public void Stop(){cancellation?.Cancel();modelsCancellation?.Cancel();}
    internal bool ObserveCandidateEvidence()
    {
        if (candidateReferenceExpired) return false;
        var stamp = candidateEvidence?.CandidateEvidenceStamp;
        var advisory = advisoryDraft == null ? null : candidateEvidence?.Advisory;
        if (stamp == null && advisory == null) return true;
        var current = CandidateContext?.Invoke();
        if (current != null && current.Token == referenceToken && current.CandidateEvidenceStamp == stamp
            && current.RecommendedObservation == candidateEvidence?.RecommendedObservation
            && (advisory == null || current.Advisory is { } latest && latest.Stamp == advisory.Stamp
                && latest.CoverageLimited == advisory.CoverageLimited))
            return true;

        candidateReferenceExpired = true;
        discardedRequest = cancellation;
        discardedRequest?.Cancel();
        ClearResponse();
        AiStatus.Text = "该候选的采样证据已变化，请重新带入后发送。";
        TargetNotice.Text = "候选参考已过期";
        RefreshPreview();
        return false;
    }
    string SelectedToolConfirmMode => ToolConfirmModeCombo?.SelectedIndex switch
    {
        1 => AiToolConfirmModes.SessionSameTarget,
        2 => AiToolConfirmModes.Auto,
        _ => AiToolConfirmModes.Ask
    };
    AiConnection Connection()=>new(Endpoint.Text,Model.Text,Key.Password,Streaming.IsChecked==true,WebSearch.IsChecked==true,Thinking.SelectedIndex switch{1=>"disabled",2=>"enabled",_=>"default"},Thinking.SelectedIndex==2?Effort.SelectedIndex switch{0=>"low",2=>"max",_=>"high"}:"default",ParameterProtocol.SelectedIndex switch{1=>"deepseek",2=>"generic",3=>"openai_effort",4=>"anthropic",5=>"gemini",6=>"azure",7=>"openrouter",_=>"auto"},SelectedToolConfirmMode);
    bool Translation=>TaskChoice.SelectedIndex==3;
    bool Guide=>TaskChoice.SelectedIndex==4;
    bool TtcTable=>TaskChoice.SelectedIndex==5;
    AiDraft Draft()
    {
        if (advisoryDraft != null) return advisoryDraft;
        if (Guide) return GuideClient.Draft(Question.Text, Context.Text, PanelLanguage.Current.Code);
        if (TtcTable) return AiDraft.CreateTtcTable(Question.Text, Context.Text);
        var draft = AiDraft.Create(Translation, Question.Text, Context.Text,
            Translation ? LanguageChoice.SelectedValue as string ?? "zh-CN" : PanelLanguage.Current.Code,
            candidateReview: referenceLocalOnly);
        if (!draft.StructuredCandidateReview || candidateEvidence is not { RecommendedObservation: { } observation })
            return draft;
        return draft with
        {
            RecommendedObservation = Context.Text == candidateEvidence.Text
                ? observation
                : CandidateObservation.RecordChange
        };
    }
    void SendKey(object sender, KeyEventArgs e)
    {
        if (!e.Handled && HandleSendKey(e.Key, Keyboard.Modifiers, e.IsRepeat)) e.Handled = true;
    }

    bool HandleSendKey(System.Windows.Input.Key key, ModifierKeys modifiers, bool repeat)
    {
        if (key != System.Windows.Input.Key.Enter || modifiers != ModifierKeys.Control) return false;
        if (!repeat && Send.IsEnabled && ready && !loading && cancellation == null && !toolActionBusy)
            Send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return true;
    }

    // Only the actual preview is considered. Pasting an omission marker must not manufacture a warning.
    bool Reduced(AiDraft draft)
    {
        if (draft.OmittedTurns > 0) return true;
        string original = Context.Text.Trim();
        if (original.Length == 0) return false;
        if (reducedToolNotes.Any(note => draft.User.Contains(note, StringComparison.Ordinal))) return true;
        return !draft.StructuredCandidateReview && !Guide && !TtcTable && advisoryDraft == null
            && !draft.User.Contains(original, StringComparison.Ordinal);
    }

    void RefreshPreview()
    {
        if(!ready)return;
        ContextReduction.Visibility = Visibility.Collapsed;
        reducedToolNotes.RemoveWhere(s => !Context.Text.Contains(s, StringComparison.Ordinal));
        if (candidateReferenceExpired)
        {
            Preview.Text = "候选参考已过期。重新带入可预览新请求。";
            return;
        }
        try
        {
            var draft = Draft();
            Preview.Text="[请求设置]\n配置："+ProfileName.Text+"\n"+ModelSelection.Description(Connection())+"\n\n"+draft.Preview;
            if (Reduced(draft)) ContextReduction.Visibility = Visibility.Visible;
        }
        catch(ArgumentException ex){Preview.Text=string.IsNullOrWhiteSpace(Question.Text) && !Translation && !TtcTable && !Guide ? PanelLanguage.Current["PlayerAi.Empty"] : ex.Message;}
    }
    void Input_Changed(object sender,TextChangedEventArgs e)
    {
        bool questionChanged = ReferenceEquals(sender, Question);
        if (ready && referenceLocalOnly && (questionChanged || ReferenceEquals(sender, Context))
            && ModelReceipt.Visibility == Visibility.Visible)
        {
            ClearResponse();
            string changed = questionChanged ? "候选问题" : "候选参考";
            AiStatus.Text = $"{changed}已修改，可核对预览后重新发送。";
            TargetNotice.Text = $"{changed}已变化";
        }
        RefreshPreview();
    }
    void Endpoint_Changed(object sender,TextChangedEventArgs e)
    {
        if(ready && !loading){Key.Password="";Remember.IsChecked=false;InvalidateModelSelection();AiStatus.Text=PanelLanguage.Current["PlayerAi.AddressChanged"];}
    }
    void Task_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!ready)return;
        if (ReferenceEquals(sender, LanguageChoice) || cancellation != null || activePendingProposal != null) InvalidateReply();
        if (advisoryDraft != null)
        {
            ResetReference();
            ClearResponse();
        }
        if (referenceLocalOnly && ModelReceipt.Visibility == Visibility.Visible
            && e.RemovedItems.Count > 0 && e.RemovedItems[0] is ComboBoxItem previous
            && (Translation != ReferenceEquals(previous, TaskChoice.Items[3])
                || Guide != ReferenceEquals(previous, TaskChoice.Items[4])
                || TtcTable != ReferenceEquals(previous, TaskChoice.Items[5])))
        {
            cancellation?.Cancel();
            ClearResponse();
            AiStatus.Text = "候选任务已变化，可核对预览后重新发送。";
            TargetNotice.Text = "候选任务已变化";
        }
        PlayerQuestions.Visibility = Translation || TtcTable ? Visibility.Collapsed : Visibility.Visible;
        LanguageChoice.Visibility=Translation?Visibility.Visible:Visibility.Collapsed;
        PanelLanguage.Bind(InputLabel, TextBlock.TextProperty, Translation ? "Assistant.SourceText" : Guide ? "Assistant.GuideQuestion" : TtcTable ? "Assistant.TableQuestion" : "Assistant.Question");
        PanelLanguage.Bind(OutputLabel, TextBlock.TextProperty, Translation ? "Assistant.Translated" : Guide ? "Assistant.GuideReply" : TtcTable ? "Assistant.TableReply" : "Assistant.Reply");
        GuidePanel.Visibility=Guide?Visibility.Visible:Visibility.Collapsed;PanelLanguage.Bind(Send, Button.ContentProperty, Guide ? "Assistant.SearchGuide" : "Assistant.Send");SearchSources.ItemsSource=null;
        RefreshTtcImportState(out _);
        RefreshPreview();
        if(Guide && Context.Text.Length==0 && ProfileContext!=null)Attach(ProfileContext());
        if(TtcTable && Context.Text.Length==0 && (TableContext ?? ProfileContext) != null)Attach((TableContext ?? ProfileContext)!());
    }
    L0PriorResult? Attach(AssistantContext? context)
    {
        if(context==null){AiStatus.Text="请先在推荐修改页选择字段，或产生诊断记录；也可直接填写文本。";return null;}
        if(context.Token!=targetToken){AiStatus.Text="目标已变化，请重新带入。";return null;}
        ClearAdvisoryDraft();
        var nextEvidence = context.LocalOnly ? context : null;
        if (candidateReferenceExpired || referenceToken != context.Token || referenceLocalOnly != context.LocalOnly || Context.Text != context.Text
            || candidateEvidence?.RecommendedObservation != nextEvidence?.RecommendedObservation)
        {
            ClearResponse();
            AiStatus.Text = "已带入新参考，请核对请求预览。";
        }
        referenceToken=context.Token;referenceLocalOnly=context.LocalOnly;
        candidateEvidence = nextEvidence;
        candidateReferenceExpired = false;
        if(Translation && string.IsNullOrWhiteSpace(Question.Text)){Question.Text=context.Text;Context.Text="";}
        else Context.Text=context.Text;
        RefreshPreview();
        TargetNotice.Text=context.LocalOnly?"已带入匿名候选，可预览后发送给本机模型":"已带入本次选定上下文，未发送";
        var prior = QueryStaticPrior(context);
        ShowStaticPrior(prior);
        return prior;
    }
    void Field_Click(object sender,RoutedEventArgs e)=>Attach(fieldContext?.Invoke());
    void Candidate_Click(object sender, RoutedEventArgs e)
    {
        var context = CandidateContext?.Invoke();
        if (context == null || context.Token != targetToken)
        {
            if (referenceLocalOnly)
            {
                ClearResponse();
                ResetReference();
                TargetNotice.Text = "候选参考已清除";
            }
            AiStatus.Text = context == null ? "请先在扫描候选页核对前后值或标记变化方向，再带入候选。"
                : "扫描会话已变化，请重新带入。";
            return;
        }
        bool needsCandidateQuestion = Translation || Guide || string.IsNullOrWhiteSpace(Question.Text);
        TaskChoice.SelectedIndex = 0;
        if (needsCandidateQuestion)
            Question.Text = "根据这次的变化证据，说出下一次该观察的前后值和对象。候选归属不明时请指出缺少的证据。";
        Attach(context);
    }
    void Diagnostics_Click(object sender,RoutedEventArgs e)=>Attach(diagnosticContext?.Invoke());
    void Profile_Click(object sender,RoutedEventArgs e)=>Attach(TtcTable ? (TableContext ?? ProfileContext)?.Invoke() : ProfileContext?.Invoke());
    void BrowserSearch_Click(object sender,RoutedEventArgs e)
    {
        try{var uri=GuideSearch.Build((string)((Button)sender).Tag,CurrentProfile?.Invoke()??new(),Question.Text);OpenLink(uri);AiStatus.Text="已在默认浏览器打开攻略搜索；工具未读取或验证浏览器结果。";}
        catch(ArgumentException ex){AiStatus.Text=ex.Message;}
        catch(Exception){AiStatus.Text="未能打开默认浏览器；请检查Windows默认浏览器设置。";}
    }
    void Source_Navigate(object sender,RequestNavigateEventArgs e)
    {
        e.Handled=true;
        if(!GuideSearch.SafeLink(e.Uri.AbsoluteUri)){AiStatus.Text="来源链接格式不支持。";return;}
        try{OpenLink(e.Uri);}catch(Exception){AiStatus.Text="来源链接未能在默认浏览器打开。";}
    }
    internal void SetLocalObservationDraft(string description, bool table)
    {
        discardedRequest = cancellation;
        cancellation?.Cancel();
        ResetReference();
        ClearResponse();
        Context.Text = description;
        TaskChoice.SelectedIndex = table ? 5 : 0;
        Context.Text = description;
        Question.Text = table ? "请起草 TTC 待核属性清单。列出每项需要人工观察的数值与反例，缺少证据的项保留待确认。"
            : "根据存档格式和可见结构词，列出下一次可用两份存档核对的观察，并说明哪些结论仍缺证。";
        AiStatus.Text = "草稿已在本机准备好。核对问题和参考后，可手动发送。";
        RefreshPreview();
    }

    void ClearContext_Click(object sender,RoutedEventArgs e)
    {
        if (referenceToken.Length > 0)
        {
            ClearResponse();
            AiStatus.Text = "参考已清除。";
        }
        ResetReference();
        PanelLanguage.Bind(TargetNotice, TextBlock.TextProperty, "Assistant.TargetNotice");
    }
    void ResetReference()
    {
        ClearAdvisoryDraft();
        ShowStaticPrior(null);
        referenceToken = "";
        referenceLocalOnly = false;
        candidateEvidence = null;
        candidateReferenceExpired = false;
        Context.Clear();
        RefreshPreview();
    }
    void ClearResponse()
    {
        ClearPendingToolState();
        webExtractedJson = null;
        replyIncomplete = false;
        Answer.Clear();
        SearchSources.ItemsSource = null;
        ModelReceipt.Text = "";
        ModelReceipt.Visibility = Visibility.Collapsed;
        if (!candidateReferenceExpired && TargetNotice != null)
        {
            if (Context.Text.Length > 0)
                TargetNotice.Text = referenceLocalOnly ? "已带入匿名候选，可预览后发送给本机模型" : "已带入本次选定上下文，未发送";
            else
                PanelLanguage.Bind(TargetNotice, TextBlock.TextProperty, "Assistant.TargetNotice");
        }
        RefreshTtcImportState(out _);
    }
    void PlayerQuestion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string prompt } || !ready || !Send.IsEnabled ||
            Question.IsReadOnly || Translation || TtcTable || cancellation!=null ||
            modelsCancellation!=null || toolActionBusy || activePendingProposal!=null) return;
        // A suggestion edits only the draft. Never change task, attach context or trigger Send.
        string draft=Question.Text;
        if (!draft.Split('\n').Any(line=>line.Trim()==prompt))
        {
            string next=string.IsNullOrEmpty(draft) ? prompt : draft+Environment.NewLine+prompt;
            if (next.Length>Question.MaxLength)
            {
                AiStatus.Text=PanelLanguage.Current["PlayerAi.Limit"];
                return;
            }
            Question.Text=next;
        }
        Question.Focus();
        Question.CaretIndex=Question.Text.Length;
    }

    internal static string PlayerError(AiFailure failure)
    {
        string code=failure.Code;
        string key=code switch
        {
            "AI-HTTP-401" or "AI-HTTP-403" => "PlayerAi.Key",
            "AI-HTTP-429" => "PlayerAi.Later",
            "AI-HTTP-404" => "PlayerAi.Setup",
            "AI-NETWORK" or "AI-TIMEOUT" => "PlayerAi.Connect",
            "AI-SIZE" or "AI-OUTPUT-LIMIT" or "AI-HTTP-413" => "PlayerAi.Limit",
            "AI-STREAM-INCOMPLETE" or "AI-PROTOCOL" => "PlayerAi.Partial",
            "AI-DISAMBIGUATION-EVIDENCE" => "PlayerAi.Evidence",
            _ => "PlayerAi.Failed"
        };
        // Keep short, trusted support codes for the existing receipt. Never display raw service text.
        return PanelLanguage.Current[key] + (code is "AI-HTTP-429" or "AI-DISAMBIGUATION-EVIDENCE" ? " · "+code : "");
    }

    string SetupError(ArgumentException error)
    {
        var message=error.Message;
        if (message.Contains("本机模型",StringComparison.Ordinal) || message.Contains("候选复核",StringComparison.Ordinal))
            return PanelLanguage.Current["PlayerAi.Local"];
        if (message.Contains("密钥",StringComparison.Ordinal)) return PanelLanguage.Current["PlayerAi.Key"];
        if (message.Contains("地址",StringComparison.Ordinal)) return PanelLanguage.Current["PlayerAi.Url"];
        if (message.Contains("上限",StringComparison.Ordinal) || message.Contains("预算",StringComparison.Ordinal) ||
            message.Contains("12000",StringComparison.Ordinal)) return PanelLanguage.Current["PlayerAi.Limit"];
        if (string.IsNullOrWhiteSpace(Question.Text) && message.Contains("填写",StringComparison.Ordinal) &&
            (message.Contains("问题",StringComparison.Ordinal) || message.Contains("原文",StringComparison.Ordinal)))
            return PanelLanguage.Current["PlayerAi.Empty"];
        return PanelLanguage.Current["PlayerAi.Setup"];
    }

    void Template_Click(object sender,RoutedEventArgs e)
    {
        if(Translation){AiStatus.Text="翻译可粘贴说明文本，或带入选中字段后复制需要的原文到左侧。";return;}
        if(Guide){Question.Text="请搜索当前游戏中这个角色/关卡的构筑与通关方法，说明适用版本、关键道具和出处。";Attach(ProfileContext?.Invoke());return;}
        if(TtcTable){Question.Text="请按 cheatl.ttc_table/1 说明书生成修改表（目标：生命、体力/法力、货币）。参考数据已带入真实字段时请优先从中挑选；未连机或无具名字段时请生成待扫描核对草案，严禁编造内存地址。";if(Context.Text.Length==0)Attach((TableContext ?? ProfileContext)?.Invoke());return;}
        Question.Text=TaskChoice.SelectedIndex switch{1=>"请依据参考诊断区分已确认原因、推测和缺少的证据，并给出下一步最小验证。",2=>"请解释来源值、当前面板值、倍率、关联贡献和上限的区别，哪些还没有证据？",_=>"请解释这个字段可能代表什么、存储类型和修改时需要核对的事项；未知含义请明确说未知。"};
    }
    void Save_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            if(store==null)throw new ArgumentException("设置存储尚未初始化。");
            activeProfileId=store.SaveProfile(activeProfileId,ProfileName.Text,Connection(),Remember.IsChecked==true);
            ProfileName.SetValue(TextBox.TextProperty, ProfileName.Text);
            RefreshProfiles(activeProfileId);
            PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, Remember.IsChecked == true ? "Assistant.KeySaved" : "Assistant.SavedWithoutKey");
        }
        catch(ArgumentException ex){AiStatus.Text=ex.Message;}
        catch(Exception){PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.SaveFailed");}
    }
    void Forget_Click(object sender,RoutedEventArgs e)
    {
        DeleteCurrentProfile();
    }
    async void Send_Click(object sender, RoutedEventArgs e)
    {
        try { await SendCurrent(); }
        catch (Exception) { AiStatus.Text = "AI请求未完成；未采用结果，也未执行游戏修改。"; }
    }
    internal async Task SendCurrent()
    {
        if(cancellation!=null || modelsCancellation!=null || toolActionBusy || !ObserveCandidateEvidence())return;
        RefreshPreview();
        var connection=Connection();AiDraft draft;
        try
        {
            var endpoint=connection.Validate();
            if((referenceLocalOnly || advisoryDraft != null) && (!endpoint.IsLoopback || connection.WebSearch || Guide))
                throw new ArgumentException("扫描候选评估请使用本机模型，关闭联网搜索。");
            draft=Draft();
            ValidateSelectedEffort(connection);
            if(Guide && !connection.WebSearch){AiStatus.Text=PanelLanguage.Current["PlayerAi.Web"];return;}
        }catch(ArgumentException ex){AiStatus.Text=SetupError(ex);return;}
        if(referenceToken.Length>0 && referenceToken!=targetToken){AiStatus.Text="参考属于旧目标，请重新带入。";return;}
        ClearPendingToolState();
        replyIncomplete = true;
        var cancel=new CancellationTokenSource();cancellation=cancel;SetBusy(true);Answer.Text="";SearchSources.ItemsSource=null;TargetNotice.Text="本次请求采用当前预览";AiStatus.Text="正在请求你选择的服务，可取消（最长180秒）…";
        string profileName=ProfileName.Text;ShowReceipt(profileName,connection,"");
        try
        {
            if(Guide)
            {
                var guide=await GuideRequest(connection,draft,cancel.Token);cancel.Token.ThrowIfCancellationRequested();
                string combined=guide.Text+"\n\n来源：\n"+string.Join("\n",guide.Sources.Select((s,i)=>$"[{i+1}] {s.Title}\n{s.Url}"));
                bool limited=guide.Limited || combined.Length>AssistantClient.OutputLimit;
                Answer.Text=combined[..Math.Min(combined.Length,AssistantClient.OutputLimit)];SearchSources.ItemsSource=guide.Sources;
                ShowReceipt(profileName,connection,guide.ReportedModel);
                TargetNotice.Text="已收到联网调用与来源";AiStatus.Text=limited?"攻略达到显示上限；完整来源链接见下方列表，请核对适用版本。":"服务已返回联网完成记录及引用；来源内容与游戏效果仍需核对。";return;
            }
            CancellationToken token = cancel.Token;
            var answer=await Request(connection,draft,text=>{if(token.IsCancellationRequested || Dispatcher.HasShutdownStarted) return; if(Dispatcher.CheckAccess()){if(ReferenceEquals(cancellation, cancel))Answer.Text=text;} else _ = Dispatcher.BeginInvoke(()=>{if(!token.IsCancellationRequested && ReferenceEquals(cancellation, cancel))Answer.Text=text;});},token);
            token.ThrowIfCancellationRequested();
            if (!ObserveCandidateEvidence()) return;
            replyIncomplete = answer.Limited;
            Answer.Text=answer.Text;TargetNotice.Text="本次请求已收到回复";
            RefreshTtcImportState(out string? ttcError);
            AiStatus.Text=advisoryDraft != null
                ? "已核对引文 · 本次建议只供人工复核。"
                : TtcTable
                    ? (parsedTtcPack != null
                        ? $"已生成包含 {parsedTtcPack.Entries.Count} 项的文件版修改器草案；可点击「预览并导入文件版修改器」核对导入。"
                        : $"回复尚不能直接导入文件版修改器（{ttcError}）；请确认格式或继续对话调整。")
                    : answer.Limited?"回复达到长度/输出预算上限，可能不完整；可降低思考档位或缩短问题。":"已收到回复 · 尚未执行游戏修改，结论与译文仍需核对。";
            ShowReceipt(profileName,connection,answer.ReportedModel);
        }
        catch (Exception) when (ReferenceEquals(discardedRequest, cancel)) { }
        catch(OperationCanceledException){Answer.Text="";AiStatus.Text=PanelLanguage.Current["Assistant.RequestCancelled"];}
        catch(AiFailure ex){if(Answer.Text.Length>0)Answer.Text=PanelLanguage.Current["PlayerAi.Partial"]+"\n"+Answer.Text;AiStatus.Text=PlayerError(ex);}
        catch(Exception){AiStatus.Text=PanelLanguage.Current["PlayerAi.Failed"];}
        finally{cancellation=null;discardedRequest=null;cancel.Dispose();SetBusy(false);}
    }
    void SetBusy(bool value)
    {
        Send.IsEnabled=ConnectionEditor.IsEnabled=TaskChoice.IsEnabled=LanguageChoice.IsEnabled=FieldButton.IsEnabled=CandidateButton.IsEnabled=DiagnosticsButton.IsEnabled=ProfileButton.IsEnabled=TemplateButton.IsEnabled=ClearContext.IsEnabled=GuidePanel.IsEnabled=!value;
        AdvisoryButton.IsEnabled = LocalAdvisoryPreset.IsEnabled = !value;
        if (WebCompanionBar != null) WebCompanionBar.IsEnabled = !value;
        Question.IsReadOnly = Context.IsReadOnly = value || advisoryDraft != null;
        ProfileName.IsReadOnly=value;Cancel.IsEnabled=value;
        RefreshTtcImportState(out _);
    }
    void RefreshTtcImportState(out string? parseError)
    {
        parseError = null;
        if (!ready) return;
        string? candidateReply = !string.IsNullOrWhiteSpace(webExtractedJson) ? webExtractedJson : Answer.Text;
        bool hasPackCandidate = !replyIncomplete && !string.IsNullOrWhiteSpace(candidateReply)
            && (TtcTable || !string.IsNullOrWhiteSpace(webExtractedJson));
        if (hasPackCandidate && CustomTableAiImport.TryParseReply(candidateReply, out var pack, out string error))
        {
            parsedTtcPack = pack;
            ImportTtcButton.Visibility = Visibility.Visible;
            ImportTtcButton.IsEnabled = ImportTtcPack != null && cancellation == null;
            return;
        }
        if (hasPackCandidate)
            CustomTableAiImport.TryParseReply(candidateReply, out _, out parseError);
        ImportTtcButton.Visibility = TtcTable ? Visibility.Visible : Visibility.Collapsed;
        parsedTtcPack = null;
        ImportTtcButton.IsEnabled = false;
    }
    void ImportTtc_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation != null || replyIncomplete || ImportTtcPack == null) return;
        if (parsedTtcPack == null && !CustomTableAiImport.TryParseReply(Answer.Text, out parsedTtcPack, out string error))
        {
            AiStatus.Text = $"无法导入文件版修改器：{error}";
            return;
        }
        try
        {
            ImportTtcPack(parsedTtcPack!);
            AiStatus.Text = "已打开文件版修改器导入预览；请核对条目后再点「导入」并连机实测。";
        }
        catch (Exception ex) when (ex is System.IO.InvalidDataException or InvalidOperationException)
        {
            AiStatus.Text = ex.Message;
        }
    }
    internal bool CancelFromKeyboard(object? source)
    {
        if (source is ComboBox or ComboBoxItem || TaskChoice.IsDropDownOpen || LanguageChoice.IsDropDownOpen
            || Profiles.IsDropDownOpen || Model.IsDropDownOpen
            || (ProviderPresetCombo?.IsDropDownOpen ?? false) || (WebAiSiteCombo?.IsDropDownOpen ?? false)
            || cancellation == null && modelsCancellation == null)
            return false;
        Cancel_Click(this, new RoutedEventArgs());
        return true;
    }

    void Cancel_Click(object sender,RoutedEventArgs e)
    {
        Stop();
        AiStatus.Text = PanelLanguage.Current["Assistant.RequestCancelling"];
    }
    void Copy_Click(object sender,RoutedEventArgs e){try{Clipboard.SetText(Answer.Text);AiStatus.Text="已复制当前结果。";}catch(Exception){AiStatus.Text="剪贴板暂不可用，请选中文本复制。";}}
    void ClearAnswer_Click(object sender, RoutedEventArgs e)
    {
        discardedRequest = cancellation;
        discardedRequest?.Cancel();
        ClearResponse();
        if (!candidateReferenceExpired) TargetNotice.Text = "结果已清空";
        AiStatus.Text = "已清空结果。问题和参考已保留。";
    }
}
