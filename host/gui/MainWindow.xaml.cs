using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow : Window
{
    private static readonly ProductTopologyChoice[] ProductTopologyChoices =
    [
        new("IC1000-高压泵", "f103"),
        new("IC1000-主控板", "dual-f107"),
        new("IC1000-AS160进样器", "f103"),
        new("IC2000-中位机", "f429-network")
    ];

    private readonly ObservableCollection<PlanRow> _rows = [];
    private readonly Dictionary<string, int> _rowIndexes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _serialAccess = new(1);
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _handshakeCancellation;
    private SerialConnection? _handshakeConnection;
    private F103DetectedDevice? _device;
    private InstrumentUpgradeProfile? _instrument;
    private bool _bootloaderLocked;
    private bool _refreshingPorts;
    private bool _closeWhenIdle;

    public MainWindow()
    {
        InitializeComponent();
        InitializeWorkbench();
        PlanGrid.ItemsSource = _rows;
        BaudRatePicker.ItemsSource = new[] { F103SerialProbe.DefaultBaudRate, F103SerialProbe.PumpRs485BaudRate };
        BaudRatePicker.SelectedIndex = 0;
        BaudRatePicker.SelectionChanged += OnSerialSelectionChanged;
        ProfilePicker.ItemsSource = ProductTopologyChoices;
        ProfilePicker.SelectedIndex = 0;
    }

    private void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilePicker.SelectedItem is not ProductTopologyChoice choice)
            return;

        AdvancedPopup.IsOpen = false;
        CancelAutomaticHandshake();
        _handshakeConnection = null;
        _bootloaderLocked = false;

        ProductProfile profile = choice.Topology;
        bool usesSerial = profile.Root.Link == "串口";
        bool isF103 = profile.Id == "f103";
        SerialPortPanel.Visibility = usesSerial ? Visibility.Visible : Visibility.Collapsed;
        F103ProbePanel.Visibility = isF103 ? Visibility.Visible : Visibility.Collapsed;
        BaudRatePanel.Visibility = F103ProbePanel.Visibility;
        FirmwareColumn.Visibility = isF103 ? Visibility.Visible : Visibility.Collapsed;
        VersionColumn.Visibility = FirmwareColumn.Visibility;
        AutoDetectCheck.Visibility = FirmwareColumn.Visibility;
        RouteColumn.Header = isF103 ? "模块" : "节点路径";
        PlanTitle.Text = isF103 ? "仪器模块与固件" : "升级顺序";
        if (isF103)
            ShowInstrument(null);
        else
        {
            _device = null;
            _instrument = null;
            ModeLabel.Text = "离线模拟";
            InstrumentTitle.Text = "离线模拟";
            InstrumentDetails.Text = choice.Name;
            RefreshDeviceDetails(null);
            LoadPlan(profile);
        }
        EntryLabel.Text = $"{profile.Root.Link} → {profile.Root.Chip}";
        if (usesSerial)
            RefreshPorts();
        UpdateSerialActions();
        UpdateAutomaticHandshake();
        WorkbenchScroll.ScrollToTop();
    }

    private void OnRefreshPorts(object sender, RoutedEventArgs e) => RefreshPorts();

    private void OnSerialSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ProbeStatusText = string.Empty;
        UpdateSerialActions();
        if (!_refreshingPorts)
        {
            if (SelectedConnection is SerialConnection connection)
                AddLog($"已选择串口 {connection.Port} · {connection.BaudRate} / 8N1");
            UpdateAutomaticHandshake();
        }
    }

    private SerialConnection? SelectedConnection =>
        PortPicker.SelectedItem is string port && BaudRatePicker.SelectedItem is int baudRate
            ? new SerialConnection(port, baudRate)
            : null;

    private readonly record struct SerialConnection(string Port, int BaudRate);

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshUpgradeTarget();
        if (PlanGrid.SelectedItem is PlanRow { Module: not null })
            UpdateAutomaticHandshake();
    }

    private void UpdateAutomaticHandshake()
    {
        if (_cancellation is not null || _closeWhenIdle)
            return;

        if (F103ProbePanel.Visibility != Visibility.Visible)
            return;

        SerialConnection? selected = SelectedConnection;
        if (selected == _handshakeConnection)
        {
            if (AutoDetectCheck.IsChecked == true && selected is SerialConnection connection &&
                !_bootloaderLocked && _handshakeCancellation is null &&
                _device is F103DetectedDevice device && DirectModule is not null && PlanGrid.SelectedIndex == 0)
                _ = CaptureSelectedTarget(connection, device);
            return;
        }

        CancelAutomaticHandshake();
        _handshakeConnection = selected;
        _bootloaderLocked = false;
        ShowInstrument(null);
        if (selected is SerialConnection newConnection && AutoDetectCheck.IsChecked == true)
            _ = CaptureSelectedTarget(newConnection);
    }

    private async Task CaptureSelectedTarget(SerialConnection connection, F103DetectedDevice? target = null)
    {
        using var cancellation = new CancellationTokenSource();
        _handshakeCancellation = cancellation;
        CancelButton.IsEnabled = true;
        string serial = $"{connection.Port} · {connection.BaudRate} / 8N1";
        HandshakeStatusText = target is null ? $"正在识别仪器 · {serial}" : $"自动握手中 · {serial} · 模块 {target.NodeId}";
        AddLog(HandshakeStatusText);
        try
        {
            await _serialAccess.WaitAsync(cancellation.Token);
            try
            {
                F103DetectedDevice device = await Task.Run(() =>
                {
                    if (target is null)
                        return F103SerialProbe.DiscoverDevice(connection.Port, cancellation.Token, connection.BaudRate);

                    F103DeviceIdentity boot = F103SerialProbe.CaptureBootloader(
                        connection.Port, target.Board, target.NodeId, cancellation.Token, target.Uid, connection.BaudRate);
                    return target with { InBootloader = true, BootInfo = boot.BootInfo, AppVersion = null };
                });
                if (_handshakeCancellation != cancellation)
                    return;

                _bootloaderLocked = device.InBootloader;
                ShowInstrument(device);
                HandshakeStatusText = device.InBootloader
                    ? "Bootloader 已锁定"
                    : "APP 已识别，选择模块或固件后可进入升级。";
                AddLog($"{InstrumentTitle.Text} · 模块 {device.NodeId} · {HandshakeStatusText}", "OK");
                if (device.BootInfo is F103BootInfo info)
                    AddLog(info.ToString());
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
            {
                HandshakeStatusText = $"自动握手暂停 · {error.Message}";
                AddLog(HandshakeStatusText, "WARN");
            }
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
            _cancellation is null && SelectedConnection is not null;
        WaitButton.IsEnabled = PingButton.IsEnabled = ProbeButton.IsEnabled = InfoButton.IsEnabled = available;
        AdvancedButton.IsEnabled = available;
        FirmwareFolderButton.IsEnabled = available && _instrument is not null;
        SelectImageButton.IsEnabled = available && _instrument is not null &&
            (DirectModule is not null || PlanGrid.SelectedItem is PlanRow { Module: not null });
        StartAppButton.IsEnabled = available && DirectModule is not null;
        ImageCheckButton.IsEnabled = WriteButton.IsEnabled = UpgradeButton.IsEnabled =
            StartAppButton.IsEnabled && _rows[0].ImagePath is not null;
        RunButton.IsEnabled = _cancellation is null;
    }

    private InstrumentModule? DirectModule => _instrument?.Steps.Count == 1 ? _instrument.EntryModule : null;

    private void ShowInstrument(F103DetectedDevice? device)
    {
        bool sameDevice = device is not null && _device is not null && device.Board == _device.Board &&
            device.NodeId == _device.NodeId && device.Uid == _device.Uid;
        _device = device;
        _appStartAcknowledged = false;
        InstrumentUpgradeProfile? instrument = device is null ? null : InstrumentUpgradeProfile.FindByEntryBoard(device.Board);
        string? model = instrument?.Model;
        _instrument = instrument is not null && instrument.EntryModule.Address == device?.NodeId ? instrument : null;
        ModeLabel.Text = model ?? "串口识别";
        InstrumentTitle.Text = model ?? device?.Board.GetDisplayName() ?? "未识别仪器";
        InstrumentDetails.Text = device is null
            ? "选择串口后自动识别。旧版 APP 运行时可按复位键。"
            : $"底板 {(ushort)device.Board} · 模块 {device.NodeId}";
        InstrumentDetails.Text += device is not null && _instrument is null ? "\n该设备暂无可用的升级模块清单。" : "";
        FirmwareFolderButton.Visibility = _instrument is null ? Visibility.Collapsed : Visibility.Visible;

        if (!sameDevice)
        {
            _rows.Clear();
            _rowIndexes.Clear();
            if (_instrument is not null)
            {
                foreach (InstrumentUpgradeStep step in _instrument.Steps)
                {
                    _rowIndexes.Add(step.Step.Node.Id, _rows.Count);
                    _rows.Add(new PlanRow(_rows.Count + 1, $"{step.Module.Board.GetDisplayName()} · {step.Module.Address}",
                        step.Step.Node.Chip, step.Step.Node.Link, "待执行", string.Empty, step.Module,
                        VersionLabel: step.Module.Address == device?.NodeId
                            ? device.BootInfo?.BootloaderVersion.ToString() ?? "—"
                            : "—"));
                }
            }
            HandshakeStatusText = string.Empty;
            ProbeStatusText = string.Empty;
            RunProgress.Maximum = Math.Max(1, _rows.Count);
            RunProgress.Value = 0;
            RunStatusText = "等待开始";
            ElapsedLabel.Text = string.Empty;
            SetWorkflowStep(1);
            ResetDashboard();
        }
        else if (device?.BootInfo is F103BootInfo info)
        {
            UpdateReportedBootVersion(device.NodeId, info);
        }
        NodeCount.Text = $"{_rows.Count} 个模块";
        RefreshFirmwareSummary();
        RefreshDeviceDetails(device);
        UpdateSerialActions();
    }

    private void UpdateReportedBootVersion(ushort address, F103BootInfo info)
    {
        for (int index = 0; index < _rows.Count; index++)
        {
            if (_rows[index].Module?.Address == address)
                _rows[index] = _rows[index] with { VersionLabel = info.BootloaderVersion.ToString() };
        }
    }

    private async void OnWaitForBootloader(object sender, RoutedEventArgs e) =>
        await RunSerialAction("等待 F103 Bootloader · 请在 30 秒内按下设备复位键",
            (connection, token, _) => $"已进入 Bootloader · {F103SerialProbe.WaitForBootloader(connection.Port, token, connection.BaudRate)}",
            canCancel: true);

    private async void OnPingF103(object sender, RoutedEventArgs e) =>
        await RunSerialAction("正在检测串口…",
            (connection, _, _) => $"串口通信成功 · {F103SerialProbe.ReadInfo(connection.Port, connection.BaudRate)}");

    private void OnIdentifyF103(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null || SelectedConnection is not SerialConnection connection)
            return;
        AdvancedPopup.IsOpen = false;
        CancelAutomaticHandshake();
        _handshakeConnection = connection;
        _ = CaptureSelectedTarget(connection);
    }

    private async void OnReadF103Info(object sender, RoutedEventArgs e)
    {
        F103DetectedDevice? target = _device;
        F103BootInfo? reported = null;
        await RunSerialAction("正在读取设备…",
            (connection, _, _) => (reported = F103SerialProbe.ReadInfo(connection.Port, connection.BaudRate)).ToString());
        if (reported is not null && target is not null && ReferenceEquals(target, _device))
            ShowInstrument(target with { InBootloader = true, BootInfo = reported, AppVersion = null });
    }

    private void OnChooseImage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PlanRow { Module: not null } row })
            return;

        ChooseRowImage(row);
    }

    private void OnChooseWorkflowImage(object sender, RoutedEventArgs e)
    {
        if (PlanGrid.SelectedItem is PlanRow { Module: not null } selected)
            ChooseRowImage(selected);
        else if (DirectModule is not null && _rows.Count == 1)
            ChooseRowImage(_rows[0]);
    }

    private void ChooseRowImage(PlanRow row)
    {
        if (row.Module is not InstrumentModule module)
            return;

        string? uid = _device?.Uid;
        var dialog = new OpenFileDialog
        {
            Title = $"选择 {module.Board.GetDisplayName()} 固件",
            Filter = "BIN 镜像 (*.bin)|*.bin",
            CheckFileExists = true,
            FileName = module.FirmwareName
        };
        if (dialog.ShowDialog(this) != true || _device?.Uid != uid)
            return;

        if (!_rowIndexes.TryGetValue(module.NodeId, out int index) || _rows[index].Module != module)
            return;

        _rows[index] = _rows[index] with
        {
            ImagePath = dialog.FileName, Status = "待执行", Message = string.Empty, Percent = 0, TargetVersion = null
        };
        PlanGrid.SelectedIndex = index;
        ProbeStatusText = $"已选择 {Path.GetFileName(dialog.FileName)}";
        AddLog(ProbeStatusText);
        ResetUpgradeSummary();
        RefreshFirmwareSummary();
        SetWorkflowStep(2);
        UpdateSerialActions();
    }

    private void OnChooseFirmwareFolder(object sender, RoutedEventArgs e)
    {
        InstrumentUpgradeProfile? instrument = _instrument;
        if (instrument is null)
            return;

        string? uid = _device?.Uid;
        var dialog = new OpenFolderDialog { Title = $"选择 {instrument.Model} 固件目录" };
        if (dialog.ShowDialog(this) != true || !ReferenceEquals(instrument, _instrument) || _device?.Uid != uid)
            return;

        IReadOnlyDictionary<string, string> files = instrument.FindFirmwareFiles(dialog.FolderName);
        foreach (InstrumentUpgradeStep step in instrument.Steps)
        {
            int index = _rowIndexes[step.Module.NodeId];
            _rows[index] = _rows[index] with
            {
                ImagePath = files.GetValueOrDefault(step.Module.NodeId),
                Status = "待执行",
                Message = string.Empty,
                Percent = 0,
                TargetVersion = null
            };
        }
        ProbeStatusText = $"已匹配 {files.Count}/{instrument.Steps.Count} 个固件";
        AddLog($"{ProbeStatusText} · {dialog.FolderName}");
        ResetUpgradeSummary();
        RefreshFirmwareSummary();
        SetWorkflowStep(files.Count == instrument.Steps.Count ? 2 : 1);
        if (DirectModule is InstrumentModule module && files.ContainsKey(module.NodeId))
            PlanGrid.SelectedIndex = 0;
        UpdateSerialActions();
    }

    private async void OnCheckImage(object sender, RoutedEventArgs e)
    {
        if (DirectModule is not InstrumentModule module || _device is not F103DetectedDevice device ||
            _rows[0].ImagePath is not string path)
            return;

        await RunSerialAction("正在预检镜像…",
            (connection, _, _) => F103SerialProbe.CheckImage(
                connection.Port, module.Board, path, module.Address, device.Uid, connection.BaudRate).ToString(),
            validatesImage: true);
    }

    private void ResetUpgradeSummary()
    {
        RunProgress.Value = 0;
        RunStatusText = "等待开始";
        ElapsedLabel.Text = string.Empty;
        ResetDashboard();
    }

    private async void OnStartApp(object sender, RoutedEventArgs e)
    {
        if (DirectModule is not InstrumentModule module || _device is not F103DetectedDevice device)
            return;

        await RunSerialAction("正在请求启动 APP…", (connection, token, _, acknowledged) =>
        {
            F103AppLaunchResult result = F103SerialProbe.RunAppAndConfirm(connection.Port, module.Board, module.Address,
                device.Uid, token, acknowledged, connection.BaudRate);
            return new SerialOutcome($"{result.Summary}\n镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}",
                result);
        }, canCancel: true, suppressHandshakeAfter: true);
    }

    private async void OnWriteImage(object sender, RoutedEventArgs e) => await RunUpgrade(runAfterWrite: false);

    private async void OnUpgradeImage(object sender, RoutedEventArgs e) => await RunUpgrade(runAfterWrite: true);

    private Task RunUpgrade(bool runAfterWrite)
    {
        if (DirectModule is not InstrumentModule module || _device is not F103DetectedDevice device ||
            _rows[0].ImagePath is not string path)
            return Task.CompletedTask;

        string name = Path.GetFileName(path);
        return RunSerialAction($"等待设备 · {name} · 旧版 APP 如未响应可按复位键", (connection, token, progress, acknowledged) =>
        {
            F103ImageCheckResult result = F103SerialProbe.UpgradeImage(connection.Port, module.Board, path, runAfterWrite,
                progress, token, module.Address, device.Uid, acknowledged, connection.BaudRate);
            string next = result.AppLaunch?.Summary ?? "可点击「启动 APP」。";
            return new SerialOutcome($"Flash 回读校验通过 · {next}\n{result.Device}\n" +
                $"镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}",
                result.AppLaunch, result.Device.BootInfo);
        }, canCancel: true, isUpgrade: true, suppressHandshakeAfter: true);
    }

    private Task RunSerialAction(string openingStatus,
        Func<SerialConnection, CancellationToken, Action<uint, uint>, string> action, bool canCancel = false,
        bool validatesImage = false) =>
        RunSerialAction(openingStatus, (connection, token, progress, _) => new SerialOutcome(action(connection, token, progress)),
            canCancel: canCancel, validatesImage: validatesImage);

    private async Task RunSerialAction(string openingStatus,
        Func<SerialConnection, CancellationToken, Action<uint, uint>, Action, SerialOutcome> action, bool canCancel = false,
        bool isUpgrade = false, bool suppressHandshakeAfter = false, bool validatesImage = false)
    {
        if (_cancellation is not null || F103ProbePanel.Visibility != Visibility.Visible ||
            SelectedConnection is not SerialConnection connection)
            return;

        using var cancellation = new CancellationTokenSource();
        bool wasHandshaking = CancelAutomaticHandshake();
        BeginOperation(cancellation, canCancel);
        if (wasHandshaking || suppressHandshakeAfter)
            HandshakeStatusText = "自动握手已暂停，串口由当前操作使用。";
        ProbeStatusText = openingStatus;
        AddLog(openingStatus);
        var clock = Stopwatch.StartNew();
        int nextLogPercent = 0;
        if (isUpgrade || validatesImage)
            SetWorkflowStep(2);
        if (isUpgrade)
        {
            ElapsedLabel.Text = string.Empty;
            RunProgress.Maximum = 100;
            RunProgress.Value = 0;
            StartDashboardClock(clock);
            SetDashboardStatus("升级中");
            SetUpgradeStatus("等待设备", openingStatus, 0);
        }

        IProgress<(uint Written, uint Total)> progress = new Progress<(uint Written, uint Total)>(value =>
        {
            if (_cancellation != cancellation || !isUpgrade || cancellation.IsCancellationRequested)
                return;

            if (value.Total == 0)
                return;
            RunProgress.Value = 100.0 * value.Written / value.Total;
            int percent = (int)RunProgress.Value;
            SetWorkflowStep(3);
            bool writeFinished = value.Written == value.Total;
            string message = writeFinished
                ? "已发送全部数据 · 等待设备回读校验和应答"
                : $"已写入 {value.Written:N0} / {value.Total:N0} 字节";
            ProbeStatusText = message;
            SetUpgradeStatus(writeFinished ? "校验中" : "写入中", message, percent);
            if (percent >= nextLogPercent)
            {
                AddLog(message);
                nextLogPercent = (percent / 25 + 1) * 25;
            }
        });
        IProgress<string> launchStatus = new Progress<string>(message =>
        {
            if (_cancellation != cancellation)
                return;

            ProbeStatusText = message;
            AddLog(message);
            _appStartAcknowledged = true;
            if (_device is F103DetectedDevice device)
                _device = device with { AppVersion = null };
            RefreshDeviceDetails(_device);
            if (isUpgrade)
            {
                SetWorkflowStep(4);
                RunProgress.Value = RunProgress.Maximum;
                SetUpgradeStatus("待确认", message, 100);
                SetDashboardStatus("待确认");
            }
        });

        try
        {
            await _serialAccess.WaitAsync(cancellation.Token);
            SerialOutcome outcome;
            try
            {
                outcome = await Task.Run(() => action(connection, cancellation.Token,
                    (written, total) => progress.Report((written, total)),
                    () => launchStatus.Report("RUN_APP 已应答 · 正在读取同一设备的 APP 版本")));
            }
            finally
            {
                _serialAccess.Release();
            }
            ProbeStatusText = outcome.Message.Split('\n', 2)[0];
            string status = ApplyAppOutcome(outcome);
            AddLog(outcome.Message, status == "待确认" ? "WARN" : status == "失败" ? "ERROR" : "OK");
            if (validatesImage)
                SetWorkflowStep(3);
            if (isUpgrade || (outcome.Launch is not null && _rows.Count == 1 &&
                _rows[0].Status is ("已写入" or "待确认")))
            {
                RunProgress.Value = RunProgress.Maximum;
                string moduleStatus = outcome.Launch is null ? "已写入" : status;
                if (outcome.Launch?.ExpectedVersion is Version expectedVersion)
                    _rows[0] = _rows[0] with { TargetVersion = expectedVersion };
                SetUpgradeStatus(moduleStatus, ProbeStatusText, 100);
                SetDashboardStatus(status == "已运行" ? "升级成功" : status == "失败" ? "升级失败" : moduleStatus);
                SetWorkflowStep(4, completed: status == "已运行", failed: status == "失败");
                RefreshUpgradeTarget();
            }
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
        {
            ProbeStatusText = $"已取消 · {error.Message}";
            AddLog(ProbeStatusText, "WARN");
            if (isUpgrade)
            {
                SetUpgradeStatus("已取消", ProbeStatusText);
                SetDashboardStatus("已取消");
            }
        }
        catch (Exception error) when (IsSerialError(error))
        {
            ProbeStatusText = error.Message;
            AddLog(ProbeStatusText, "ERROR");
            if (isUpgrade)
            {
                SetUpgradeStatus("失败", error.Message);
                SetDashboardStatus("升级失败");
            }
            if (isUpgrade || validatesImage)
                SetWorkflowStep(_workflowStep, failed: true);
        }
        finally
        {
            if (isUpgrade)
            {
                StopDashboardClock();
                ElapsedLabel.Text = $"本次耗时 {clock.Elapsed.TotalSeconds:F1} s";
            }
            if (suppressHandshakeAfter)
            {
                // Do not recapture an APP that was just asked to start.
                PlanGrid.SelectedIndex = -1;
                _bootloaderLocked = false;
            }
            FinishOperation();
            if (suppressHandshakeAfter && !_closeWhenIdle)
                HandshakeStatusText = "自动握手已暂停。开始下一次升级时，请重新选择模块或镜像。";
            else if (wasHandshaking && !_closeWhenIdle)
            {
                if (_device is null)
                    _handshakeConnection = null;
                UpdateAutomaticHandshake();
            }
        }
    }

    private string ApplyAppOutcome(SerialOutcome outcome)
    {
        if (_device is F103DetectedDevice device)
        {
            if (outcome.BootInfo is F103BootInfo boot)
            {
                device = device with { BootInfo = boot, InBootloader = true, AppVersion = null };
                UpdateReportedBootVersion(device.NodeId, boot);
            }
            if (outcome.Launch is F103AppLaunchResult launch)
            {
                _appStartAcknowledged = launch.AppVersion is null;
                device = device with { InBootloader = false, AppVersion = launch.AppVersion };
            }
            else if (outcome.BootInfo is not null)
                _appStartAcknowledged = false;

            _device = device;
            RefreshDeviceDetails(device);
        }

        return outcome.Launch?.Status switch
        {
            F103AppStatus.Running or F103AppStatus.VersionMatched => "已运行",
            F103AppStatus.Unconfirmed => "待确认",
            F103AppStatus.VersionMismatch or F103AppStatus.IdentityMismatch => "失败",
            _ => "成功"
        };
    }

    private static bool IsSerialError(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or InvalidOperationException or PlatformNotSupportedException;

    private void SetUpgradeStatus(string status, string message, int? percent = null)
    {
        _rows[0] = _rows[0] with { Status = status, Message = message, Percent = percent ?? _rows[0].Percent };
        RunStatusText = message;
    }

    private void BeginOperation(CancellationTokenSource cancellation, bool canCancel)
    {
        AdvancedPopup.IsOpen = false;
        _cancellation = cancellation;
        RunButton.IsEnabled = ProfilePicker.IsEnabled = SerialPortPanel.IsEnabled = F103ProbePanel.IsEnabled = false;
        AutoDetectCheck.IsEnabled = false;
        PlanGrid.IsEnabled = false;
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
        AutoDetectCheck.IsEnabled = true;
        PlanGrid.IsEnabled = true;
        CancelButton.IsEnabled = false;
        UpdateSerialActions();
    }

    private void RefreshPorts()
    {
        string? selectedPort = PortPicker.SelectedItem as string;
        ProbeStatusText = string.Empty;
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
            AddLog(PortStatus.Text);
        }
        catch (Exception error) when (error is Win32Exception or PlatformNotSupportedException)
        {
            PortPicker.ItemsSource = null;
            PortPicker.IsEnabled = false;
            PortStatus.Text = $"无法读取串口列表：{error.Message}";
            AddLog(PortStatus.Text, "ERROR");
        }
        finally
        {
            _refreshingPorts = false;
            UpdateAutomaticHandshake();
            RefreshConnectionStatus(_device);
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
        RunStatusText = "等待开始";
        ResetDashboard();
        ElapsedLabel.Text = string.Empty;
        RefreshUpgradeTarget();
    }

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (ProfilePicker.SelectedItem is not ProductTopologyChoice choice || _cancellation is not null)
            return;

        ProductProfile profile = choice.Topology;
        bool isInstrumentView = F103ProbePanel.Visibility == Visibility.Visible;
        bool temporaryPlan = isInstrumentView && DirectModule is null;
        bool restartDiscovery = CancelAutomaticHandshake();
        using var cancellation = new CancellationTokenSource();
        BeginOperation(cancellation, canCancel: true);
        if (isInstrumentView && !temporaryPlan)
        {
            RunProgress.Maximum = _rows.Count;
            RunProgress.Value = 0;
        }
        else
        {
            if (temporaryPlan)
                FirmwareColumn.Visibility = Visibility.Collapsed;
            LoadPlan(profile);
        }
        ProbeStatusText = string.Empty;
        RunStatusText = "正在模拟升级";
        ElapsedLabel.Text = string.Empty;
        var clock = Stopwatch.StartNew();
        StartDashboardClock(clock);
        SetDashboardStatus("模拟中");
        AddLog($"开始模拟 · {choice.Name}");

        try
        {
            var runner = new UpgradeRunner(new SimulatedUpgradeSession());
            var progress = new Progress<UpgradeUpdate>(ApplyUpdate);
            var results = await runner.RunAsync(profile, progress, cancellation.Token);
            int succeeded = results.Values.Count(status => status == UpgradeStatus.Succeeded);
            RunStatusText = cancellation.IsCancellationRequested
                ? $"已取消 · {succeeded}/{results.Count} 个模块成功"
                : $"模拟结束 · {succeeded}/{results.Count} 个模块成功";
            SetDashboardStatus(cancellation.IsCancellationRequested ? "已取消" :
                succeeded == results.Count ? "模拟完成" : "模拟失败");
            AddLog(RunStatusText);
        }
        finally
        {
            StopDashboardClock();
            ElapsedLabel.Text = $"本次耗时 {clock.Elapsed.TotalSeconds:F1} s";
            if (temporaryPlan)
            {
                _rows.Clear();
                _rowIndexes.Clear();
                NodeCount.Text = "0 个模块";
                FirmwareColumn.Visibility = Visibility.Visible;
            }
            RefreshUpgradeTarget();
            FinishOperation();
            if (restartDiscovery && !_closeWhenIdle)
            {
                if (_device is null)
                    _handshakeConnection = null;
                UpdateAutomaticHandshake();
            }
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
        _rows[index] = _rows[index] with { Status = status, Message = update.Message,
            Percent = update.Status == UpgradeStatus.Succeeded ? 100 : 0 };
        AddLog($"{update.NodeId} · {update.Message}", update.Status == UpgradeStatus.Failed ? "ERROR" : "INFO");
        if (update.Status is not (UpgradeStatus.Pending or UpgradeStatus.Running))
            RunProgress.Value += 1;
        RefreshUpgradeTarget();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        if (_cancellation is not null)
            _cancellation.Cancel();
        else if (CancelAutomaticHandshake())
        {
            PlanGrid.SelectedIndex = -1;
            HandshakeStatusText = "自动握手已取消。可点击「识别仪器」重新开始。";
            AddLog(HandshakeStatusText, "WARN");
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

    private sealed record SerialOutcome(string Message, F103AppLaunchResult? Launch = null, F103BootInfo? BootInfo = null);

    private sealed record ProductTopologyChoice(string Name, ProductProfile Topology)
    {
        public ProductTopologyChoice(string name, string topologyId)
            : this(name, ProductProfiles.All.Single(profile => profile.Id == topologyId)) { }

        public override string ToString() => Name;
    }

    private sealed record PlanRow(int Number, string Route, string Chip, string Link, string Status, string Message,
        InstrumentModule? Module = null, string? ImagePath = null, string VersionLabel = "—", int Percent = 0,
        Version? TargetVersion = null)
    {
        public string ProgressLabel => $"{Percent}%";
        public System.Windows.Media.Brush StatusInk => StatusColors.For(Status).Ink;
        public System.Windows.Media.Brush StatusSurface => StatusColors.For(Status).Surface;
        public System.Windows.Media.Brush ProgressInk => StatusColors.For(Status).Progress;
        public string FirmwareLabel => ImagePath is string path ? Path.GetFileName(path)
            : Module is not null ? $"请选择 {Module.FirmwareName}" : string.Empty;
        public string FirmwareTooltip => ImagePath ?? FirmwareLabel;
    }
}
