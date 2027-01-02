using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CheatL.Assistant;

namespace CheatL.Desktop;
public partial class AssistantPanel
{
    string? activeProfileId;
    bool refreshingProfiles;
    int selectionRevision;
    CancellationTokenSource? modelsCancellation;
    internal AiConnection? ConnectionForTranslation(string id)
    {
        var saved=store?.Load(id);if(saved==null)return null;
        // A non-persisted key can be reused only from the same active profile and exact destination.
        string key=activeProfileId==id && Endpoint.Text.Trim()==saved.Endpoint && Key.Password.Length>0?Key.Password:saved.KeyForUi();
        return new(saved.Endpoint,saved.Model,key,saved.Streaming,saved.WebSearch,saved.Thinking,saved.Effort,saved.ParameterProtocol,saved.ToolConfirmMode);
    }
    IReadOnlyList<AiModel> knownModels=[];
    static readonly Func<AiConnection,CancellationToken,Task<IReadOnlyList<AiModel>>> DefaultModelRequest=(c,t)=>ModelSelection.ListAsync(c,t);
    internal Func<AiConnection,CancellationToken,Task<IReadOnlyList<AiModel>>> ModelRequest=DefaultModelRequest;
    internal Func<AiConnection,CancellationToken,Task<AiModelCatalog>>? CatalogRequest { get; set; }
    internal Func<AiConnection,CancellationToken,Task<AiConnectionProbeResult>>? ConnectionProbeRequest { get; set; }
    void RefreshProfiles(string? selected)
    {
        if(store==null)return;
        refreshingProfiles=true;
        try
        {
            var profiles=store.Profiles();Profiles.ItemsSource=profiles;Profiles.SelectedItem=profiles.FirstOrDefault(p=>p.Id==selected);
            PanelLanguage.Bind(ConnectionExpander, Expander.HeaderProperty, "Assistant.ConnectionName",
                (object?)profiles.FirstOrDefault(p => p.Id == selected)?.Name ?? new PanelLanguage.Fragment("Assistant.Unsaved"));
        }
        finally{refreshingProfiles=false;}
    }
    void LoadProfiles()
    {
        try
        {
            activeProfileId=store?.ActiveId;if(string.IsNullOrEmpty(activeProfileId))activeProfileId=null;RefreshProfiles(activeProfileId);
            if(store?.Load(activeProfileId) is {} saved)
            {
                ApplyConnection(saved,((AiProfileInfo?)Profiles.SelectedItem)?.Name ?? PanelLanguage.Current["Assistant.DefaultProfile"]);
                PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.Loaded");ConnectionExpander.IsExpanded=false;
            }
        }
        catch(Exception){ClearConnection();PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.LoadFailed");}
    }
    void ApplyConnection(AiConnection saved,string name)
    {
        loading=true;
        try
        {
            selectionRevision++;discardedRequest=cancellation;Stop();knownModels=[];Model.ItemsSource=null;
            Endpoint.Text=saved.Endpoint;Model.Text=saved.Model;ProfileName.Text=name;Key.Password=saved.KeyForUi();Remember.IsChecked=Key.Password.Length>0;
            Streaming.IsChecked=saved.Streaming;WebSearch.IsChecked=saved.WebSearch;
            ParameterProtocol.SelectedIndex=saved.ParameterProtocol switch{"deepseek"=>1,"generic"=>2,"openai_effort"=>3,"anthropic"=>4,"gemini"=>5,"azure"=>6,"openrouter"=>7,_=>0};
            Thinking.SelectedIndex=saved.Thinking switch{"disabled"=>1,"enabled"=>2,_=>0};Effort.SelectedIndex=saved.Effort switch{"low"=>0,"max"=>2,_=>1};
            if (ToolConfirmModeCombo != null)
                ToolConfirmModeCombo.SelectedIndex = saved.ToolConfirmMode switch { AiToolConfirmModes.SessionSameTarget => 1, AiToolConfirmModes.Auto => 2, _ => 0 };
            sessionApprovedMutationKeys.Clear();
            ClearResponse();
        }
        finally{loading=false;}
        RefreshSelectionControls();UpdateAutoConfirmBanner();RefreshPreview();
    }
    void ProfileName_Changed(object sender, TextChangedEventArgs e)
    {
        // Detach a translated suggestion on its first edit; saved and user-entered names are data.
        var box = (TextBox)sender;
        if (BindingOperations.GetBinding(box, TextBox.TextProperty) is UiTextExtension suggestion &&
            box.Text != PanelLanguage.Current[suggestion.Key])
            box.SetValue(TextBox.TextProperty, box.Text);
    }

    void ApplySuggestedConnection(AiConnection connection, string nameKey)
    {
        ApplyConnection(connection, PanelLanguage.Current[nameKey]);
        PanelLanguage.Bind(ProfileName, TextBox.TextProperty, nameKey);
    }

    void ClearConnection()
    {
        activeProfileId=null;ApplySuggestedConnection(new("","",""), "Assistant.NewName");
        try{RefreshProfiles(null);}
        catch(Exception)
        {
            refreshingProfiles=true;try{Profiles.ItemsSource=Array.Empty<AiProfileInfo>();Profiles.SelectedItem=null;PanelLanguage.Bind(ConnectionExpander, Expander.HeaderProperty, "Assistant.ConnectionName", new PanelLanguage.Fragment("Assistant.Unreadable"));}finally{refreshingProfiles=false;}
        }
    }
    void Profiles_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || loading || refreshingProfiles || store==null || Profiles.SelectedItem is not AiProfileInfo selected)return;
        Stop();
        try
        {
            var config=store.Load(selected.Id)??throw new InvalidOperationException();store.Select(selected.Id);activeProfileId=selected.Id;
            ApplyConnection(config,selected.Name);PanelLanguage.Bind(ConnectionExpander, Expander.HeaderProperty, "Assistant.ConnectionName", selected.Name);PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.Switched");
        }
        catch(Exception){ClearConnection();PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.SelectedFailed");}
    }
    void NewProfile_Click(object sender,RoutedEventArgs e)
    {
        Stop();ClearConnection();PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.NewInfo");
    }
    void DeleteCurrentProfile()
    {
        Stop();
        try
        {
            if(activeProfileId!=null && store!=null)store.Delete(activeProfileId);
            ClearConnection();PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.Deleted");
        }
        catch(Exception){PanelLanguage.Bind(AiStatus, TextBlock.TextProperty, "Assistant.DeleteFailed");}
    }
    void InvalidateModelSelection()
    {
        selectionRevision++;discardedRequest=cancellation;Stop();knownModels=[];string value=Model.Text;
        loading=true;
        try{Model.ItemsSource=null;Model.Text=value;ParameterProtocol.SelectedIndex=0;Thinking.SelectedIndex=0;Effort.SelectedIndex=1;}
        finally{loading=false;}
        ClearResponse();RefreshSelectionControls();RefreshPreview();
    }
    void SelectionSettings_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || loading)return;
        if(!ModelSelection.SupportsReasoningEffort(Connection()))
        {
            loading=true;Thinking.SelectedIndex=0;Effort.SelectedIndex=1;loading=false;
        }
        RefreshSelectionControls();RefreshPreview();
    }
    void ModelInput_Changed(object sender,TextChangedEventArgs e)=>RefreshModelAfterEdit();
    void Model_Changed(object sender,SelectionChangedEventArgs e)=>RefreshModelAfterEdit();

    void RefreshModelAfterEdit()
    {
        if(!ready || loading)return;
        InvalidateReply();
        // ComboBox raises SelectionChanged before committing the selected ID to Text.
        Dispatcher.BeginInvoke(new Action(()=>
        {
            if(!ready || loading)return;
            RefreshSelectionControls();
            RefreshPreview();
        }));
    }
    void Streaming_Changed(object sender, RoutedEventArgs e)
    {
        if (!ready || loading) return;
        UpdateRequestPathPreview();
    }
    void UpdateRequestPathPreview()
    {
        if (!ready || RequestPathPreview == null) return;
        string url = VendorProtocolAdapters.BuildRequestUrlPreview(Connection());
        if (url.Length == 0)
        {
            RequestPathPreview.Text = "";
            RequestPathPreview.Visibility = Visibility.Collapsed;
            return;
        }
        RequestPathPreview.Text = "→ " + url;
        RequestPathPreview.ToolTip = url;
        RequestPathPreview.Visibility = Visibility.Visible;
    }
    void RefreshSelectionControls()
    {
        if(!ready)return;
        var conn = Connection();
        UpdateRequestPathPreview();
        bool supportsEffort=ModelSelection.SupportsReasoningEffort(conn);
        Thinking.IsEnabled=supportsEffort;Effort.IsEnabled=supportsEffort && Thinking.SelectedIndex==2;
        var declared=knownModels.FirstOrDefault(m=>m.Id==Model.Text);
        var unspecified = new PanelLanguage.Fragment("Assistant.Undeclared");
        string extraCaps = declared == null ? "" :
            (declared.SupportsStructuredOutputs ? " · 支持结构化JSON" : "") +
            (declared.MandatoryReasoning ? " · 强制思考" : "");
        var info = declared == null
            ? new PanelLanguage.Fragment(knownModels.Count > 0 ? "Assistant.CatalogMissing" : "Assistant.CatalogNotFetched")
            : new PanelLanguage.Fragment("Assistant.CatalogDeclared", declared.Name + extraCaps,
                declared.Efforts.Count > 0 ? string.Join(" / ", declared.Efforts) : unspecified,
                declared.DefaultEffort.Length > 0 ? declared.DefaultEffort : unspecified);
        PanelLanguage.Bind(ModelInfo, TextBlock.TextProperty, supportsEffort ? "Assistant.ModelDeepSeek" : "Assistant.ModelGeneric", info);
    }
    void ValidateSelectedEffort(AiConnection c)
    {
        var declared=knownModels.FirstOrDefault(m=>m.Id==c.Model);
        if(c.Thinking=="disabled" && declared?.MandatoryReasoning==true)
            throw new ArgumentException("服务目录声明该模型强制开启思考，无法关闭；请改为「服务默认」或「开启」。");
        if(c.Thinking=="enabled" && declared?.Efforts.Count>0 && !declared.Efforts.Contains(c.Effort))throw new ArgumentException("服务目录未声明所选档位受支持；请选择其声明的档位。");
    }
    async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        try { await TestCurrentConnectionAsync(); }
        catch (Exception) { AiStatus.Text = PanelLanguage.Current["PlayerAi.Setup"]; }
    }
    internal async Task TestCurrentConnectionAsync()
    {
        if(cancellation!=null || modelsCancellation!=null || toolActionBusy)return;
        var connection=Connection();
        int revision=selectionRevision;
        var cancel=new CancellationTokenSource();modelsCancellation=cancel;SetBusy(true);
        AiStatus.Text="正在测试当前 AI 接口连通性与协议握手（不消耗对话额度，可取消）…";
        try
        {
            var probe = ConnectionProbeRequest != null
                ? await ConnectionProbeRequest(connection, cancel.Token)
                : await VendorProtocolAdapters.TestConnectionAsync(connection, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if(revision!=selectionRevision)return;
            AiStatus.Text = probe.Summary;
        }
        catch(OperationCanceledException){if(revision==selectionRevision)AiStatus.Text="连通性测试已取消。";}
        catch(Exception){if(revision==selectionRevision)AiStatus.Text=PanelLanguage.Current["PlayerAi.Connect"];}
        finally{modelsCancellation=null;cancel.Dispose();SetBusy(false);}
    }
    async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        try { await FetchModelList(); }
        catch (Exception) { AiStatus.Text = PanelLanguage.Current["PlayerAi.Setup"]; }
    }
    internal async Task FetchModelList()
    {
        if(cancellation!=null || modelsCancellation!=null)return;
        var connection=Connection();try{connection.Validate(requireModel:false);}catch(ArgumentException ex){AiStatus.Text=SetupError(ex);return;}
        int revision=selectionRevision;var cancel=new CancellationTokenSource();modelsCancellation=cancel;SetBusy(true);AiStatus.Text="正在获取此API的模型目录（最多15秒）；不发送问题，可取消…";
        try
        {
            AiModelCatalog catalog;
            if(CatalogRequest!=null)
                catalog=await CatalogRequest(connection,cancel.Token);
            else if(ReferenceEquals(ModelRequest,DefaultModelRequest))
                catalog=await ModelSelection.ListCatalogAsync(connection,cancel.Token);
            else
            {
                var list=await ModelRequest(connection,cancel.Token);
                catalog=new(list,list.Count,false);
            }
            cancel.Token.ThrowIfCancellationRequested();if(revision!=selectionRevision)return;
            string value=Model.Text;
            var models=ModelSelection.SortSmart(catalog.Models, value);
            knownModels=models;loading=true;try{Model.ItemsSource=models.Select(m=>m.Id).ToArray();Model.Text=value;}finally{loading=false;}
            RefreshSelectionControls();
            AiStatus.Text=catalog.Truncated
                ? $"已智能排序并载入前{models.Count}个模型声明（服务共返回{catalog.TotalDeclared}项）；未列出的模型仍可直接手填。目录名称不证明底层权重版本。"
                : $"已智能排序并获取{models.Count}个模型声明（主力对话模型优先置顶）；请在下拉框选择，原模型未自动替换。";
        }
        catch(OperationCanceledException){if(revision==selectionRevision)AiStatus.Text="模型目录读取已取消/配置已变化，晚到列表不采用。";}
        catch(AiFailure ex){if(revision==selectionRevision)AiStatus.Text=PlayerError(ex);}
        catch(Exception){if(revision==selectionRevision)AiStatus.Text=PanelLanguage.Current["PlayerAi.Setup"];}
        finally{modelsCancellation=null;cancel.Dispose();SetBusy(false);}
    }
    void ShowReceipt(string profile,AiConnection c,string reported)
    {
        string model=string.IsNullOrWhiteSpace(reported)?"未收到可用回报":reported;
        ModelReceipt.Text=$"配置：{profile}　{ModelSelection.Description(c)}\n服务回报模型：{model}；实际推理档位未确认，底层模型版本未独立验证。";
        ModelReceipt.Visibility=Visibility.Visible;
    }
}
