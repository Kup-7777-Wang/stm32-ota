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
        new("IC1000-EG（串口直连）", "ic1000-eg"),
        new("IC1000-主控板", "ic1000-host"),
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
    private readonly Dictionary<BoardType, DownstreamState> _downstream = [];
    private InstrumentUpgradeProfile? _instrument;
    private bool _bootloaderLocked;
    private bool _refreshingPorts;
    private bool _replacingRow;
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
        _downstream.Clear();

        ProductProfile profile = choice.Topology;
        bool usesSerial = profile.Root.Link is "串口" or "RS485";
        bool isF103 = profile.Id == "f103";
        bool canUpgradeSerial = isF103 || IsF107Host || IsEgDirect;
        SerialPortPanel.Visibility = usesSerial ? Visibility.Visible : Visibility.Collapsed;
        F103ProbePanel.Visibility = canUpgradeSerial ? Visibility.Visible : Visibility.Collapsed;
        BaudRatePanel.Visibility = F103ProbePanel.Visibility;
        bool fixedBaud = IsF107Host;
        BaudRatePicker.Visibility = fixedBaud ? Visibility.Collapsed : Visibility.Visible;
        FixedBaudRate.Visibility = fixedBaud ? Visibility.Visible : Visibility.Collapsed;
        FixedBaudLabel.Text = F103SerialProbe.DefaultBaudRate.ToString();
        FirmwareColumn.Visibility = F103ProbePanel.Visibility;
        VersionColumn.Visibility = FirmwareColumn.Visibility;
        AutoDetectCheck.Visibility = FirmwareColumn.Visibility;
        RouteColumn.Header = isF103 ? "模块" : "节点路径";
        RouteColumn.Width = new DataGridLength(IsF107Host ? 24 : 17, DataGridLengthUnitType.Star);
        FirmwareColumn.Width = new DataGridLength(IsF107Host ? 17 : 19, DataGridLengthUnitType.Star);
        PlanTitle.Text = canUpgradeSerial ? "仪器模块与固件" : "升级顺序";
        if (canUpgradeSerial)
            ShowInstrument(null);
        else
        {
            _device = null;
            _instrument = null;
            ProbeStatusText = string.Empty;
            HandshakeStatusText = string.Empty;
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

    private bool IsF107Host => ProfilePicker.SelectedItem is ProductTopologyChoice { Topology.Id: "ic1000-host" };
    private bool IsEgDirect => ProfilePicker.SelectedItem is ProductTopologyChoice { Topology.Id: "ic1000-eg" };

    private OtaChip SelectedChip => IsF107Host || IsEgDirect ? OtaChip.STM32F107 : OtaChip.STM32F103;

    private SerialConnection? SelectedConnection
    {
        get
        {
            if (PortPicker.SelectedItem is not string port)
                return null;
            if (IsF107Host)
                return new SerialConnection(port, F103SerialProbe.DefaultBaudRate);
            return BaudRatePicker.SelectedItem is int rate ? new SerialConnection(port, rate) : null;
        }
    }

    private readonly record struct SerialConnection(string Port, int BaudRate);

    private bool IsDownstream(PlanRow? row) => IsF107Host &&
        row?.Module?.Board is BoardType.Ic1000HighPressurePump or BoardType.Ic1000Generator;

    private string AddressedName(PlanRow? row) =>
        IsEgDirect || row?.Module?.Board == BoardType.Ic1000Generator ? "EG" : "高压泵";

    private PlanRow? SelectedUpgradeRow => PlanGrid.SelectedItem is PlanRow selected
        ? selected.Module is not null ? selected : null
        : DirectRow;

    private DownstreamState? DownstreamFor(PlanRow? row) =>
        row?.Module is InstrumentModule module ? _downstream.GetValueOrDefault(module.Board) : null;

    private F103DetectedDevice? DeviceFor(PlanRow? row) =>
        row?.Module is null ? null : IsDownstream(row) ? DownstreamFor(row)?.Device : _device;

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_replacingRow)
            return;

        RefreshActiveDevice();
        UpdateSerialActions();
        if (IsF107Host && _cancellation is null && SelectedUpgradeRow is PlanRow target)
        {
            ResetUpgradeSummary();
            ProbeStatusText = target.Message;
            RunProgress.Maximum = 100;
            RunProgress.Value = target.Percent;
            if (target.Status is "已运行" or "失败" or "待确认" or "已取消" or "已写入")
                SetDashboardStatus(target.Status);
            SetWorkflowStep(target.Percent == 100 ? 4 : target.ImagePath is null ? 1 : 2,
                completed: target.Status == "已运行", failed: target.Status == "失败");
        }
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
            if (AutoDetectCheck.IsChecked != true || selected is not SerialConnection connection ||
                _handshakeCancellation is not null)
                return;

            PlanRow? row = SelectedUpgradeRow;
            if (IsDownstream(row) && row?.Module is InstrumentModule module)
            {
                if (DownstreamFor(row) is null)
                    _ = IdentifyThroughHost(module);
            }
            else if (!IsEgDirect && !_bootloaderLocked && _device is F103DetectedDevice device &&
                DirectRowIndex >= 0 && PlanGrid.SelectedIndex == DirectRowIndex)
            {
                _ = CaptureSelectedTarget(connection, device);
            }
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
        OtaChip chip = SelectedChip;
        bool egDirect = IsEgDirect;
        bool mainBoard = IsF107Host;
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
                    if (egDirect)
                        return F103SerialProbe.DiscoverEgDirect(connection.Port, connection.BaudRate, cancellation.Token);

                    if (target is null)
                        return F103SerialProbe.DiscoverDevice(connection.Port, cancellation.Token, connection.BaudRate, chip);

                    F103DeviceIdentity boot = F103SerialProbe.CaptureBootloader(
                        connection.Port, target.Board, target.NodeId, cancellation.Token, target.Uid, connection.BaudRate);
                    return target with { InBootloader = true, BootInfo = boot.BootInfo, AppVersion = null };
                });
                if (_handshakeCancellation != cancellation)
                    return;

                if (mainBoard)
                {
                    InstrumentModule expected = InstrumentUpgradeProfile.FindByEntryBoard(BoardType.Ic1000Host)!.EntryModule;
                    if (device.Board != expected.Board || device.NodeId != expected.Address)
                        throw new InvalidDataException($"主控板身份不匹配 · 预期底板 {(ushort)expected.Board}、节点 {expected.Address}，" +
                            $"收到底板 {(ushort)device.Board}、节点 {device.NodeId}。");
                }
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
        PlanRow? row = SelectedUpgradeRow;
        bool oneClickOnly = IsDownstream(row) || IsEgDirect;
        bool available = F103ProbePanel.Visibility == Visibility.Visible &&
            _cancellation is null && SelectedConnection is not null;
        WaitButton.IsEnabled = PingButton.IsEnabled = InfoButton.IsEnabled = available && !oneClickOnly;
        WaitButton.Visibility = PingButton.Visibility = InfoButton.Visibility = ImageCheckButton.Visibility =
            WriteButton.Visibility = StartAppButton.Visibility = oneClickOnly ? Visibility.Collapsed : Visibility.Visible;
        ProbeButton.IsEnabled = available;
        ProbeButton.Content = oneClickOnly ? AddressedName(row) == "EG" ? "识别 EG" : "识别泵板" : "识别仪器";
        AdvancedButton.IsEnabled = available;
        FirmwareFolderButton.IsEnabled = available && _instrument is not null;
        SelectImageButton.IsEnabled = available && row is not null;
        StartAppButton.IsEnabled = available && !oneClickOnly && row is not null;
        UpgradeButton.IsEnabled = available && row?.ImagePath is not null && DeviceFor(row) is not null;
        ImageCheckButton.IsEnabled = WriteButton.IsEnabled = StartAppButton.IsEnabled && UpgradeButton.IsEnabled;
        UpgradeButton.Content = oneClickOnly ? $"升级{AddressedName(row)}" : IsF107Host ? "升级主控板" : "一键升级";
        DashboardProgressLabel.Text = oneClickOnly ? $"{AddressedName(row)}升级进度" : IsF107Host ? "主控板升级进度" : "总体升级进度";
        RunButton.IsEnabled = _cancellation is null && (!IsF107Host || _device is null);
    }

    private InstrumentModule? DirectModule => _instrument?.EntryModule;

    private int DirectRowIndex => DirectModule is InstrumentModule module ? _rowIndexes.GetValueOrDefault(module.NodeId, -1) : -1;

    private PlanRow? DirectRow
    {
        get
        {
            int index = DirectRowIndex;
            return index >= 0 && index < _rows.Count ? _rows[index] : null;
        }
    }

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
        FirmwareFolderButton.Visibility = _instrument is null ? Visibility.Collapsed : Visibility.Visible;

        if (!sameDevice)
        {
            _downstream.Clear();
            if (IsF107Host && ProfilePicker.SelectedItem is ProductTopologyChoice choice)
            {
                PopulatePlan(choice.Topology, _instrument, device, showDeviceSupport: true);
            }
            else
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
        RefreshActiveDevice();
        UpdateSerialActions();
    }

    private void UpdateReportedBootVersion(ushort address, F103BootInfo info)
    {
        for (int index = 0; index < _rows.Count; index++)
        {
            if (_rows[index].Module?.Address == address)
                ReplaceRow(index, _rows[index] with { VersionLabel = info.BootloaderVersion.ToString() });
        }
    }

    private async void OnWaitForBootloader(object sender, RoutedEventArgs e)
    {
        OtaChip chip = SelectedChip;
        await RunSerialAction($"等待 {chip} Bootloader · 请在 30 秒内按下设备复位键",
            (connection, token, _) => $"已进入 Bootloader · {F103SerialProbe.WaitForBootloader(connection.Port, token, connection.BaudRate, chip)}",
            canCancel: true);
    }

    private async void OnPingF103(object sender, RoutedEventArgs e)
    {
        OtaChip chip = SelectedChip;
        await RunSerialAction("正在检测串口…",
            (connection, _, _) => $"串口通信成功 · {F103SerialProbe.ReadInfo(connection.Port, connection.BaudRate, chip)}");
    }

    private void OnIdentifyF103(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null || SelectedConnection is not SerialConnection connection)
            return;
        AdvancedPopup.IsOpen = false;
        PlanRow? row = SelectedUpgradeRow;
        if (IsDownstream(row) && row?.Module is InstrumentModule module)
        {
            _ = IdentifyThroughHost(module);
            return;
        }
        CancelAutomaticHandshake();
        _handshakeConnection = connection;
        _ = CaptureSelectedTarget(connection);
    }

    private Task IdentifyThroughHost(InstrumentModule module) =>
        RunSerialAction($"正在锁定主控板 Bootloader 并识别{AddressedName(SelectedUpgradeRow)}…", (connection, token, _, _) =>
        {
            F103DetectedDevice device = module.Board == BoardType.Ic1000Generator
                ? F103SerialProbe.DiscoverEgViaHost(connection.Port, token)
                : F103SerialProbe.DiscoverPumpViaHost(connection.Port, token);
            string mode = device.InBootloader ? $"Bootloader {device.BootInfo?.BootloaderVersion}" : $"APP {device.AppVersion}";
            return new SerialOutcome(
                $"已识别{device.Board.GetDisplayName()} · 底板 {(ushort)device.Board} · 节点 {device.NodeId} · {mode}\nUID {device.Uid}",
                DetectedDevice: device);
        }, canCancel: true, viaHost: true);

    private async void OnReadF103Info(object sender, RoutedEventArgs e)
    {
        F103DetectedDevice? target = _device;
        F103BootInfo? reported = null;
        OtaChip chip = SelectedChip;
        await RunSerialAction("正在读取设备…",
            (connection, _, _) => (reported = F103SerialProbe.ReadInfo(connection.Port, connection.BaudRate, chip)).ToString());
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
        else if (PlanGrid.SelectedItem is null && DirectRow is PlanRow row)
            ChooseRowImage(row);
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

        ReplaceRow(index, _rows[index] with
        {
            ImagePath = dialog.FileName, Status = "待执行", Message = string.Empty, Percent = 0, TargetVersion = null
        });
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
            ReplaceRow(index, _rows[index] with
            {
                ImagePath = files.GetValueOrDefault(step.Module.NodeId),
                Status = "待执行",
                Message = string.Empty,
                Percent = 0,
                TargetVersion = null
            });
        }
        ProbeStatusText = $"已匹配 {files.Count}/{instrument.Steps.Count} 个固件";
        AddLog($"{ProbeStatusText} · {dialog.FolderName}");
        ResetUpgradeSummary();
        if (PlanGrid.SelectedItem is null)
        {
            if (DirectModule is InstrumentModule module && files.ContainsKey(module.NodeId))
                PlanGrid.SelectedIndex = DirectRowIndex;
            else if (files.Count == 1)
                PlanGrid.SelectedIndex = _rowIndexes[files.Keys.Single()];
        }
        RefreshFirmwareSummary();
        SetWorkflowStep(SelectedUpgradeRow?.ImagePath is not null ? 2 : 1);
        UpdateSerialActions();
    }

    private async void OnCheckImage(object sender, RoutedEventArgs e)
    {
        if (DirectModule is not InstrumentModule module || _device is not F103DetectedDevice device ||
            DirectRow?.ImagePath is not string path)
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
        PlanRow? row = SelectedUpgradeRow;
        bool viaHost = IsDownstream(row);
        bool egDirect = IsEgDirect;
        if (row is not { Module: InstrumentModule module, ImagePath: string path } ||
            DeviceFor(row) is not F103DetectedDevice device || ((viaHost || egDirect) && !runAfterWrite))
            return Task.CompletedTask;

        string name = Path.GetFileName(path);
        string opening = viaHost ? $"经主控板升级{AddressedName(row)} · {name} · 节点 {module.Address}"
            : egDirect ? $"串口直连升级 EG · {name} · 节点 {module.Address}"
            : $"等待设备 · {name} · 旧版 APP 如未响应可按复位键";
        return RunSerialAction(opening, (connection, token, progress, acknowledged) =>
        {
            F103ImageCheckResult result = (viaHost, egDirect, module.Board) switch
            {
                (true, _, BoardType.Ic1000Generator) =>
                    F103SerialProbe.UpgradeEgViaHost(connection.Port, path, progress, token, device.Uid, acknowledged),
                (true, _, _) =>
                    F103SerialProbe.UpgradePumpViaHost(connection.Port, path, progress, token, device.Uid, acknowledged),
                (_, true, _) =>
                    F103SerialProbe.UpgradeEgDirect(connection.Port, path, connection.BaudRate,
                        progress, token, device.Uid, acknowledged),
                _ => F103SerialProbe.UpgradeImage(connection.Port, module.Board, path, runAfterWrite,
                    progress, token, module.Address, device.Uid, acknowledged, connection.BaudRate)
            };
            string next = result.AppLaunch?.Summary ?? "可点击「启动 APP」。";
            return new SerialOutcome($"Flash 回读校验通过 · {next}\n{result.Device}\n" +
                $"镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}",
                result.AppLaunch, result.Device.BootInfo);
        }, canCancel: true, isUpgrade: true, suppressHandshakeAfter: true, viaHost: viaHost);
    }

    private Task RunSerialAction(string openingStatus,
        Func<SerialConnection, CancellationToken, Action<uint, uint>, string> action, bool canCancel = false,
        bool validatesImage = false) =>
        RunSerialAction(openingStatus, (connection, token, progress, _) => new SerialOutcome(action(connection, token, progress)),
            canCancel: canCancel, validatesImage: validatesImage);

    private async Task RunSerialAction(string openingStatus,
        Func<SerialConnection, CancellationToken, Action<uint, uint>, Action, SerialOutcome> action, bool canCancel = false,
        bool isUpgrade = false, bool suppressHandshakeAfter = false, bool validatesImage = false, bool viaHost = false)
    {
        if (_cancellation is not null || F103ProbePanel.Visibility != Visibility.Visible ||
            SelectedConnection is not SerialConnection connection)
            return;

        PlanRow? row = viaHost ? SelectedUpgradeRow : DirectRow;
        int rowIndex = row?.Module is InstrumentModule module ? _rowIndexes.GetValueOrDefault(module.NodeId, -1) : -1;
        F103DetectedDevice? gateway = viaHost ? _device : null;
        if ((isUpgrade && rowIndex < 0) || (viaHost && (!IsDownstream(row) || gateway is null)))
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
            SetUpgradeStatus(rowIndex, "等待设备", openingStatus, 0);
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
            SetUpgradeStatus(rowIndex, writeFinished ? "校验中" : "写入中", message, percent);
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
            if (DeviceFor(row) is F103DetectedDevice device)
                SetOperationDevice(device with { AppVersion = null }, viaHost, appStartAcknowledged: true);
            if (isUpgrade)
            {
                SetWorkflowStep(4);
                RunProgress.Value = RunProgress.Maximum;
                SetUpgradeStatus(rowIndex, "待确认", message, 100);
                SetDashboardStatus("待确认");
            }
        });

        try
        {
            await _serialAccess.WaitAsync(cancellation.Token);
            SerialOutcome outcome;
            F103DeviceIdentity? gatewayBoot = null;
            try
            {
                outcome = await Task.Run(() =>
                {
                    if (gateway is not null)
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                        wait.CancelAfter(TimeSpan.FromSeconds(30));
                        try
                        {
                            gatewayBoot = F103SerialProbe.CaptureBootloader(connection.Port, gateway.Board,
                                gateway.NodeId, wait.Token, gateway.Uid);
                        }
                        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
                        {
                            throw new IOException("30 秒内未锁定主控板 Bootloader。请检查串口或复位主控板。", error);
                        }
                    }

                    return action(connection, cancellation.Token, (written, total) => progress.Report((written, total)),
                        () => launchStatus.Report("RUN_APP 已应答 · 正在读取同一设备的 APP 版本"));
                });
            }
            finally
            {
                _serialAccess.Release();
                if (gateway is not null && gatewayBoot is not null)
                {
                    _bootloaderLocked = true;
                    UpdateReportedBootVersion(gateway.NodeId, gatewayBoot.BootInfo);
                    SetOperationDevice(gateway with { BootInfo = gatewayBoot.BootInfo, InBootloader = true, AppVersion = null },
                        viaHost: false, appStartAcknowledged: false);
                }
            }
            ProbeStatusText = outcome.Message.Split('\n', 2)[0];
            string status = ApplyAppOutcome(outcome, row, viaHost);
            AddLog(outcome.Message, status == "待确认" ? "WARN" : status == "失败" ? "ERROR" : "OK");
            if (outcome.DetectedDevice is not null && rowIndex >= 0)
            {
                PlanRow deviceRow = _rows[rowIndex];
                ReplaceRow(rowIndex, deviceRow with
                {
                    Status = deviceRow.Status is "待识别" or "离线" ? "已识别" : deviceRow.Status,
                    Message = ProbeStatusText,
                    VersionLabel = outcome.DetectedDevice.BootInfo?.BootloaderVersion.ToString() ?? deviceRow.VersionLabel
                });
            }
            if (validatesImage)
                SetWorkflowStep(3);
            if (isUpgrade || (outcome.Launch is not null && rowIndex >= 0 &&
                _rows[rowIndex].Status is ("已写入" or "待确认")))
            {
                RunProgress.Value = RunProgress.Maximum;
                string moduleStatus = outcome.Launch is null ? "已写入" : status;
                if (outcome.Launch?.ExpectedVersion is Version expectedVersion)
                    ReplaceRow(rowIndex, _rows[rowIndex] with { TargetVersion = expectedVersion });
                SetUpgradeStatus(rowIndex, moduleStatus, ProbeStatusText, 100);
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
                SetUpgradeStatus(rowIndex, "已取消", ProbeStatusText);
                SetDashboardStatus("已取消");
            }
        }
        catch (Exception error) when (IsSerialError(error))
        {
            ProbeStatusText = error.Message;
            AddLog(ProbeStatusText, "ERROR");
            if (isUpgrade)
            {
                SetUpgradeStatus(rowIndex, "失败", error.Message);
                SetDashboardStatus("升级失败");
            }
            else if (viaHost && rowIndex >= 0 && row?.Module is InstrumentModule failedModule)
            {
                _downstream.Remove(failedModule.Board);
                ReplaceRow(rowIndex, _rows[rowIndex] with { Status = "离线", Message = error.Message, VersionLabel = "—" });
                RefreshActiveDevice();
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
            if (suppressHandshakeAfter && !viaHost)
            {
                // Do not recapture an APP that was just asked to start.
                PlanGrid.SelectedIndex = -1;
                _bootloaderLocked = false;
            }
            FinishOperation();
            if (suppressHandshakeAfter && !_closeWhenIdle)
                HandshakeStatusText = viaHost ? "主控板保持在 Bootloader。" : "自动握手已暂停。开始下一次升级时，请重新选择模块或镜像。";
            else if (wasHandshaking && !_closeWhenIdle)
            {
                if (_device is null)
                    _handshakeConnection = null;
                UpdateAutomaticHandshake();
            }
        }
    }

    private void SetOperationDevice(F103DetectedDevice device, bool viaHost, bool appStartAcknowledged)
    {
        if (viaHost)
        {
            _downstream[device.Board] = new DownstreamState(device, appStartAcknowledged);
        }
        else
        {
            _device = device;
            _appStartAcknowledged = appStartAcknowledged;
        }
        RefreshActiveDevice();
    }

    private string ApplyAppOutcome(SerialOutcome outcome, PlanRow? row, bool viaHost)
    {
        if (outcome.DetectedDevice is F103DetectedDevice detected)
            SetOperationDevice(detected, viaHost: true, appStartAcknowledged: false);
        else if (outcome.Launch?.Status == F103AppStatus.IdentityMismatch && (viaHost || IsEgDirect))
        {
            if (viaHost && row?.Module is InstrumentModule module)
                _downstream.Remove(module.Board);
            else
            {
                _device = null;
                _appStartAcknowledged = false;
            }
            RefreshActiveDevice();
        }
        else if (DeviceFor(row) is F103DetectedDevice device &&
            (outcome.BootInfo is not null || outcome.Launch is not null))
        {
            if (outcome.BootInfo is F103BootInfo boot)
            {
                device = device with { BootInfo = boot, InBootloader = true, AppVersion = null };
                UpdateReportedBootVersion(device.NodeId, boot);
            }
            if (outcome.Launch is F103AppLaunchResult launch)
            {
                device = device with { InBootloader = false, AppVersion = launch.AppVersion };
            }
            SetOperationDevice(device, viaHost, appStartAcknowledged: outcome.Launch?.Status == F103AppStatus.Unconfirmed);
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

    private void SetUpgradeStatus(int rowIndex, string status, string message, int? percent = null)
    {
        PlanRow row = _rows[rowIndex];
        ReplaceRow(rowIndex, row with { Status = status, Message = message, Percent = percent ?? row.Percent });
        RunStatusText = message;
    }

    private void ReplaceRow(int index, PlanRow row)
    {
        bool selected = PlanGrid.SelectedIndex == index;
        _replacingRow = true;
        try
        {
            _rows[index] = row;
            if (selected)
                PlanGrid.SelectedIndex = index;
        }
        finally
        {
            _replacingRow = false;
        }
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

    private void PopulatePlan(ProductProfile profile, InstrumentUpgradeProfile? instrument = null,
        F103DetectedDevice? device = null, bool showDeviceSupport = false)
    {
        _rowIndexes.Clear();
        _rows.Clear();
        foreach (UpgradeStep step in UpgradePlan.Build(profile))
        {
            bool entry = step.Node.Id == profile.Root.Id;
            InstrumentModule? module = instrument?.Steps.FirstOrDefault(item => item.Module.NodeId == step.Node.Id)?.Module;
            bool downstream = showDeviceSupport && step.Node.Id is "ic1000-pump" or "ic1000-eluent";
            bool unsupported = showDeviceSupport && !entry && !downstream;
            string status = unsupported ? "待接入" : downstream || (showDeviceSupport && module is null) ? "待识别" : "待执行";
            string message = downstream ? module is not null ? $"选中此行以通过主控板识别{step.Node.Name}" : "请先识别主控板"
                : unsupported ? "等待 USART3 转发升级接入" : string.Empty;
            string version = entry && module is not null ? device?.BootInfo?.BootloaderVersion.ToString() ?? "—" : "—";
            _rowIndexes.Add(step.Node.Id, _rows.Count);
            _rows.Add(new PlanRow(_rows.Count + 1, step.Route, step.Node.Chip, step.Node.Link,
                status, message, module, VersionLabel: version));
        }
    }

    private void LoadPlan(ProductProfile profile)
    {
        PopulatePlan(profile);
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
        if (ProfilePicker.SelectedItem is not ProductTopologyChoice choice || _cancellation is not null ||
            (IsF107Host && _device is not null))
            return;

        ProductProfile profile = choice.Topology;
        bool isInstrumentView = F103ProbePanel.Visibility == Visibility.Visible;
        bool temporaryPlan = isInstrumentView && DirectModule is null && !IsF107Host;
        bool restartDiscovery = CancelAutomaticHandshake();
        using var cancellation = new CancellationTokenSource();
        BeginOperation(cancellation, canCancel: true);
        if (isInstrumentView && DirectModule is not null)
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
        DashboardProgressLabel.Text = "总体升级进度";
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

    private sealed record SerialOutcome(string Message, F103AppLaunchResult? Launch = null, F103BootInfo? BootInfo = null,
        F103DetectedDevice? DetectedDevice = null);

    private sealed record DownstreamState(F103DetectedDevice Device, bool AppStartAcknowledged);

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
        public bool CanSelectFirmware => Module is not null;
        public System.Windows.Media.Brush StatusInk => StatusColors.For(Status).Ink;
        public System.Windows.Media.Brush StatusSurface => StatusColors.For(Status).Surface;
        public System.Windows.Media.Brush ProgressInk => StatusColors.For(Status).Progress;
        public string FirmwareLabel => ImagePath is string path ? Path.GetFileName(path)
            : Module is not null ? $"请选择 {Module.FirmwareName}" : "—";
        public string FirmwareTooltip => ImagePath ?? (Module is not null ? FirmwareLabel : Message);
    }
}
