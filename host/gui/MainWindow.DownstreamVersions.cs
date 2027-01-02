using System.Windows;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private async void OnReadDownstreamVersions(object sender, RoutedEventArgs e)
    {
        if (IsIc2000)
            await RunNetworkAction(NetworkAction.ProbePillar);
        else
            await ReadDownstreamVersions(_rows.Where(IsDownstream).Select(row => row.Module!).ToArray());
    }

    private async Task ReadDownstreamVersions(IReadOnlyList<InstrumentModule> modules)
    {
        if (_cancellation is not null || !HasDownstream || modules.Count == 0 ||
            SelectedConnection is not SerialConnection connection || DirectModule is null)
            return;

        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        CancelAutomaticHandshake();
        BeginOperation(cancellation, canCancel: true);
        HandshakeStatusText = $"正在通过{GatewayName}读取下游 APP 版本。";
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
                    string name = IsAs160 ? "Tigger 触发板" : module.Board.GetDisplayName();
                    try
                    {
                        F103AppIdentity app = await Task.Run(() => F103SerialProbe.ReadDownstreamApp(
                            connection.Port, module.Board, token, connection.BaudRate), token);
                        F103DetectedDevice? previous = _downstream.GetValueOrDefault(module.Address)?.Device;
                        SetOperationDevice(new F103DetectedDevice(app.Board, app.NodeId, app.Uid, InBootloader: false,
                            BootInfo: previous is not null && previous.Uid == app.Uid ? previous.BootInfo : null,
                            AppVersion: app.AppVersion)
                        {
                            UsesAddressedFrames = true
                        }, viaHost: true, appStartAcknowledged: false);
                        received++;
                        AddLog($"{name} · APP {app.AppVersion} · 节点 {app.NodeId} · UID {app.Uid}", "OK");
                    }
                    catch (Exception error) when (IsSerialError(error))
                    {
                        _downstream.Remove(module.Address);
                        UpdateReportedAppVersion(module.Address, null);
                        RefreshActiveDevice();
                        AddLog($"{name} · {error.Message}", "WARN");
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
            if (!_closeWhenIdle)
                MatchLibrary();
        }
    }

    private void UpdateReportedAppVersion(ushort address, Version? version)
    {
        if (!HasDownstream)
            return;

        string label = version?.ToString() ?? "—";
        for (int index = 0; index < _rows.Count; index++)
        {
            PlanRow row = _rows[index];
            if (row.Module?.Address == address && row.AppVersionLabel != label)
                ReplaceRow(index, row with { AppVersionLabel = label });
        }
    }
}
