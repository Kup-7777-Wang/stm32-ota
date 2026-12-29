using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private sealed record HostUpgradeItem(int RowIndex, InstrumentModule Module, string Path, bool ViaHost, string Name);

    private IReadOnlyList<HostUpgradeItem> GetHostUpgradeItems()
    {
        var items = new List<HostUpgradeItem>();
        // Rows follow the topology's upgrade order, with the gateway last.
        for (int index = 0; index < _rows.Count; index++)
        {
            PlanRow row = _rows[index];
            if (row is { Module: InstrumentModule module, ImagePath: string path })
            {
                bool viaHost = IsDownstream(row);
                items.Add(new HostUpgradeItem(index, module, path, viaHost, viaHost ? AddressedName(row) : GatewayName));
            }
        }
        return items;
    }

    private void OnClearModuleImage(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null || sender is not Button
            { DataContext: PlanRow { Module: InstrumentModule module, ImagePath: not null } row } ||
            !_rowIndexes.TryGetValue(module.NodeId, out int index) || !ReferenceEquals(row, _rows[index]))
            return;

        _manualChoices.Add(module.Address);
        ReplaceRow(index, row with
        {
            ImagePath = null, LibrarySource = null, Status = "待执行", Message = string.Empty, Percent = 0, TargetVersion = null
        });
        ResetUpgradeSummary();
        RefreshFirmwareSummary();
        SetWorkflowStep(HasDownstream && GetHostUpgradeItems().Count > 0 ? 2 : 1);
        UpdateSerialActions();
    }

    private static F103DeviceIdentity CaptureGatewayBootloader(SerialConnection connection,
        F103DetectedDevice gateway, string gatewayName, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return F103SerialProbe.CaptureBootloader(connection.Port, gateway.Board,
                gateway.NodeId, wait.Token, gateway.Uid, connection.BaudRate);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException($"30 秒内未锁定{gatewayName} Bootloader。请检查串口或复位{gatewayName}。", error);
        }
    }

    private async Task RunHostUpgrade()
    {
        if (_cancellation is not null || SelectedConnection is not SerialConnection connection ||
            _device is not F103DetectedDevice gateway || DirectModule is null)
            return;

        var items = GetHostUpgradeItems();
        if (items.Count == 0)
            return;
        string gatewayName = GatewayName;

        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        CancelAutomaticHandshake();
        BeginOperation(cancellation, canCancel: true);
        HandshakeStatusText = "一键升级中，串口由当前操作使用。";
        string order = string.Join(" → ", items.Select(item => item.Name));
        ProbeStatusText = $"正在预检固件 · {order} · {connection.Port} · {connection.BaudRate} / 8N1";
        AddLog(ProbeStatusText);
        ResetUpgradeSummary();
        RunProgress.Maximum = 100;
        var clock = Stopwatch.StartNew();
        StartDashboardClock(clock);
        SetDashboardStatus("升级中");
        SetWorkflowStep(2);
        foreach (var item in items)
            ReplaceRow(item.RowIndex, _rows[item.RowIndex] with
            {
                Status = "未执行", Message = string.Empty, Percent = 0, TargetVersion = null
            });

        int completed = 0;
        HostUpgradeItem? active = null;
        try
        {
            foreach (var item in items)
            {
                active = item;
                token.ThrowIfCancellationRequested();
                await Task.Run(() => F103SerialProbe.ValidateUpgradeImage(item.Path, item.Module.Board), token);
            }

            await _serialAccess.WaitAsync(token);
            try
            {
                if (items[0].ViaHost)
                {
                    active = items[0];
                    var boot = await Task.Run(() => CaptureGatewayBootloader(connection, gateway, gatewayName, token), token);
                    _bootloaderLocked = true;
                    UpdateReportedBootVersion(gateway.NodeId, boot.BootInfo);
                    SetOperationDevice(gateway with { BootInfo = boot.BootInfo, InBootloader = true, AppVersion = null },
                        viaHost: false, appStartAcknowledged: false);
                    if (active.Module.Board == BoardType.Ic1000Generator && boot.BootInfo.BootloaderVersion < new Version(0, 9, 3))
                        throw new InvalidDataException("EG 透传升级需要主控板 Bootloader 0.9.3 或更新版本。");
                }

                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    active = item;
                    PlanGrid.SelectedIndex = item.RowIndex;
                    SetWorkflowStep(2);
                    string stage = $"[{completed + 1}/{items.Count}] {item.Name}";
                    ProbeStatusText = $"{stage} · 正在识别设备并预检镜像";
                    SetUpgradeStatus(item.RowIndex, "等待设备", ProbeStatusText);
                    AddLog(ProbeStatusText);
                    string? uid = item.ViaHost ? DownstreamFor(_rows[item.RowIndex])?.Device.Uid : gateway.Uid;
                    SerialOutcome outcome = await UpgradeHostItem(connection, item, uid, stage, completed, items.Count, token);
                    string status = ApplyAppOutcome(outcome, _rows[item.RowIndex], item.ViaHost);
                    ProbeStatusText = outcome.Message.Split('\n', 2)[0];
                    if (outcome.Launch?.ExpectedVersion is Version version)
                        ReplaceRow(item.RowIndex, _rows[item.RowIndex] with { TargetVersion = version });
                    SetUpgradeStatus(item.RowIndex, status, ProbeStatusText, 100);
                    AddLog(outcome.Message, status == "已运行" ? "OK" : status == "待确认" ? "WARN" : "ERROR");
                    if (status != "已运行")
                    {
                        SetDashboardStatus(status == "待确认" ? status : "升级失败");
                        SetWorkflowStep(4, failed: status == "失败");
                        return;
                    }

                    completed++;
                    RunProgress.Value = 100.0 * completed / items.Count;
                }
            }
            finally
            {
                _serialAccess.Release();
            }

            RunStatusText = $"升级完成 · {completed}/{items.Count} 个模块已确认运行";
            ProbeStatusText = RunStatusText;
            AddLog(RunStatusText, "OK");
            SetWorkflowStep(4, completed: true);
            SetDashboardStatus("升级成功");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ProbeStatusText = $"已取消 · {completed}/{items.Count} 个模块已确认运行";
            if (active is not null && _rows[active.RowIndex].Status != "已运行")
                SetUpgradeStatus(active.RowIndex, "已取消", ProbeStatusText);
            AddLog(ProbeStatusText, "WARN");
            SetDashboardStatus("已取消");
        }
        catch (Exception error) when (IsSerialError(error))
        {
            ProbeStatusText = $"{active?.Name ?? "一键升级"} · {error.Message}";
            if (active is not null)
                SetUpgradeStatus(active.RowIndex, "失败", ProbeStatusText);
            AddLog(ProbeStatusText, "ERROR");
            SetDashboardStatus("升级失败");
            SetWorkflowStep(_workflowStep, failed: true);
        }
        finally
        {
            StopDashboardClock();
            ElapsedLabel.Text = $"本次耗时 {clock.Elapsed.TotalSeconds:F1} s";
            if (!_closeWhenIdle)
                HandshakeStatusText = _device?.InBootloader == true
                    ? $"{gatewayName}处于 Bootloader，可点击「启动{gatewayName} APP」。"
                    : "一键升级已结束。";
            FinishOperation();
        }
    }

    private async Task<SerialOutcome> UpgradeHostItem(SerialConnection connection, HostUpgradeItem item,
        string? uid, string stage, int completed, int totalItems, CancellationToken token)
    {
        bool reporting = true;
        int nextLogPercent = 0;
        IProgress<(uint Written, uint Total)> progress = new Progress<(uint Written, uint Total)>(update =>
        {
            if (!reporting || token.IsCancellationRequested || update.Total == 0)
                return;

            double fraction = (double)update.Written / update.Total;
            int percent = (int)(100 * fraction);
            RunProgress.Value = Math.Min(99, 100.0 * (completed + fraction) / totalItems);
            SetWorkflowStep(3);
            bool written = update.Written == update.Total;
            ProbeStatusText = written ? $"{stage} · 正在回读校验"
                : $"{stage} · 已写入 {update.Written:N0} / {update.Total:N0} 字节";
            SetUpgradeStatus(item.RowIndex, written ? "校验中" : "写入中", ProbeStatusText, percent);
            if (percent >= nextLogPercent)
            {
                AddLog(ProbeStatusText);
                nextLogPercent = (percent / 25 + 1) * 25;
            }
        });
        IProgress<string> launch = new Progress<string>(message =>
        {
            if (!reporting)
                return;
            ProbeStatusText = message;
            SetUpgradeStatus(item.RowIndex, "待确认", message, 100);
            SetWorkflowStep(4);
            AddLog(message);
        });

        F103ImageCheckResult result;
        try
        {
            result = await Task.Run(() =>
            {
                void ReportProgress(uint written, uint total) => progress.Report((written, total));
                void AppAcknowledged() => launch.Report($"{stage} · RUN_APP 已应答，正在确认 APP");
                if (!item.ViaHost)
                    return F103SerialProbe.UpgradeImage(connection.Port, item.Module.Board, item.Path, true,
                        ReportProgress, token, item.Module.Address, uid, AppAcknowledged, connection.BaudRate);

                return item.Module.Board switch
                {
                    BoardType.Ic1000Generator => F103SerialProbe.UpgradeEgViaHost(
                        connection.Port, item.Path, ReportProgress, token, uid, AppAcknowledged, connection.BaudRate),
                    BoardType.Ic1000HighPressurePump => F103SerialProbe.UpgradePumpViaHost(
                        connection.Port, item.Path, ReportProgress, token, uid, AppAcknowledged, connection.BaudRate),
                    BoardType.Ic1000As160Sampler => F103SerialProbe.UpgradeTiggerViaAs160(
                        connection.Port, item.Path, ReportProgress, token, uid, AppAcknowledged, connection.BaudRate),
                    _ => throw new InvalidDataException("未配置目标模块的透传升级入口。")
                };
            }, token);
        }
        finally
        {
            reporting = false;
        }

        F103AppLaunchResult confirmed = result.AppLaunch ?? throw new InvalidDataException("设备未返回 APP 启动结果。");
        SetOperationDevice(new F103DetectedDevice(item.Module.Board, result.Device.NodeId, result.Device.Uid,
            true, result.Device.BootInfo), item.ViaHost, appStartAcknowledged: false);
        if (!item.ViaHost)
            _bootloaderLocked = false;
        return new SerialOutcome(
            $"{stage} · Flash 回读校验通过 · {confirmed.Summary}\n" +
            $"镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8} · DATA 块上限 {result.DataBlockSize} 字节",
            confirmed, result.Device.BootInfo);
    }
}
