using System.Windows;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private async void OnReadDownstreamVersions(object sender, RoutedEventArgs e) =>
        await ReadDownstreamVersions(_rows.Where(IsDownstream).Select(row => row.Module!).ToArray());

    private async Task ReadDownstreamVersions(IReadOnlyList<InstrumentModule> modules)
    {
        if (_cancellation is not null || !IsF107Host || modules.Count == 0 ||
            SelectedConnection is not SerialConnection connection ||
            _device is not { Board: BoardType.Ic1000Host })
            return;

        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        CancelAutomaticHandshake();
        BeginOperation(cancellation, canCancel: true);
        HandshakeStatusText = "正在通过主控板读取下游 APP 版本。";
        AddLog($"{HandshakeStatusText} · {connection.Port} · {connection.BaudRate} / 8N1");
        int received = 0;
        try
        {
            await _serialAccess.WaitAsync(token);
            try
            {
                foreach (InstrumentModule module in modules)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        F103AppIdentity app = await Task.Run(() => F103SerialProbe.ReadDownstreamApp(
                            connection.Port, module.Board, token, connection.BaudRate), token);
                        F103DetectedDevice? previous = _downstream.GetValueOrDefault(module.Board)?.Device;
                        SetOperationDevice(new F103DetectedDevice(app.Board, app.NodeId, app.Uid, InBootloader: false,
                            BootInfo: previous is not null && previous.Uid == app.Uid ? previous.BootInfo : null,
                            AppVersion: app.AppVersion)
                        {
                            UsesAddressedFrames = true
                        }, viaHost: true, appStartAcknowledged: false);
                        received++;
                        AddLog($"{app.Board.GetDisplayName()} · APP {app.AppVersion} · 节点 {app.NodeId} · UID {app.Uid}", "OK");
                    }
                    catch (Exception error) when (IsSerialError(error))
                    {
                        _downstream.Remove(module.Board);
                        UpdateReportedAppVersion(module.Board, null);
                        RefreshActiveDevice();
                        AddLog($"{module.Board.GetDisplayName()} · {error.Message}", "WARN");
                    }
                }
            }
            finally
            {
                _serialAccess.Release();
            }

            ProbeStatusText = $"APP 版本读取完成 · {received}/{modules.Count} 个模块应答";
            HandshakeStatusText = ProbeStatusText;
            AddLog(ProbeStatusText, received == modules.Count ? "OK" : "WARN");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ProbeStatusText = $"已取消读取 · {received}/{modules.Count} 个模块应答";
            HandshakeStatusText = ProbeStatusText;
            AddLog(ProbeStatusText, "WARN");
        }
        finally
        {
            FinishOperation();
        }
    }

    private void UpdateReportedAppVersion(BoardType board, Version? version)
    {
        if (!IsF107Host)
            return;

        string label = version?.ToString() ?? "—";
        for (int index = 0; index < _rows.Count; index++)
        {
            PlanRow row = _rows[index];
            if (row.Module?.Board == board && row.AppVersionLabel != label)
                ReplaceRow(index, row with { AppVersionLabel = label });
        }
    }
}
