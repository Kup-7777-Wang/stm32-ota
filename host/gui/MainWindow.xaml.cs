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
        new("IC1000-主控板", "ic1000-host"),
        new("IC1000-EG（串口直连）", "ic1000-eg"),
        new("IC1000-高压泵", "f103"),
        new("IC1000-AS160进样器", "ic1000-as160"),
        new("IC2000-中位机", "f429-network")
    ];

    private readonly ObservableCollection<PlanRow> _rows = [];
    private readonly Dictionary<string, int> _rowIndexes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _serialAccess = new(1);
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _handshakeCancellation;
    private SerialConnection? _handshakeConnection;
    private F103DetectedDevice? _device;
    private readonly Dictionary<ushort, DownstreamState> _downstream = [];
    private InstrumentUpgradeProfile? _instrument;
    private bool _bootloaderLocked;
    private bool _refreshingPorts;
    private bool _replacingRow;
    private bool _closeWhenIdle;

    internal MainWindow(FirmwareLibrary library, bool importOnly)
    {
        _library = library;
        InitializeComponent();
        if (importOnly)
            AutoDetectCheck.IsChecked = false;
#if OTA_INTERNAL_TEST
        Title = App.Channel;
        ProductSubtitle.Text = "内部联调 · 示例固件仅供测试板使用";
        ProductSubtitle.Foreground = ThemeBrush("StateWarningInk");
#endif
        InitializeWorkbench();
        PlanGrid.ItemsSource = _rows;
        BaudRatePicker.ItemsSource = new[] { 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600 };
        BaudRatePicker.SelectedItem = F103SerialProbe.DefaultBaudRate;
        BaudRatePicker.SelectionChanged += OnSerialSelectionChanged;
        GatewayIp.TextChanged += OnGatewayEndpointChanged;
        GatewayPort.TextChanged += OnGatewayEndpointChanged;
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
        bool canUpgrade = isF103 || HasDownstream || IsEgDirect;
        SerialPortPanel.Visibility = usesSerial ? Visibility.Visible : Visibility.Collapsed;
        NetworkPanel.Visibility = IsIc2000 ? Visibility.Visible : Visibility.Collapsed;
        AdvancedButton.Visibility = AutoDetectCheck.Visibility = SerialPortPanel.Visibility;
        ReadDownstreamVersionsButton.Content = IsIc2000 ? "识别柱箱与版本" : "读取下游 APP 版本";
        ReadDownstreamVersionsButton.ToolTip = IsIc2000 ? "经中位机 Bootloader，通过 CAN 读取柱箱信息" : null;
        F103ProbePanel.Visibility = canUpgrade ? Visibility.Visible : Visibility.Collapsed;
        BaudRatePicker.ToolTip = HasDownstream
            ? $"设置 PC 到{GatewayName}的串口波特率。下游 {DownstreamLink} 由设备固件配置。"
            : "选择与直连设备一致的波特率";
        FirmwareColumn.Visibility = F103ProbePanel.Visibility;
        VersionColumn.Visibility = FirmwareColumn.Visibility;
        RouteColumn.Header = isF103 ? "模块" : "节点路径";
        RouteColumn.Width = new DataGridLength(HasDownstream ? 24 : 17, DataGridLengthUnitType.Star);
        FirmwareColumn.Width = new DataGridLength(HasDownstream ? 17 : 19, DataGridLengthUnitType.Star);
        PlanTitle.Text = canUpgrade ? "仪器模块与固件" : "升级顺序";
        if (canUpgrade)
            ShowInstrument(null);
        else
        {
            _device = null;
            _instrument = null;
            ProbeStatusText = string.Empty;
            HandshakeStatusText = string.Empty;
            ModeLabel.Text = "拓扑预览";
            InstrumentTitle.Text = "拓扑预览";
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
    private bool IsAs160 => ProfilePicker.SelectedItem is ProductTopologyChoice { Topology.Id: "ic1000-as160" };
    private bool IsEgDirect => ProfilePicker.SelectedItem is ProductTopologyChoice { Topology.Id: "ic1000-eg" };
    private bool IsIc2000 => ProfilePicker.SelectedItem is ProductTopologyChoice { Topology.Id: "f429-network" };
    private bool HasDownstream => IsF107Host || IsAs160 || IsIc2000;
    private string GatewayName => IsIc2000 ? "中位机" : IsAs160 ? "进样器" : "主控板";
    private string DownstreamLink => IsAs160 || IsIc2000 ? "CAN" : "RS485";

    private OtaChip SelectedChip => IsIc2000 ? OtaChip.STM32F429
        : IsF107Host || IsEgDirect ? OtaChip.STM32F107 : OtaChip.STM32F103;

    private SerialConnection? SelectedConnection
    {
        get
        {
            if (IsIc2000 || PortPicker.SelectedItem is not string port)
                return null;
            return BaudRatePicker.SelectedItem is int rate ? new SerialConnection(port, rate) : null;
        }
    }

    private readonly record struct SerialConnection(string Port, int BaudRate);

    private bool IsDownstream(PlanRow? row) => HasDownstream &&
        row?.Module is InstrumentModule module && module != DirectModule;

    private string AddressedName(PlanRow? row) => IsIc2000 ? "柱箱" : IsAs160 ? "Tigger 触发板"
        : IsEgDirect || row?.Module?.Board == BoardType.Ic1000Generator ? "EG" : "高压泵";

    private PlanRow? SelectedUpgradeRow => PlanGrid.SelectedItem is PlanRow selected
        ? selected.Module is not null ? selected : null
        : DirectRow;

    private DownstreamState? DownstreamFor(PlanRow? row) =>
        row?.Module is InstrumentModule module ? _downstream.GetValueOrDefault(module.Address) : null;

    private F103DetectedDevice? DeviceFor(PlanRow? row) =>
        row?.Module is null ? null : IsDownstream(row) ? DownstreamFor(row)?.Device : _device;

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_replacingRow)
            return;

        RefreshActiveDevice();
        UpdateSerialActions();
        if (PlanGrid.SelectedItem is PlanRow { Module: not null })
            UpdateAutomaticHandshake();
    }

    private void UpdateAutomaticHandshake()
    {
        if (IsIc2000 || _cancellation is not null || _closeWhenIdle)
            return;

        if (F103ProbePanel.Visibility != Visibility.Visible)
            return;

        SerialConnection? selected = SelectedConnection;
        if (selected == _handshakeConnection)
        {
            if (HasDownstream || AutoDetectCheck.IsChecked != true || selected is not SerialConnection connection ||
                _handshakeCancellation is not null)
                return;

            if (!IsEgDirect && !_bootloaderLocked && DirectRow?.LibrarySource is null && _device is F103DetectedDevice device &&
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
        bool as160 = IsAs160;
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
                    if (as160)
                        return F103SerialProbe.DiscoverAs160Direct(connection.Port, connection.BaudRate, cancellation.Token);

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
                if (_device is not null)
                    ScheduleLibraryScan();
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
            _cancellation is null && (IsIc2000 ? _device is not null : SelectedConnection is not null);
        IdentifyGatewayButton.IsEnabled = IsIc2000 && _cancellation is null;
        IdentifyGatewayButton.Content = _device is null ? "识别中位机" : "重新识别";
        WaitButton.IsEnabled = PingButton.IsEnabled = InfoButton.IsEnabled = available && !oneClickOnly;
        WaitButton.Visibility = PingButton.Visibility = InfoButton.Visibility = ImageCheckButton.Visibility =
            WriteButton.Visibility = oneClickOnly ? Visibility.Collapsed : Visibility.Visible;
        StartAppButton.Visibility = oneClickOnly || HasDownstream ? Visibility.Collapsed : Visibility.Visible;
        StartHostAppButton.Visibility = HasDownstream ? Visibility.Visible : Visibility.Collapsed;
        StartHostAppButton.Content = $"启动{GatewayName} APP";
        StartHostAppButton.ToolTip = $"识别到{GatewayName}处于 Bootloader 后，可启动已写入的 APP。";
        StartHostAppButton.IsEnabled = available && HasDownstream && DirectModule is not null &&
            _device is { InBootloader: true };
        ReadDownstreamVersionsButton.Visibility = AppVersionColumn.Visibility =
            HasDownstream ? Visibility.Visible : Visibility.Collapsed;
        ReadDownstreamVersionsButton.IsEnabled = available && HasDownstream && DirectModule is not null;
        ProbeButton.IsEnabled = available;
        ProbeButton.Content = IsDownstream(row) && _device is { InBootloader: false }
            ? $"读取{AddressedName(row)} APP 版本"
            : oneClickOnly ? $"识别{AddressedName(row)}" : "识别仪器";
        AdvancedButton.IsEnabled = available && !IsIc2000;
        FirmwareFolderButton.IsEnabled = available && _instrument is not null;
        SelectImageButton.IsEnabled = available && row is not null;
        StartAppButton.IsEnabled = available && !oneClickOnly && row is not null;
        bool hasDirectImage = row?.ImagePath is not null && DeviceFor(row) is not null;
        UpgradeButton.IsEnabled = available && (HasDownstream ? _device is not null && GetHostUpgradeItems().Count > 0 : hasDirectImage);
        ImageCheckButton.IsEnabled = WriteButton.IsEnabled = StartAppButton.IsEnabled && hasDirectImage;
        UpgradeButton.Content = IsEgDirect ? "升级EG" : "一键升级";
        DashboardProgressLabel.Text = IsEgDirect ? "EG升级进度" : "总体升级进度";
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
        if (!IsAs160 && device?.Board == BoardType.Ic1000As160Sampler)
            instrument = null;
        string? model = instrument?.Model;
        _instrument = instrument is not null && instrument.EntryModule.Address == device?.NodeId ? instrument : null;
        ModeLabel.Text = model ?? (IsIc2000 ? "TCP 识别" : "串口识别");
        FirmwareFolderButton.Visibility = _instrument is null ? Visibility.Collapsed : Visibility.Visible;

        if (!sameDevice)
        {
            _manualChoices.Clear();
            _downstream.Clear();
            if (HasDownstream && ProfilePicker.SelectedItem is ProductTopologyChoice choice)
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
        if (device is not null)
        {
            UpdateReportedAppVersion(device.NodeId, device.AppVersion);
            MatchLibrary();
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
            _ = _device is { InBootloader: false }
                ? ReadDownstreamVersions([module])
                : IdentifyThroughHost(module);
            return;
        }
        CancelAutomaticHandshake();
        _handshakeConnection = connection;
        _ = CaptureSelectedTarget(connection);
    }

    private Task IdentifyThroughHost(InstrumentModule module)
    {
        string name = AddressedName(SelectedUpgradeRow);
        return RunSerialAction($"正在经{GatewayName}识别{name}…", (connection, token, _, _) =>
        {
            F103DetectedDevice device = module.Board switch
            {
                BoardType.Ic1000As160Sampler => F103SerialProbe.DiscoverTiggerViaAs160(connection.Port, token, connection.BaudRate),
                BoardType.Ic1000Generator => F103SerialProbe.DiscoverEgViaHost(connection.Port, token, connection.BaudRate),
                _ => F103SerialProbe.DiscoverPumpViaHost(connection.Port, token, connection.BaudRate)
            };
            string mode = device.InBootloader ? $"Bootloader {device.BootInfo?.BootloaderVersion}" : $"APP {device.AppVersion}";
            return new SerialOutcome(
                $"已识别{name} · 底板 {(ushort)device.Board} · 节点 {device.NodeId} · {mode}\nUID {device.Uid}",
                DetectedDevice: device);
        }, canCancel: true, viaHost: true);
    }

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
            Title = $"选择 {module.FirmwareName} 固件",
            Filter = "BIN 镜像 (*.bin)|*.bin",
            CheckFileExists = true,
            FileName = module.FirmwareName
        };
        if (dialog.ShowDialog(this) != true || _device?.Uid != uid)
            return;

        if (!_rowIndexes.TryGetValue(module.NodeId, out int index) || _rows[index].Module != module)
            return;

        _manualChoices.Add(module.Address);
        ReplaceRow(index, _rows[index] with
        {
            ImagePath = dialog.FileName, LibrarySource = null, Status = "待执行", Message = string.Empty, Percent = 0, TargetVersion = null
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
            _manualChoices.Add(step.Module.Address);
            int index = _rowIndexes[step.Module.NodeId];
            ReplaceRow(index, _rows[index] with
            {
                LibrarySource = null,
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
        SetWorkflowStep(files.Count > 0 ? 2 : 1);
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
        if (IsIc2000)
        {
            await RunNetworkAction(NetworkAction.StartGateway);
            return;
        }
        if (DirectModule is not InstrumentModule module || _device is not F103DetectedDevice device)
            return;

        string target = HasDownstream ? $"{GatewayName} " : string.Empty;
        await RunSerialAction($"正在请求启动{target}APP…", (connection, token, _, acknowledged) =>
        {
            F103AppLaunchResult result = F103SerialProbe.RunAppAndConfirm(connection.Port, module.Board, module.Address,
                device.Uid, token, acknowledged, connection.BaudRate);
            return new SerialOutcome($"{target}{result.Summary}\n镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8}",
                result);
        }, canCancel: true, suppressHandshakeAfter: true);
    }

    private async void OnWriteImage(object sender, RoutedEventArgs e) => await GuardLibraryWrite(false);

    private async void OnUpgradeImage(object sender, RoutedEventArgs e)
    {
        await GuardLibraryWrite(true);
    }

    private Task RunUpgrade(bool runAfterWrite)
    {
        PlanRow? row = SelectedUpgradeRow;
        bool egDirect = IsEgDirect;
        if (row is not { Module: InstrumentModule module, ImagePath: string path } ||
            IsDownstream(row) || DeviceFor(row) is not F103DetectedDevice device || (egDirect && !runAfterWrite))
            return Task.CompletedTask;

        string name = Path.GetFileName(path);
        string opening = egDirect ? $"串口直连升级 EG · {name} · 节点 {module.Address}"
            : $"等待设备 · {name} · 旧版 APP 如未响应可按复位键";
        return RunSerialAction(opening, (connection, token, progress, acknowledged) =>
        {
            F103ImageCheckResult result = egDirect
                ? F103SerialProbe.UpgradeEgDirect(connection.Port, path, connection.BaudRate,
                    progress, token, device.Uid, acknowledged, usesAddressedFrames: device.UsesAddressedFrames)
                : F103SerialProbe.UpgradeImage(connection.Port, module.Board, path, runAfterWrite,
                    progress, token, module.Address, device.Uid, acknowledged, connection.BaudRate);
            string next = result.AppLaunch?.Summary ?? "可点击「启动 APP」。";
            return new SerialOutcome($"Flash 回读校验通过 · {next}\n{result.Device}\n" +
                $"镜像 {result.Image.Size:N0} 字节 · CRC32 {result.Image.Crc32:X8} · DATA 块上限 {result.DataBlockSize} 字节",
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
        bool isUpgrade = false, bool suppressHandshakeAfter = false, bool validatesImage = false, bool viaHost = false)
    {
        if (_cancellation is not null || F103ProbePanel.Visibility != Visibility.Visible ||
            SelectedConnection is not SerialConnection connection)
            return;

        PlanRow? row = viaHost ? SelectedUpgradeRow : DirectRow;
        bool keepDownstreamSelection = !viaHost && IsDownstream(SelectedUpgradeRow);
        int rowIndex = row?.Module is InstrumentModule module ? _rowIndexes.GetValueOrDefault(module.NodeId, -1) : -1;
        F103DetectedDevice? gateway = viaHost ? _device : null;
        string gatewayName = GatewayName;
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
                        gatewayBoot = CaptureGatewayBootloader(connection, gateway, gatewayName, cancellation.Token);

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
                string moduleStatus = outcome.Launch is null ? "已写入" : status;
                PlanRow updatedRow = _rows[rowIndex];
                ReplaceRow(rowIndex, updatedRow with
                {
                    Status = moduleStatus,
                    Message = ProbeStatusText,
                    Percent = 100,
                    TargetVersion = outcome.Launch?.ExpectedVersion ?? updatedRow.TargetVersion
                });
                if (!keepDownstreamSelection)
                {
                    RunProgress.Value = RunProgress.Maximum;
                    RunStatusText = ProbeStatusText;
                    SetDashboardStatus(status == "已运行" ? "升级成功" : status == "失败" ? "升级失败" : moduleStatus);
                    SetWorkflowStep(4, completed: status == "已运行", failed: status == "失败");
                }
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
                _downstream.Remove(failedModule.Address);
                ReplaceRow(rowIndex, _rows[rowIndex] with
                {
                    Status = "离线", Message = error.Message, VersionLabel = "—", AppVersionLabel = "—"
                });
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
                if (!keepDownstreamSelection)
                    PlanGrid.SelectedIndex = -1;
                _bootloaderLocked = false;
            }
            FinishOperation();
            if (suppressHandshakeAfter && !_closeWhenIdle)
                HandshakeStatusText = viaHost ? $"{GatewayName}保持在 Bootloader。" : "自动握手已暂停。开始下一次升级时，请重新选择模块或镜像。";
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
            _downstream[device.NodeId] = new DownstreamState(device, appStartAcknowledged);
        }
        else
        {
            _device = device;
            _appStartAcknowledged = appStartAcknowledged;
        }
        UpdateReportedAppVersion(device.NodeId, device.AppVersion);
        RefreshActiveDevice();
    }

    private string ApplyAppOutcome(SerialOutcome outcome, PlanRow? row, bool viaHost)
    {
        if (outcome.DetectedDevice is F103DetectedDevice detected)
            SetOperationDevice(detected, viaHost: true, appStartAcknowledged: false);
        else if (outcome.Launch?.Status == F103AppStatus.IdentityMismatch && (viaHost || IsEgDirect || HasDownstream))
        {
            if (viaHost && row?.Module is InstrumentModule module)
            {
                _downstream.Remove(module.Address);
                UpdateReportedAppVersion(module.Address, null);
            }
            else
            {
                if (_device is F103DetectedDevice previous)
                    UpdateReportedAppVersion(previous.NodeId, null);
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
        LibraryPopup.IsOpen = false;
        ImportPackageButton.IsEnabled = LibraryButton.IsEnabled = false;
        AdvancedPopup.IsOpen = false;
        _cancellation = cancellation;
        ProfilePicker.IsEnabled = SerialPortPanel.IsEnabled = F103ProbePanel.IsEnabled = false;
        NetworkPanel.IsEnabled = IdentifyGatewayButton.IsEnabled = false;
        StartHostAppButton.IsEnabled = false;
        ReadDownstreamVersionsButton.IsEnabled = false;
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

        ProfilePicker.IsEnabled = SerialPortPanel.IsEnabled = F103ProbePanel.IsEnabled = true;
        NetworkPanel.IsEnabled = true;
        AutoDetectCheck.IsEnabled = true;
        PlanGrid.IsEnabled = true;
        CancelButton.IsEnabled = false;
        ImportPackageButton.IsEnabled = LibraryButton.IsEnabled = true;
        if (_libraryRefreshPending)
            Dispatcher.InvokeAsync(OnLibraryChanged);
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
            bool downstream = showDeviceSupport && !entry;
            string status = downstream || (showDeviceSupport && module is null) ? "待识别" : "待执行";
            string message = downstream ? module is not null ? "一键升级时自动识别此模块" : $"请先识别{GatewayName}"
                : string.Empty;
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
        Version? TargetVersion = null, string AppVersionLabel = "—", LibraryFirmware? LibrarySource = null)
    {
        public string ProgressLabel => $"{Percent}%";
        public bool CanSelectFirmware => Module is not null;
        public System.Windows.Media.Brush StatusInk => StatusColors.For(Status).Ink;
        public System.Windows.Media.Brush StatusSurface => StatusColors.For(Status).Surface;
        public System.Windows.Media.Brush ProgressInk => StatusColors.For(Status).Progress;
        public string FirmwareLabel => LibrarySource is { } source ? $"v{source.Version} · {Path.GetFileName(source.Path)}"
            : ImagePath is string path ? Path.GetFileName(path)
            : Status == "无需升级" ? "无需升级"
            : Status == "已运行" && TargetVersion is not null ? $"已更新至 {TargetVersion}"
            : Module is not null ? $"请选择 {Module.FirmwareName}" : "—";
        public string FirmwareTooltip => ImagePath ?? (Message.Length > 0 ? Message : FirmwareLabel);
    }
}
