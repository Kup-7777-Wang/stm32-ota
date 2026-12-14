using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow : Window
{
    private const BoardType F103Board = BoardType.Ic1000HighPressurePump;
    private const ushort F103Node = 103;
    private readonly ObservableCollection<PlanRow> _rows = [];
    private readonly Dictionary<string, int> _rowIndexes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _serialAccess = new(1);
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _handshakeCancellation;
    private string? _handshakePort;
    private bool _refreshingPorts;
    private bool _closeWhenIdle;

    public MainWindow()
    {
        InitializeComponent();
        PlanGrid.ItemsSource = _rows;
        ProfilePicker.ItemsSource = ProductProfiles.All;
        ProfilePicker.SelectedIndex = 0;
    }

    private void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilePicker.SelectedItem is not ProductProfile profile)
            return;

        LoadPlan(profile);
        bool usesSerial = profile.Root.Link == "串口";
        bool isF103 = profile.Id == "f103";
        SerialPortPanel.Visibility = usesSerial ? Visibility.Visible : Visibility.Collapsed;
        F103ProbePanel.Visibility = isF103 ? Visibility.Visible : Visibility.Collapsed;
        ModeLabel.Text = isF103 ? "F103 串口升级" : "离线模拟";
        if (usesSerial)
            RefreshPorts();
        UpdateSerialActions();
        UpdateAutomaticHandshake();
    }

    private void OnRefreshPorts(object sender, RoutedEventArgs e) => RefreshPorts();

    private void OnPortChanged(object sender, SelectionChangedEventArgs e)
    {
        ProbeStatus.Text = string.Empty;
        UpdateSerialActions();
        if (!_refreshingPorts)
            UpdateAutomaticHandshake();
    }

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e) => UpdateAutomaticHandshake();

    private void UpdateAutomaticHandshake()
    {
        if (_cancellation is not null || _closeWhenIdle)
            return;

        string? port = F103ProbePanel.Visibility == Visibility.Visible && PlanGrid.SelectedItem is PlanRow
            ? PortPicker.SelectedItem as string
            : null;
        if (string.Equals(port, _handshakePort, StringComparison.Ordinal))
            return;

        CancelAutomaticHandshake();
        _handshakePort = port;
        if (port is null)
        {
            HandshakeStatus.Text = "选择串口和下方 F103 模块，开始自动握手。";
            return;
        }

        _ = CaptureSelectedTarget(port);
    }

    private async Task CaptureSelectedTarget(string port)
    {
        using var cancellation = new CancellationTokenSource();
        _handshakeCancellation = cancellation;
        CancelButton.IsEnabled = true;
        HandshakeStatus.Text = $"自动握手中 · {port} · 模块 {F103Node}";
        try
        {
            await _serialAccess.WaitAsync(cancellation.Token);
            try
            {
                F103DeviceIdentity device = await Task.Run(
                    () => F103SerialProbe.CaptureBootloader(port, F103Board, F103Node, cancellation.Token));
                if (_handshakeCancellation == cancellation)
                    HandshakeStatus.Text = $"Bootloader 已锁定 · 底板 {(ushort)F103Board} · 模块 {device.NodeId} · UID {device.Uid}";
            }
            finally
            {
                _serialAccess.Release();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsSerialError(error))
        {
            if (_handshakeCancellation == cancellation)
                HandshakeStatus.Text = $"自动握手暂停 · {error.Message}";
        }
        finally
        {
            if (_handshakeCancellation == cancellation)
            {
                _handshakeCancellation = null;
                CancelButton.IsEnabled = false;
            }
        }
    }

    private bool CancelAutomaticHandshake()
    {
        CancellationTokenSource? cancellation = _handshakeCancellation;
        _handshakeCancellation = null;
        cancellation?.Cancel();
        if (cancellation is not null && _cancellation is null)
            CancelButton.IsEnabled = false;
        return cancellation is not null;
    }

    private void UpdateSerialActions()
    {
        bool available = F103ProbePanel.Visibility == Visibility.Visible &&
            _cancellation is null && PortPicker.SelectedItem is string;
        WaitButton.IsEnabled = PingButton.IsEnabled = ProbeButton.IsEnabled =
            InfoButton.IsEnabled = StartAppButton.IsEnabled = available;
        ImageCheckButton.IsEnabled = WriteButton.IsEnabled = UpgradeButton.IsEnabled =
            available && ImagePath.Text.Length > 0;
    }

    private async void OnWaitForBootloader(object sender, RoutedEventArgs e) =>
        await RunSerialAction("等待 F103 Bootloader · 请在 30 秒内按下设备复位键",
            (port, token, _) => $"已进入 Bootloader · {F103SerialProbe.WaitForBootloader(port, token)}",
            canCancel: true);

    private async void OnPingF103(object sender, RoutedEventArgs e) =>
        await RunSerialAction("正在检测串口…", (port, _, _) => $"串口通信成功 · {F103SerialProbe.Check(port)}");

    private async void OnIdentifyF103(object sender, RoutedEventArgs e) =>
        await RunSerialAction("正在识别模块…", (port, _, _) => $"握手成功 · {F103SerialProbe.Identify(port)}");

    private async void OnReadF103Info(object sender, RoutedEventArgs e) =>
        await RunSerialAction("正在读取设备…", (port, _, _) => F103SerialProbe.ReadInfo(port).ToString());

    private void OnChooseImage(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = $"选择 {F103Board.GetDisplayName()} 镜像",
            Filter = "BIN 镜像 (*.bin)|*.bin",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        ImagePath.Text = dialog.FileName;
        ProbeStatus.Text = string.Empty;
        UpdateSerialActions();
        if (PlanGrid.SelectedIndex != 0)
            PlanGrid.SelectedIndex = 0;
        else if (_handshakeCancellation is null)
        {
            _handshakePort = null;
            UpdateAutomaticHandshake();
        }
    }

    private async void OnCheckImage(object sender, RoutedEventArgs e)
    {
        string path = ImagePath.Text;
        await RunSerialAction("正在预检镜像…",
            (port, _, _) => F103SerialProbe.CheckImage(port, F103Board, path).ToString());
    }

    private async void OnStartApp(object sender, RoutedEventArgs e) =>
        await RunSerialAction("正在请求启动 APP…", (port, _, _) =>
        {
            F103ImageInfo image = F103SerialProbe.RunApp(port, F103Board, F103Node);
            return $"RUN_APP 已应答 · {image.Size:N0} 字节 · CRC32 {image.Crc32:X8}\n请观察 APP 心跳灯。";
        }, suppressHandshakeAfter: true);

    private async void OnWriteImage(object sender, RoutedEventArgs e) => await RunUpgrade(runAfterWrite: false);

    private async void OnUpgradeImage(object sender, RoutedEventArgs e) => await RunUpgrade(runAfterWrite: true);

    private Task RunUpgrade(bool runAfterWrite)
    {
        string path = ImagePath.Text;
        string name = Path.GetFileName(path);
        return RunSerialAction($"等待设备 · {name} · 如 APP 正在运行，请按复位键", (port, token, progress) =>
        {
            F103ImageCheckResult result = F103SerialProbe.UpgradeImage(port, F103Board, path, runAfterWrite,
                progress, token, F103Node);
            string next = runAfterWrite ? "RUN_APP 已应答，请观察 APP 心跳灯。" : "可点击「启动 APP」。";
            return $"Flash 回读校验通过 · {next}\n{result.Device}\n" +
                $"镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}";
        }, canCancel: true, isUpgrade: true, suppressHandshakeAfter: true);
    }

    private async Task RunSerialAction(string openingStatus,
        Func<string, CancellationToken, Action<uint, uint>, string> action, bool canCancel = false,
        bool isUpgrade = false, bool suppressHandshakeAfter = false)
    {
        if (_cancellation is not null || F103ProbePanel.Visibility != Visibility.Visible ||
            PortPicker.SelectedItem is not string portName)
            return;

        using var cancellation = new CancellationTokenSource();
        bool wasHandshaking = CancelAutomaticHandshake();
        BeginOperation(cancellation, canCancel);
        if (wasHandshaking || suppressHandshakeAfter)
            HandshakeStatus.Text = "自动握手已暂停，串口由当前操作使用。";
        ProbeStatus.Text = openingStatus;
        if (isUpgrade)
        {
            RunProgress.Maximum = 100;
            RunProgress.Value = 0;
            SetUpgradeStatus("进行中", openingStatus);
        }

        IProgress<(uint Written, uint Total)> progress = new Progress<(uint Written, uint Total)>(value =>
        {
            if (_cancellation != cancellation || !isUpgrade || cancellation.IsCancellationRequested)
                return;

            RunProgress.Value = 95.0 * value.Written / value.Total;
            string message = value.Written == value.Total
                ? "已发送全部数据 · 等待设备回读校验和应答"
                : $"已写入 {value.Written:N0} / {value.Total:N0} 字节";
            ProbeStatus.Text = message;
            SetUpgradeStatus("进行中", message);
        });

        try
        {
            await _serialAccess.WaitAsync(cancellation.Token);
            string message;
            try
            {
                message = await Task.Run(() => action(portName, cancellation.Token,
                    (written, total) => progress.Report((written, total))));
            }
            finally
            {
                _serialAccess.Release();
            }
            ProbeStatus.Text = message;
            if (isUpgrade)
            {
                RunProgress.Value = RunProgress.Maximum;
                SetUpgradeStatus("成功", message.Split('\n', 2)[0]);
            }
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
        {
            ProbeStatus.Text = $"已取消 · {error.Message}";
            if (isUpgrade)
                SetUpgradeStatus("已取消", ProbeStatus.Text);
        }
        catch (Exception error) when (IsSerialError(error))
        {
            ProbeStatus.Text = error.Message;
            if (isUpgrade)
                SetUpgradeStatus("失败", error.Message);
        }
        finally
        {
            if (suppressHandshakeAfter)
            {
                // Do not recapture an APP that was just asked to start.
                PlanGrid.SelectedIndex = -1;
                _handshakePort = null;
            }
            FinishOperation();
            if (suppressHandshakeAfter && !_closeWhenIdle)
                HandshakeStatus.Text = "自动握手已暂停。开始下一次升级时，请重新选择模块或镜像。";
            else if (wasHandshaking && !_closeWhenIdle)
            {
                _handshakePort = null;
                UpdateAutomaticHandshake();
            }
        }
    }

    private static bool IsSerialError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or InvalidOperationException or PlatformNotSupportedException;

    private void SetUpgradeStatus(string status, string message)
    {
        _rows[0] = _rows[0] with { Status = status, Message = message };
        RunStatus.Text = message;
    }

    private void BeginOperation(CancellationTokenSource cancellation, bool canCancel)
    {
        _cancellation = cancellation;
        RunButton.IsEnabled = ProfilePicker.IsEnabled = SerialPortPanel.IsEnabled = F103ProbePanel.IsEnabled = false;
        CancelButton.IsEnabled = canCancel;
    }

    private void FinishOperation()
    {
        _cancellation = null;
        if (_closeWhenIdle)
        {
            Close();
            return;
        }

        RunButton.IsEnabled = ProfilePicker.IsEnabled = SerialPortPanel.IsEnabled = F103ProbePanel.IsEnabled = true;
        CancelButton.IsEnabled = false;
        UpdateSerialActions();
    }

    private void RefreshPorts()
    {
        string? selectedPort = PortPicker.SelectedItem as string;
        ProbeStatus.Text = string.Empty;
        _refreshingPorts = true;
        try
        {
            string[] ports = SerialPortDiscovery.GetPortNames();
            PortPicker.ItemsSource = ports;
            PortPicker.IsEnabled = ports.Length > 0;
            if (selectedPort is not null && ports.Contains(selectedPort, StringComparer.Ordinal))
                PortPicker.SelectedItem = selectedPort;
            else
                PortPicker.SelectedIndex = ports.Length == 1 ? 0 : -1;

            PortStatus.Text = ports.Length == 0 ? "未检测到串口" : $"检测到 {ports.Length} 个串口";
        }
        catch (Exception error) when (error is Win32Exception or PlatformNotSupportedException)
        {
            PortPicker.ItemsSource = null;
            PortPicker.IsEnabled = false;
            PortStatus.Text = $"无法读取串口列表：{error.Message}";
        }
        finally
        {
            _refreshingPorts = false;
            UpdateAutomaticHandshake();
        }
    }

    private void LoadPlan(ProductProfile profile)
    {
        _rows.Clear();
        _rowIndexes.Clear();
        foreach (UpgradeStep step in UpgradePlan.Build(profile))
        {
            _rowIndexes.Add(step.Node.Id, _rows.Count);
            _rows.Add(new PlanRow(_rows.Count + 1, step.Route, step.Node.Chip, step.Node.Link,
                "待执行", string.Empty));
        }

        EntryLabel.Text = $"{profile.Root.Link} → {profile.Root.Chip}";
        NodeCount.Text = $"{_rows.Count} 个模块";
        RunProgress.Maximum = _rows.Count;
        RunProgress.Value = 0;
        RunStatus.Text = "等待开始";
    }

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (ProfilePicker.SelectedItem is not ProductProfile profile || _cancellation is not null)
            return;

        LoadPlan(profile);
        using var cancellation = new CancellationTokenSource();
        BeginOperation(cancellation, canCancel: true);
        RunStatus.Text = "正在模拟升级";

        try
        {
            var runner = new UpgradeRunner(new SimulatedUpgradeSession());
            var progress = new Progress<UpgradeUpdate>(ApplyUpdate);
            var results = await runner.RunAsync(profile, progress, cancellation.Token);
            int succeeded = results.Values.Count(status => status == UpgradeStatus.Succeeded);
            RunStatus.Text = cancellation.IsCancellationRequested
                ? $"已取消 · {succeeded}/{results.Count} 个模块成功"
                : $"模拟结束 · {succeeded}/{results.Count} 个模块成功";
        }
        finally
        {
            FinishOperation();
        }
    }

    private void ApplyUpdate(UpgradeUpdate update)
    {
        int index = _rowIndexes[update.NodeId];
        string status = update.Status switch
        {
            UpgradeStatus.Running => "进行中",
            UpgradeStatus.Succeeded => "成功",
            UpgradeStatus.Failed => "失败",
            UpgradeStatus.Blocked => "暂缓",
            UpgradeStatus.Cancelled => "已取消",
            _ => "待执行"
        };
        _rows[index] = _rows[index] with { Status = status, Message = update.Message };
        if (update.Status is not (UpgradeStatus.Pending or UpgradeStatus.Running))
            RunProgress.Value += 1;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        if (_cancellation is not null)
            _cancellation.Cancel();
        else if (CancelAutomaticHandshake())
        {
            PlanGrid.SelectedIndex = -1;
            HandshakeStatus.Text = "自动握手已取消。重新选择模块可继续。";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel)
            return;

        CancelAutomaticHandshake();
        if (_cancellation is null)
            return;

        e.Cancel = true;
        _closeWhenIdle = true;
        CancelButton.IsEnabled = false;
        _cancellation.Cancel();
    }

    private sealed record PlanRow(int Number, string Route, string Chip, string Link, string Status, string Message);
}
