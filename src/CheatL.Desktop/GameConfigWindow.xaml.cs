using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CheatL.Core;

namespace CheatL.Desktop;

public partial class GameConfigWindow : Window
{
    readonly GameConfigSession? session;
    readonly Func<bool> isCurrentTarget;
    readonly Func<string,bool> confirmRestore;
    readonly CancellationTokenSource lifetime=new();
    GameConfigDocument? document;
    GameConfigChange? preview;
    GameConfigReceipt? receipt;
    bool busy,changing,writing,closed;
    int generation;
    public GameConfigWindow(string? executable,GameConfigDiscovery? discovered=null,Func<bool>? isCurrentTarget=null,Func<string,bool>? confirmRestore=null)
    {
        this.isCurrentTarget=isCurrentTarget??(()=>true);
        this.confirmRestore=confirmRestore??(message=>MessageBox.Show(this,message,PanelLanguage.Current["ConfigUi.Restore"],MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes);
        InitializeComponent();WindowViewport.Attach(this);
        string directoryStatus = PanelLanguage.Current["ConfigUi.Reopen"];
        if (executable != null)
        {
            try { session = new(executable); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                directoryStatus = PanelLanguage.Current["ConfigUi.Unavailable"] + error.Message;
            }
        }
        DirectoryLabel.Text = session is null ? directoryStatus : PanelLanguage.Current["ConfigUi.Root"] + session.Root;
        if(session?.PackagedConfigDirectory is { } config)DirectoryLabel.Text+=PanelLanguage.Current["ConfigUi.Folder"]+config;
        if (session == null)
        {
            ConfigTabs.SelectedItem = PresetTab;
            Busy(false);
            Status.Text = PanelLanguage.Current["ConfigUi.Json"];
        }
        Loaded+=async(_,_)=>
        {
            if (session == null) return;
            if(discovered==null)await Scan();
            else{Files.ItemsSource=discovered.Files;Status.Text=discovered.Status+PanelLanguage.Current["ConfigUi.Refresh"];}
        };
        Closing+=OnClosing;
        Closed+=(_,_)=>{closed=true;lifetime.Cancel();lifetime.Dispose();};
    }

    internal void ShowPresets() => ConfigTabs.SelectedItem = PresetTab;

    void OnClosing(object? sender,CancelEventArgs e)
    {
        if(writing){e.Cancel=true;Status.Text=PanelLanguage.Current["ConfigUi.Finishing"];}
    }
    void Busy(bool value)
    {
        busy=value;Activity.IsIndeterminate=value;ScanButton.IsEnabled=!value && session!=null;
        Files.IsEnabled=Fields.IsEnabled=Target.IsEnabled=!value && session!=null;
        PreviewButton.IsEnabled=!value && document!=null && Fields.SelectedItem is GameConfigField;
        if(Confirm!=null)Confirm.IsEnabled=!value && preview!=null;
        ApplyButton.IsEnabled=!value && preview!=null && Confirm?.IsChecked==true;
        RestoreButton.IsEnabled=!value && receipt is {Restored:false};
    }
    void DiscardPreview()
    {
        preview=null;if(Confirm!=null){Confirm.IsChecked=false;Confirm.IsEnabled=false;}if(ApplyButton!=null)ApplyButton.IsEnabled=false;
    }
    bool CurrentTarget()
    {
        try{if(isCurrentTarget())return true;}catch(Exception error)when(error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception){ }
        DiscardPreview();Status.Text=PanelLanguage.Current["ConfigUi.Changed"];return false;
    }
    async Task Scan()
    {
        if(closed || busy || session==null)return;generation++;DiscardPreview();document=null;changing=true;Files.ItemsSource=null;Fields.ItemsSource=null;changing=false;
        var token=lifetime.Token;
        Busy(true);Status.Text=PanelLanguage.Current["ConfigUi.Finding"];
        try{var found=await Task.Run(()=>session.Discover(token),token);if(closed)return;Files.ItemsSource=found.Files;Status.Text=found.Status;}
        catch(OperationCanceledException){ }
        catch(Exception error){if(!closed)Status.Text=PanelLanguage.Current["ConfigUi.FindError"]+error.Message;}
        finally{if(!closed)Busy(false);}
    }
    async void Scan_Click(object sender,RoutedEventArgs e)=>await Scan();
    async void File_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(closed || changing || busy || session==null)return;
        DiscardPreview();
        document=null;
        Fields.ItemsSource=null;
        Target.Clear();
        PreviewButton.IsEnabled=false;
        if(Files.SelectedItem is not GameConfigCandidate file)return;
        if(!file.Editable){Status.Text=file.Status;return;}
        int current=++generation;var token=lifetime.Token;Busy(true);Status.Text=PanelLanguage.Message("ConfigUi.Loading", file.Format);
        try{var loaded=await Task.Run(()=>session.Load(file.Path),token);if(closed||current!=generation||!ReferenceEquals(Files.SelectedItem,file)||!CurrentTarget())return;document=loaded;Fields.ItemsSource=loaded.Fields;Status.Text=PanelLanguage.Message("ConfigUi.Loaded", loaded.Fields.Count);}
        catch(Exception error){if(!closed)Status.Text=PanelLanguage.Current["ConfigUi.CannotEdit"]+error.Message;}
        finally{if(!closed)Busy(false);}
    }
    void Field_Changed(object sender,SelectionChangedEventArgs e)
    {
        DiscardPreview();if(Fields.SelectedItem is GameConfigField field)Target.Text=field.RawValue;
        if(!busy)PreviewButton.IsEnabled=document!=null && Fields.SelectedItem is GameConfigField;
    }
    void Target_Changed(object sender,TextChangedEventArgs e)
    {
        if(ApplyButton==null)return;
        bool hadPreview=preview!=null;DiscardPreview();
        if(hadPreview){Diff.Text=PanelLanguage.Current["ConfigUi.Reset"];Status.Text=PanelLanguage.Current["ConfigUi.Stale"];}
    }
    void Confirm_Changed(object sender,RoutedEventArgs e){if(ApplyButton!=null)ApplyButton.IsEnabled=!busy && preview!=null && Confirm.IsChecked==true;}
    partial void BeforeConfigPreview();
    partial void BeforeConfigReload();

    async void Preview_Click(object sender,RoutedEventArgs e)
    {
        if(closed||busy||session==null||document==null||Fields.SelectedItem is not GameConfigField field||!CurrentTarget())return;
        var file = Files.SelectedItem;
        var read=document;string target=Target.Text;var token=lifetime.Token;DiscardPreview();Busy(true);
        try
        {
            var result=await Task.Run(() =>
            {
                BeforeConfigPreview();
                return session.Preview(read,field.Pointer,target);
            },token);
            if(closed)return;
            if (!ReferenceEquals(document, read) || !ReferenceEquals(Files.SelectedItem, file)
                || !Equals(Fields.SelectedItem, field) || Target.Text != target || !CurrentTarget())
            {
                DiscardPreview();
                Diff.Text = PanelLanguage.Current["ConfigUi.Reset"];
                Status.Text = PanelLanguage.Current["ConfigUi.Stale"];
                return;
            }
            if(Confirm!=null)Confirm.IsChecked=false;
            preview=result;Diff.Text=result.Preview;Status.Text=PanelLanguage.Current["ConfigUi.Preview"];
        }
        catch(Exception error){if(!closed){Diff.Text=PanelLanguage.Current["ConfigUi.None"];Status.Text=error.Message;}}
        finally{if(!closed)Busy(false);}
    }
    async void Apply_Click(object sender,RoutedEventArgs e)
    {
        if(closed || busy || session==null || preview is not {} change || Confirm.IsChecked!=true || !CurrentTarget())return;
        writing=true;Busy(true);Status.Text=PanelLanguage.Current["ConfigUi.Writing"];
        GameConfigReceipt? applied=null;
        try
        {
            applied=await Task.Run(()=>session.Apply(change,true));receipt=applied;DiscardPreview();
            BeforeConfigReload();
            var reloaded=await Task.Run(()=>session.Load(applied.Path));
            if(closed)return;
            document=reloaded;Fields.ItemsSource=reloaded.Fields;
            Diff.Text=PanelLanguage.Current["ConfigUi.Path"]+applied.BackupPath+PanelLanguage.Current["ConfigUi.Reload"];
            Status.Text=PanelLanguage.Current["ConfigUi.Written"];
        }
        catch(Exception error)
        {
            DiscardPreview();
            if(!closed)
            {
                if(applied!=null)
                {
                    document=null;Fields.ItemsSource=null;
                    Diff.Text=PanelLanguage.Current["ConfigUi.Backup"]+applied.BackupPath+PanelLanguage.Current["ConfigUi.Retry"];
                    Status.Text=PanelLanguage.Current["ConfigUi.SavedError"]+error.Message;
                }
                else Status.Text=PanelLanguage.Current["ConfigUi.Failed"]+error.Message;
            }
        }
        finally{writing=false;if(!closed)Busy(false);}
    }
    async void Restore_Click(object sender,RoutedEventArgs e)
    {
        if(closed||busy||session==null||receipt is not {Restored:false} undo||!CurrentTarget())return;
        if(!confirmRestore(PanelLanguage.Message("ConfigUi.ConfirmRestore", undo.Path)))return;
        if(closed||busy||session==null||!ReferenceEquals(receipt,undo)||undo.Restored||!CurrentTarget())return;
        writing=true;Busy(true);
        bool restored=false;
        try
        {
            await Task.Run(()=>session.Restore(undo,true));restored=true;DiscardPreview();
            string? selectedPath=(Files.SelectedItem as GameConfigCandidate)?.Path ?? document?.Path;
            bool sameSelectedFile=string.Equals(selectedPath,undo.Path,StringComparison.OrdinalIgnoreCase);
            if(sameSelectedFile)
            {
                BeforeConfigReload();
                var reloaded=await Task.Run(()=>session.Load(undo.Path));
                if(closed)return;
                document=reloaded;Fields.ItemsSource=reloaded.Fields;
            }
            if(!closed)
            {
                Diff.Text=sameSelectedFile
                    ? PanelLanguage.Current["ConfigUi.Restored"]+undo.BackupPath
                    : PanelLanguage.Message("ConfigUi.Other", Path.GetFileName(undo.Path))+undo.BackupPath;
                Status.Text=sameSelectedFile
                    ? PanelLanguage.Current["ConfigUi.Verified"]
                    : PanelLanguage.Message("ConfigUi.OtherStatus", Path.GetFileName(undo.Path));
            }
        }
        catch(Exception error)
        {
            if(!closed)
            {
                if(restored)
                {
                    document=null;Fields.ItemsSource=null;
                    Diff.Text=PanelLanguage.Current["ConfigUi.RestorePath"]+undo.BackupPath+PanelLanguage.Current["ConfigUi.Retry"];
                    Status.Text=PanelLanguage.Current["ConfigUi.RefreshError"]+error.Message;
                }
                else Status.Text=PanelLanguage.Current["ConfigUi.NotRestored"]+error.Message;
            }
        }
        finally{writing=false;if(!closed)Busy(false);}
    }
}
