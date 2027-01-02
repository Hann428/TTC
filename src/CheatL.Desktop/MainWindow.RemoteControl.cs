// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows;
using CheatL.Core.RemoteControl;

namespace CheatL.Desktop;

public partial class MainWindow
{
    LanRemoteControlServer? lanRemoteServer;
    RemoteControlWindow? remoteControlWindow;

    sealed class MainWindowRemoteBridge(MainWindow owner) : IRemoteTrainerBridge
    {
        public Task<RemoteTrainerState> GetStateAsync(CancellationToken ct)
        {
            return owner.Dispatcher.InvokeAsync(() =>
            {
                if (owner.closing)
                    return new RemoteTrainerState("", "", false, "TTC 正在退出", []);

                var rows = owner.trainer?.Rows;
                var fields = new List<RemoteFieldState>();
                if (rows != null)
                {
                    foreach (var row in rows.Take(64))
                    {
                        if (row.PanelHidden) continue;
                        fields.Add(new RemoteFieldState(
                            FieldId: row.Mode.Field.Name,
                            Title: row.PlayerTitle,
                            Group: row.Section?.ToString() ?? "",
                            CurrentValue: row.Current,
                            CanApply: row.ApplyEnabled,
                            CanLock: row.NumericLockVisible || row.BooleanLockVisible,
                            IsLocked: row.On,
                            LockTarget: row.LockTargetLabel));
                    }
                }
                string game = owner.Processes.Text ?? "";
                string eng = owner.EngineText.Text ?? "";
                bool connected = owner.engineSnapshot is { Complete: true } || owner.numericTrainer != null;
                string status = owner.trainer?.StatusTextForRemote ?? owner.StatusText.Text ?? "";
                return new RemoteTrainerState(game, eng, connected, status, fields);
            }).Task;
        }

        public Task<RemoteActionReply> ApplyValueAsync(string fieldId, string targetValue, CancellationToken ct)
        {
            return owner.Dispatcher.InvokeAsync(() =>
            {
                if (owner.closing || owner.trainer == null)
                    return new RemoteActionReply(false, "快捷修改面板未打开或正在关闭。");
                var row = owner.trainer.Rows.FirstOrDefault(r => r.Mode.Field.Name == fieldId);
                if (row == null) return new RemoteActionReply(false, "未找到该属性，可能已切图或重新识别。");
                if (!row.ApplyEnabled) return new RemoteActionReply(false, "当前属性暂不支持直接应用。");

                owner.TrainerAction(new TrainerAction(row.Mode.Field.Name, targetValue, "apply",
                    DisplayedValue: row.Current)
                {
                    StorageBinding = row.Mode.Field.StorageBinding,
                    EditScale = row.Mode.Field.EditScale
                });
                return new RemoteActionReply(true, $"已提交修改：{row.PlayerTitle} → {targetValue}");
            }).Task;
        }

        public Task<RemoteActionReply> SetLockAsync(string fieldId, bool enable, string? targetValue, CancellationToken ct)
        {
            return owner.Dispatcher.InvokeAsync(() =>
            {
                if (owner.closing || owner.trainer == null)
                    return new RemoteActionReply(false, "快捷修改面板未打开或正在关闭。");
                var row = owner.trainer.Rows.FirstOrDefault(r => r.Mode.Field.Name == fieldId);
                if (row == null) return new RemoteActionReply(false, "未找到该属性，可能已切图或重新识别。");
                if (enable && !(row.NumericLockVisible || row.BooleanLockVisible)) return new RemoteActionReply(false, "当前属性暂不支持锁定。");

                string target = !string.IsNullOrWhiteSpace(targetValue) ? targetValue.Trim() : row.Current;
                owner.TrainerAction(new TrainerAction(row.Mode.Field.Name, target, enable ? "lock" : "disable",
                    DisplayedValue: row.Current)
                {
                    StorageBinding = row.Mode.Field.StorageBinding,
                    EditScale = row.Mode.Field.EditScale
                });
                return new RemoteActionReply(true, enable ? $"已请求锁定：{row.PlayerTitle} = {target}" : $"已解除锁定：{row.PlayerTitle}");
            }).Task;
        }
    }

    internal LanRemoteControlServer EnsureLanRemoteServer()
    {
        return lanRemoteServer ??= new LanRemoteControlServer(new MainWindowRemoteBridge(this));
    }

    internal void OpenRemoteControlDialog()
    {
        if (closing) return;
        if (remoteControlWindow is { IsVisible: true })
        {
            remoteControlWindow.Activate();
            return;
        }
        var srv = EnsureLanRemoteServer();
        remoteControlWindow = new RemoteControlWindow(srv, offlineMode: trainerOffline)
        {
            Owner = trainer is { IsVisible: true } ? trainer : this
        };
        remoteControlWindow.Closed += (_, _) => remoteControlWindow = null;
        remoteControlWindow.Show();
    }

    void DisposeLanRemoteControl()
    {
        try { remoteControlWindow?.Close(); } catch { }
        remoteControlWindow = null;
        try { lanRemoteServer?.Dispose(); } catch { }
        lanRemoteServer = null;
    }
}
