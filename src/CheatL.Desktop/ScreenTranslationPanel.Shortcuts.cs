using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NHotkey.Wpf;

namespace CheatL.Desktop;
public partial class ScreenTranslationPanel
{
    readonly (Key Key,ModifierKeys Modifiers)[] shortcuts=[(Key.F7,ModifierKeys.Control|ModifierKeys.Alt),(Key.F8,ModifierKeys.Control|ModifierKeys.Alt),(Key.F9,ModifierKeys.Control|ModifierKeys.Alt)];
    readonly List<string> registered=[];readonly string hotkeyPrefix="CheatL.Translate."+Guid.NewGuid().ToString("N");
    int recording=-1;
    void Shortcut_Click(object sender,RoutedEventArgs e)
    {if(sender is not Button btn || !int.TryParse(btn.Tag?.ToString(), out int slot) || slot is < 0 or >= 3)return;UnregisterHotkeys();recording=slot;Say("请按含Ctrl或Alt的组合键（不含Win）；Esc取消。快捷键只在选定游戏前台生效。");Focus();}
    void Shortcut_KeyDown(object sender,KeyEventArgs e)
    {
        if (recording < 0) return;
        if (ShortcutFocus.IsEditor(e.OriginalSource) || ShortcutFocus.IsEditor(Keyboard.FocusedElement) || e.Key == Key.Tab)
        {
            CancelShortcutRecording(restoreHotkeys:true);
            return;
        }
        e.Handled=true;Key key=e.Key==Key.System?e.SystemKey:e.Key;
        if(key==Key.Escape){recording=-1;if(Hotkeys.IsChecked==true)RegisterHotkeys();else Say("已取消快捷键设置。");return;}
        var modifiers=Keyboard.Modifiers;
        if(key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift)return;
        if((modifiers&(ModifierKeys.Control|ModifierKeys.Alt))==0 || modifiers.HasFlag(ModifierKeys.Windows) || key is Key.None or Key.Tab or Key.Return or Key.Space or Key.Back or Key.Delete){Say("请选择Ctrl/Alt与字母、数字或F键的组合。");return;}
        if(shortcuts.Where((_,i)=>i!=recording).Contains((key,modifiers))){Say("这个组合键已分配给另一个汉化操作。");return;}
        shortcuts[recording]=(key,modifiers);recording=-1;
        RefreshShortcutLabels();
        if(Hotkeys.IsChecked==true)RegisterHotkeys();else Say("快捷键已设置；勾选启用后生效，可保存本游戏布局以便下次使用。");
    }
    void RefreshShortcutLabels(){Button[] buttons=[RegionShortcut,TranslateShortcut,HideShortcut];string[] labels=["框选","翻译","隐藏"];for(int i=0;i<3;i++)buttons[i].Content=labels[i]+" "+shortcuts[i].Modifiers+"+"+shortcuts[i].Key;}
    void CancelShortcutRecording(bool restoreHotkeys)
    {
        if(recording<0)return;
        recording=-1;
        if(restoreHotkeys && !shutdown && Hotkeys.IsChecked==true) RegisterHotkeys();
    }
    void Panel_PreviewMouseDown(object sender,MouseButtonEventArgs e)
    {
        if(recording<0)return;
        for(DependencyObject? cur=e.OriginalSource as DependencyObject; cur!=null; cur=System.Windows.Media.VisualTreeHelper.GetParent(cur))
        {
            if(ReferenceEquals(cur,RegionShortcut) || ReferenceEquals(cur,TranslateShortcut) || ReferenceEquals(cur,HideShortcut))
                return;
        }
        CancelShortcutRecording(restoreHotkeys:true);
    }
    void Hotkeys_Click(object sender,RoutedEventArgs e){CancelShortcutRecording(restoreHotkeys:false);if(Hotkeys.IsChecked==true)RegisterHotkeys();else{UnregisterHotkeys();Say("汉化快捷键已停用。");}}
    internal void SetEditingFocus(bool editing)
    {
        if (offline || shutdown) return;
        if (editing) { CancelShortcutRecording(false); UnregisterHotkeys(); }
        else if (Hotkeys.IsChecked == true && recording < 0) RegisterHotkeys();
    }

    void RegisterHotkeys()
    {
        if (ShortcutFocus.IsEditor(Keyboard.FocusedElement)) return;
        UnregisterHotkeys();if(offline){Say("离线自检不注册系统快捷键。");return;}
        try
        {
            for(int i=0;i<shortcuts.Length;i++)
            {
                int action=i;string name=hotkeyPrefix+i;var chord=shortcuts[i];
                HotkeyManager.Current.AddOrReplace(name,chord.Key,chord.Modifiers,true,async(_,e)=>{
                    if(ShortcutFocus.IsEditor(Keyboard.FocusedElement) || recording>=0 || shutdown || SelectedTarget is not {} t || !IsForeground(t))return;e.Handled=true;
                    try
                    {
                        if(action==0)await SelectRegion();
                        else if(action==1){if(!busy && Begin())await ReadAndTranslate(true);}
                        else ToggleOverlay();
                    }
                    catch(OperationCanceledException){}
                    catch(Exception ex){if(!shutdown)Say("汉化热键执行失败："+ex.Message);}
                });registered.Add(name);
            }
            Say("汉化快捷键已启用，仅在选定游戏窗口前台响应；不会更换修改器快捷键。");
        }
        catch{UnregisterHotkeys();Hotkeys.IsChecked=false;Say("快捷键被系统或其它程序占用，全部汉化快捷键未启用；请修改组合后重试。");}
    }
    void UnregisterHotkeys(){foreach(string key in registered)HotkeyManager.Current.Remove(key);registered.Clear();}
}
