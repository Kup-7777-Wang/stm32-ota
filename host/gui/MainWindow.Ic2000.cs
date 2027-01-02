using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private enum NetworkAction { ProbeGateway, ProbePillar, StartGateway, Upgrade }

    private void OnGatewayEndpointChanged(object sender, TextChangedEventArgs e)
    {
        if (IsIc2000 && _cancellation is null)
            ShowInstrument(null); // Never carry an identity or firmware choices to a new endpoint.
    }

    private async void OnIdentifyGateway(object sender, RoutedEventArgs e) =>
        await RunNetworkAction(NetworkAction.ProbeGateway);

    private async Task RunNetworkAction(NetworkAction action)
    {
        if (!IsIc2000 || _cancellation is not null || _closeWhenIdle ||
            (action != NetworkAction.ProbeGateway && _device is null))
            return;

        string host = GatewayIp.Text.Trim();
        if (!IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            address.ToString() != host || address.Equals(IPAddress.Any) || address.GetAddressBytes()[0] >= 224 ||
            !ushort.TryParse(GatewayPort.Text, out ushort port) || port == 0)
        {
            ProbeStatusText = "请填写中位机 IPv4 地址以及 1 至 65535 的 TCP 端口。";
            AddLog(ProbeStatusText, "WARN");
            return;
        }

        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        BeginOperation(cancellation, canCancel: true);
        bool success = false;
        try
        {
            using var client = new Ic2000Client(host, port);
            if (action == NetworkAction.Upgrade)
            {
                await UpgradeNetworkModules(client, _device!, token);
                return;
            }

            ProbeStatusText = $"正在识别中位机 · TCP {host}:{port}";
            AddLog(ProbeStatusText);
            var gateway = await Task.Run(() => client.ProbeGateway(token), token);
            if (action != NetworkAction.ProbeGateway)
                CheckGatewayUid(gateway, _device!.Uid);

            if (action == NetworkAction.StartGateway)
            {
                ProbeStatusText = "正在启动中位机 APP 并核对 UID";
                gateway = await Task.Run(() => client.RunGateway(gateway.Uid, token), token);
            }

            if (action != NetworkAction.ProbePillar)
            {
                if (gateway.Uid == _device?.Uid && gateway.BootInfo is null)
                    gateway = gateway with { BootInfo = _device.BootInfo };
                ShowInstrument(gateway);
                PlanGrid.SelectedIndex = DirectRowIndex;
                await ShowNetworkIdentity(client, gateway, false, token);
            }
            else if (gateway.InBootloader)
            {
                await QueryPillar(client, gateway.Uid, token);
            }
            else
            {
                // The device closes idle connections. Never keep a socket open across a confirmation dialog.
                client.Dispose();
                if (MessageBox.Show(this,
                    "查询柱箱需要将中位机暂时切换到 Bootloader，期间会暂停业务。读取后会尝试重新启动中位机 APP。请确认仪器空闲。",
                    "识别柱箱", MessageBoxButton.OKCancel, MessageBoxImage.Information,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK)
                {
                    ReportNetworkDevice(gateway, false);
                    ProbeStatusText = "已取消柱箱查询。";
                    return;
                }
                ReportNetworkDevice(gateway, false);
                using var route = new Ic2000Client(host, port);
                try
                {
                    await QueryPillar(route, gateway.Uid, token);
                }
                finally
                {
                    if (!token.IsCancellationRequested && _device is { InBootloader: true } held && held.Uid == gateway.Uid)
                        await RestoreMiddle(route, gateway.Uid, token);
                }
            }
            success = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ProbeStatusText = "操作已取消，请重新识别设备状态。";
            AddLog(ProbeStatusText, "WARN");
        }
        catch (Exception error) when (IsSerialError(error) || error is SocketException or TimeoutException)
        {
            if (action == NetworkAction.ProbeGateway)
                ShowInstrument(null);
            if (action == NetworkAction.ProbePillar && _instrument is not null)
            {
                var row = _rows.Single(IsDownstream);
                if (DeviceFor(row) is not null)
                    ClearPillarSelection(row);
                else
                    SetUpgradeStatus(row.Number - 1, "待识别", error.Message);
                RefreshActiveDevice();
            }
            ProbeStatusText = error is SocketException or EndOfStreamException
                ? $"连接 {host}:{port} 失败或已断开，请检查电脑网卡地址 192.168.110.80。{error.Message}"
                : error.Message;
            AddLog(ProbeStatusText, "ERROR");
        }
        finally
        {
            FinishOperation();
            if (success && !_closeWhenIdle)
                MatchLibrary();
        }
    }

    private void CheckGatewayUid(F103DetectedDevice current, string uid)
    {
        if (current.Uid == uid) return;
        ShowInstrument(null);
        throw new InvalidDataException("中位机 UID 已变化，请重新识别并选择固件。");
    }

    private async Task QueryPillar(Ic2000Client client, string uid, CancellationToken token)
    {
        await HoldMiddle(client, uid, token);
        ProbeStatusText = "正在通过 CAN 识别柱箱";
        var pillar = await Task.Run(() => client.ProbePillar(token), token);
        var row = _rows.Single(IsDownstream);
        if (DeviceFor(row) is { } previous && previous.Uid != pillar.Uid)
        {
            ClearPillarSelection(row);
            AddLog("柱箱 UID 已变化，已清除原柱箱的固件选择。", "WARN");
        }
        PlanGrid.SelectedIndex = row.Number - 1;
        await ShowNetworkIdentity(client, pillar, true, token);
    }

    private void ClearPillarSelection(PlanRow row)
    {
        ushort address = row.Module!.Address;
        _downstream.Remove(address);
        _manualChoices.Remove(address);
        ReplaceRow(row.Number - 1, row with
        {
            ImagePath = null, LibrarySource = null, TargetVersion = null,
            AppVersionLabel = "—", VersionLabel = "—", Percent = 0,
            Status = "待识别", Message = "请重新识别柱箱"
        });
    }

    private async Task ShowNetworkIdentity(Ic2000Client client, F103DetectedDevice device,
        bool viaCan, CancellationToken token)
    {
        string name = viaCan ? "柱箱" : "中位机";
        string state = "已识别";
        string summary = $"APP {device.AppVersion}";
        Version? recordedVersion = null;
        if (device.InBootloader)
        {
            var (status, version) = await Task.Run(() =>
            {
                byte code = client.ReadAppStatus(device, token, out var recorded);
                return (code, recorded);
            }, token);
            state = status switch
            {
                0 => "Boot",
                7 => "设备忙",
                14 => "无记录",
                15 => "记录损坏",
                16 => "长度异常",
                17 => "校验失败",
                18 => "向量无效",
                19 => "Flash 异常",
                20 => "空板",
                _ => "未知"
            };
            recordedVersion = version;
            string record = status != 0 ? state : version is null ? "镜像有效" : $"记录版本 {version}";
            summary = $"Boot {device.BootInfo?.BootloaderVersion} · APP_STATUS {status} · {record}";
        }
        ReportNetworkDevice(device, viaCan);
        int index = viaCan ? _rows.Single(IsDownstream).Number - 1 : DirectRowIndex;
        ProbeStatusText = $"{name} · 底板 {(ushort)device.Board} · 节点 {device.NodeId} · {summary}";
        SetUpgradeStatus(index, state, ProbeStatusText, 0);
        if (recordedVersion is not null)
            ReplaceRow(index, _rows[index] with { AppVersionLabel = $"{recordedVersion} (记录)" });
        AddLog($"{ProbeStatusText} · UID {device.Uid}", state is "Boot" or "已识别" ? "OK" : "WARN");
    }

    private void ReportNetworkDevice(F103DetectedDevice device, bool viaCan)
    {
        if (device.BootInfo is { } boot)
            UpdateReportedBootVersion(device.NodeId, boot);
        SetOperationDevice(device, viaCan, appStartAcknowledged: false);
    }

    private async Task<F103DetectedDevice> HoldMiddle(Ic2000Client client, string uid, CancellationToken token)
    {
        ProbeStatusText = "正在锁定中位机 Bootloader 并核对 UID";
        AddLog(ProbeStatusText);
        var boot = await Task.Run(() => client.HoldGateway(uid, token), token);
        ReportNetworkDevice(boot, false);
        if (DirectRow is { ImagePath: null, Status: "已运行" or "已识别" } direct)
            ReplaceRow(DirectRowIndex, direct with { Status = "Boot", Percent = 0 });
        AddLog($"中位机 Boot {boot.BootInfo?.BootloaderVersion} · UID {boot.Uid}", "OK");
        return boot;
    }

    private async Task RestoreMiddle(Ic2000Client client, string uid, CancellationToken token)
    {
        try
        {
            AddLog("正在恢复中位机 APP");
            var app = await Task.Run(() => client.RunGateway(uid, token), token);
            ReportNetworkDevice(app, false);
            if (DirectRow is { ImagePath: null } direct)
                ReplaceRow(DirectRowIndex, direct with { Status = "已识别", Percent = 0 });
            AddLog($"中位机 APP {app.AppVersion} 已恢复运行", "OK");
        }
        catch (Exception error) when (IsSerialError(error) || error is TimeoutException or SocketException)
        {
            ProbeStatusText = $"中位机 APP 尚未确认运行，请重新识别。{error.Message}";
            AddLog(ProbeStatusText, "WARN");
        }
    }

    private async Task UpgradeNetworkModules(Ic2000Client client, F103DetectedDevice expected, CancellationToken token)
    {
        var items = GetHostUpgradeItems();
        if (items.Count == 0)
            return;

        ResetUpgradeSummary();
        RunProgress.Maximum = 100;
        var clock = Stopwatch.StartNew();
        StartDashboardClock(clock);
        SetDashboardStatus("升级中");
        SetWorkflowStep(2);
        int completed = 0;
        HostUpgradeItem? active = null;
        try
        {
            ProbeStatusText = $"预检固件 · {string.Join(" → ", items.Select(item => item.Name))} · TCP {GatewayIp.Text}:{GatewayPort.Text}";
            AddLog(ProbeStatusText);
            foreach (var item in items)
                SetUpgradeStatus(item.RowIndex, "未执行", string.Empty, 0);

            // Check all files before interrupting either APP. Send exactly the bytes checked here.
            var images = new Dictionary<int, Ic2000ImageData>();
            foreach (var item in items)
            {
                active = item;
                var image = await Task.Run(() => Ic2000Image.Load(item.Path, item.Module), token);
                images.Add(item.RowIndex, image);
                ReplaceRow(item.RowIndex, _rows[item.RowIndex] with { TargetVersion = image.ExpectedVersion });
                AddLog($"{item.Name} · {Path.GetFileName(item.Path)} · {image.Info.Size:N0} 字节 · CRC32 {image.Info.Crc32:X8}");
            }

            active = null;
            var current = await Task.Run(() => client.ProbeGateway(token), token);
            CheckGatewayUid(current, expected.Uid);
            bool restore = !current.InBootloader && items.All(item => item.ViaHost);
            if (items.Any(item => !item.ViaHost))
                CheckNetworkSource(DirectRow!, current);
            var gateway = await HoldMiddle(client, expected.Uid, token);

            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                active = item;
                PlanGrid.SelectedIndex = item.RowIndex;
                string stage = $"[{completed + 1}/{items.Count}] {item.Name}";
                SetWorkflowStep(2);
                ProbeStatusText = $"{stage} · 正在核对设备并预检镜像";
                SetUpgradeStatus(item.RowIndex, "等待设备", ProbeStatusText);
                AddLog(ProbeStatusText);
                var target = gateway;
                if (item.ViaHost)
                {
                    var row = _rows[item.RowIndex];
                    target = await Task.Run(() => client.ProbePillar(token), token);
                    if (DeviceFor(row) is { } previous && previous.Uid != target.Uid)
                        throw new InvalidDataException("柱箱 UID 已变化，请重新识别柱箱并核对固件。");
                    CheckNetworkSource(row, target);
                    ReportNetworkDevice(target, true);
                    AddLog($"CAN · 底板 {(ushort)target.Board} · 节点 {target.NodeId} · UID {target.Uid}");
                }
                if (target.Board != item.Module.Board || target.NodeId != item.Module.Address)
                    throw new InvalidDataException($"{item.Name} 的底板或节点与固件目标不符。");

                var image = images[item.RowIndex];
                var app = await WriteNetworkImage(client, item, target, image, stage, completed, items.Count, token);
                ReportNetworkDevice(app, item.ViaHost);
                ProbeStatusText = $"{stage} · Flash 回读校验通过 · APP {app.AppVersion} 已确认运行";
                SetUpgradeStatus(item.RowIndex, "已运行", ProbeStatusText, 100);
                // A retry after a later module fails must not reflash this one.
                _manualChoices.Remove(item.Module.Address);
                ReplaceRow(item.RowIndex, _rows[item.RowIndex] with
                {
                    ImagePath = null, LibrarySource = null, TargetVersion = app.AppVersion
                });
                AddLog(ProbeStatusText, "OK");
                completed++;
                active = null;
                RunProgress.Value = 100.0 * completed / items.Count;
            }

            ProbeStatusText = RunStatusText = $"升级完成 · {completed}/{items.Count} 个模块已确认运行";
            AddLog(ProbeStatusText, "OK");
            SetWorkflowStep(4, completed: true);
            SetDashboardStatus("升级成功");
            if (restore)
                await RestoreMiddle(client, gateway.Uid, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (active is not null)
                SetUpgradeStatus(active.RowIndex, "已取消", "升级已取消");
            SetDashboardStatus("已取消");
            throw;
        }
        catch (Exception error) when (IsSerialError(error) || error is SocketException or TimeoutException)
        {
            if (active is not null)
                SetUpgradeStatus(active.RowIndex, "失败", error.Message);
            SetDashboardStatus("升级失败");
            SetWorkflowStep(_workflowStep, failed: true);
            throw new IOException($"{active?.Name ?? "中位机"} · {error.Message} · 已完成 {completed}/{items.Count}，已停止后续升级。", error);
        }
        finally
        {
            StopDashboardClock();
            ElapsedLabel.Text = $"本次耗时 {clock.Elapsed.TotalSeconds:F1} s";
            RefreshActiveDevice();
        }
    }

    private static void CheckNetworkSource(PlanRow row, F103DetectedDevice actual)
    {
        if (row.LibrarySource is { } source && actual.AppVersion >= source.AppVersion)
            throw new InvalidDataException($"当前 APP {actual.AppVersion} 已达到固件库版本，请重新识别。");
    }

    private async Task<F103DetectedDevice> WriteNetworkImage(Ic2000Client client, HostUpgradeItem item,
        F103DetectedDevice target, Ic2000ImageData image, string stage, int completed, int count, CancellationToken token)
    {
        bool reporting = true;
        int nextLog = 0;
        IProgress<int> progress = new Progress<int>(written =>
        {
            if (!reporting || token.IsCancellationRequested) return;
            double fraction = (double)written / image.Bytes.Length;
            int percent = (int)(100 * fraction);
            bool verifying = written == image.Bytes.Length;
            RunProgress.Value = Math.Min(99, 100 * (completed + fraction) / count);
            SetWorkflowStep(verifying ? 4 : 3);
            ProbeStatusText = verifying ? $"{stage} · 正在回读校验并确认 APP"
                : $"{stage} · 已写入 {written:N0} / {image.Bytes.Length:N0} 字节";
            SetUpgradeStatus(item.RowIndex, verifying ? "校验中" : "写入中", ProbeStatusText, percent);
            if (percent >= nextLog)
            {
                AddLog(ProbeStatusText);
                nextLog = (percent / 25 + 1) * 25;
            }
        });
        try
        {
            return await Task.Run(() => client.Upgrade(target, image.Bytes, image.ExpectedVersion, progress.Report, token), token);
        }
        finally
        {
            reporting = false;
        }
    }
}
