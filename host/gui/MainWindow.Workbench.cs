using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private static readonly string[] StepLabels = ["选择固件", "预检镜像", "写入与校验", "确认结果"];
    private readonly ObservableCollection<LogLine> _logLines = [];
    private readonly DispatcherTimer _dashboardTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Stopwatch? _dashboardClock;
    private int _workflowStep;
    private bool _workflowCompleted;
    private bool _workflowFailed;
    private bool _appStartAcknowledged;
    private string _probeStatus = string.Empty;
    private string _handshakeStatus = string.Empty;
    private string _runStatus = "等待开始";

    private string ProbeStatusText
    {
        get => _probeStatus;
        set { _probeStatus = value; RefreshFooter(); }
    }

    private string HandshakeStatusText
    {
        get => _handshakeStatus;
        set { _handshakeStatus = value; RefreshFooter(); }
    }

    private string RunStatusText
    {
        get => _runStatus;
        set { _runStatus = value; RefreshFooter(); }
    }

    private void RefreshFooter()
    {
        RunStatus.Text = !string.IsNullOrEmpty(_probeStatus) ? _probeStatus :
            _runStatus != "等待开始" || string.IsNullOrEmpty(_handshakeStatus) ? _runStatus : _handshakeStatus;
        RunStatus.ToolTip = string.Join('\n', new[] { RunStatus.Text, _handshakeStatus }
            .Where(text => !string.IsNullOrEmpty(text)).Distinct(StringComparer.Ordinal));
    }

    private void InitializeWorkbench()
    {
        LiveLog.ItemsSource = _logLines;
        AutoDetectCheck.Checked += OnAutoDetectChanged;
        AutoDetectCheck.Unchecked += OnAutoDetectChanged;
        AutoScrollCheck.Checked += (_, _) => ScrollLog();
        RunProgress.ValueChanged += (_, _) => RefreshDashboardPercent();
        _dashboardTimer.Tick += (_, _) => RefreshDashboardTime();
        SetWorkflowStep(1);
        SetDashboardStatus("等待升级");
        RefreshDashboardPercent();
    }

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string section } selected)
            return;

        foreach (Button button in new[] { WorkbenchNav, ModulesNav, LogsNav })
        {
            if (button == selected)
            {
                button.Background = ThemeBrush("Accent");
                button.Foreground = ThemeBrush("Surface");
            }
            else
            {
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.ForegroundProperty);
            }
        }

        if (selected == WorkbenchNav)
            WorkbenchScroll.ScrollToTop();
        else if (FindName(section) is FrameworkElement target)
            target.BringIntoView();
    }

    private void OnAutoDetectChanged(object sender, RoutedEventArgs e)
    {
        if (AutoDetectCheck.IsChecked == true)
        {
            if (_device is null)
                _handshakeConnection = null;
            UpdateAutomaticHandshake();
        }
        else if (CancelAutomaticHandshake())
        {
            HandshakeStatusText = "自动识别已暂停";
        }
    }

    private void SetWorkflowStep(int activeStep, bool completed = false, bool failed = false)
    {
        if (_workflowStep == activeStep && _workflowCompleted == completed && _workflowFailed == failed)
            return;

        _workflowStep = activeStep;
        _workflowCompleted = completed;
        _workflowFailed = failed;
        WorkflowSteps.ItemsSource = StepLabels.Select((label, index) =>
        {
            int number = index + 1;
            bool done = number < activeStep || completed;
            bool active = number == activeStep && !done;
            StatusColors colors = (done, active, failed) switch
            {
                (true, _, _) => StatusColors.Succeeded,
                (_, true, true) => StatusColors.Failed,
                (_, true, false) => StatusColors.Active,
                _ => StatusColors.Waiting
            };
            return new WorkflowStage(number, label, colors.Surface,
                done || active ? colors.Progress : ThemeBrush("Line"),
                done || active ? ThemeBrush("Surface") : colors.Ink, colors.Ink);
        }).ToArray();
    }

    private void OnWorkflowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wrap = e.NewSize.Width < 1000;
        Grid.SetColumnSpan(WorkflowStages, wrap ? 2 : 1);
        Grid.SetColumnSpan(WorkflowActions, wrap ? 2 : 1);
        Grid.SetColumn(WorkflowActions, wrap ? 0 : 1);
        Grid.SetRow(WorkflowActions, wrap ? 1 : 0);
        WorkflowActions.Margin = wrap ? new Thickness(0, 7, 0, 0) : new Thickness(0);
    }

    private void OnTargetSummarySizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 850;
        TargetName.FontSize = compact ? 22 : 26;
        TargetIcon.Width = TargetIcon.Height = compact ? 32 : 40;
        TargetIcon.Visibility = e.NewSize.Width < 690 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnConnectionCardsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;

        bool stack = e.NewSize.Width < 1030;
        Grid.SetColumnSpan(ConnectionCard, stack ? 3 : 1);
        Grid.SetColumnSpan(DeviceCard, stack ? 3 : 1);
        Grid.SetColumn(DeviceCard, stack ? 0 : 2);
        Grid.SetRow(DeviceCard, stack ? 1 : 0);
    }

    private void OnAdvancedOptions(object sender, RoutedEventArgs e) => AdvancedPopup.IsOpen = !AdvancedPopup.IsOpen;

    private void OnAdvancedOpened(object? sender, EventArgs e) => WaitButton.Focus();

    private void OnAdvancedKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        AdvancedPopup.IsOpen = false;
        AdvancedButton.Focus();
        e.Handled = true;
    }

    private void RefreshDashboardPercent()
    {
        double percent = RunProgress.Maximum > 0 ? 100 * RunProgress.Value / RunProgress.Maximum : 0;
        DashboardPercent.Text = $"{(int)percent}%";
    }

    private void StartDashboardClock(Stopwatch clock)
    {
        _dashboardClock = clock;
        RefreshDashboardTime();
        _dashboardTimer.Start();
    }

    private void StopDashboardClock()
    {
        _dashboardTimer.Stop();
        _dashboardClock?.Stop();
        RefreshDashboardTime();
    }

    private void ResetDashboard()
    {
        _dashboardTimer.Stop();
        _dashboardClock = null;
        RefreshDashboardTime();
        SetDashboardStatus("等待升级");
    }

    private void RefreshDashboardTime()
    {
        DashboardTime.Text = _dashboardClock is Stopwatch clock ? $"耗时 {clock.Elapsed.TotalSeconds:F1} s" : "—";
    }

    private void SetDashboardStatus(string status)
    {
        StatusColors colors = StatusColors.For(status);
        DashboardStatus.Text = status;
        DashboardStatus.Foreground = colors.Ink;
        DashboardStatusBadge.Background = colors.Surface;
        DashboardProgress.Foreground = RunProgress.Foreground = colors.Progress;
    }

    private void RefreshFirmwareSummary()
    {
        RefreshUpgradeTarget();
        if (HasDownstream)
        {
            var items = GetHostUpgradeItems();
            FirmwareSummary.Text = items.Count > 0
                ? $"已选 {items.Count} 个 · {string.Join(" → ", items.Select(item => item.Name))}"
                : _instrument is null ? $"识别{GatewayName}后选择固件"
                : _rows.All(r => r.Status is "无需升级" or "已运行") ? "当前模块均无需更新"
                : "可从固件库选用，也可选择 BIN";
            FirmwareSummary.ToolTip = items.Count > 0
                ? string.Join("\n", items.Select(item => $"{item.Name} · {Path.GetFileName(item.Path)}"))
                : null;
            return;
        }

        PlanRow[] modules = _rows.Where(row => row.Module is not null).ToArray();
        PlanRow? target = SelectedUpgradeRow;
        if (target?.ImagePath is string path)
        {
            FirmwareSummary.Text = DescribeImage(path);
            FirmwareSummary.ToolTip = path;
            return;
        }

        FirmwareSummary.ToolTip = null;
        FirmwareSummary.Text = modules.Length == 0 ? "识别仪器后选择固件"
            : target?.Status == "无需升级" ? target.Message
            : target?.Status == "已运行" ? target.FirmwareLabel
            : target?.Module is InstrumentModule module
            ? $"待选择 {module.FirmwareName}"
            : $"已分配 {modules.Count(row => row.ImagePath is not null)} / {modules.Length} 个固件";
    }

    private string DownstreamTitle(PlanRow? row) => IsAs160 ? AddressedName(row)
        : IsIc2000 ? "IC2000-柱箱" : $"IC1000-{AddressedName(row)}";

    private void RefreshUpgradeTarget()
    {
        PlanRow? active = _cancellation is not null && _instrument is null
            ? _rows.FirstOrDefault(row => row.Status is "进行中" or "等待设备" or "写入中" or "校验中" or "待确认")
            : null;
        PlanRow? row = active
            ?? PlanGrid.SelectedItem as PlanRow
            ?? DirectRow
            ?? (_rows.Count == 1 ? _rows[0] : null);
        ProductTopologyChoice? choice = ProfilePicker.SelectedItem as ProductTopologyChoice;
        F103DetectedDevice? device = row is null ? _device : DeviceFor(row);

        TargetName.Text = IsDownstream(row) ? DownstreamTitle(row)
            : _instrument?.Model ?? (device is not null ? device.Board.GetDisplayName() : choice?.Name) ?? "待识别";
        TargetChip.Text = row?.Chip ?? device?.BootInfo?.Chip.ToString() ?? choice?.Topology.Root.Chip ?? "—";
        TargetModule.Text = row?.Route ?? (device is not null ? $"{device.Board.GetDisplayName()} · {device.NodeId}" : "—");
        Version? current = row is null || row.Module?.Address == device?.NodeId ? device?.AppVersion : null;
        TargetVersionCaption.Text = row?.TargetVersion is not null ? "目标固件版本" : "当前 APP 版本";
        TargetVersion.Text = (row?.TargetVersion ?? current)?.ToString() ?? "未识别";
        TargetImage.Text = row?.ImagePath is string path ? DescribeImage(path) : "—";
        TargetImage.ToolTip = row?.ImagePath;
    }

    private static string DescribeImage(string path)
    {
        string fileName = Path.GetFileName(path);
        try
        {
            return $"{fileName} · {new FileInfo(path).Length / 1024.0:F1} KiB";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return fileName;
        }
    }

    private void RefreshDeviceDetails(F103DetectedDevice? device)
    {
        RefreshUpgradeTarget();
        SideMode.Text = IsIc2000 ? $"TCP · {GatewayIp.Text}" :
            device is null ? ModeLabel.Text : $"{PortPicker.SelectedItem} · {ModeLabel.Text}";
        RefreshConnectionStatus(_device);
        PlanRow? row = SelectedUpgradeRow;
        bool appStartAcknowledged = IsDownstream(row)
            ? DownstreamFor(row)?.AppStartAcknowledged == true
            : _appStartAcknowledged;
        OtaChip chip = row?.Module?.Board switch
        {
            BoardType.Ic1000HighPressurePump => OtaChip.STM32F103,
            BoardType.Ic2000ColumnOven => OtaChip.STM32F407,
            _ => SelectedChip
        };
        string mode = device is null ? "—" : appStartAcknowledged ? "APP 启动待确认"
            : device.InBootloader ? "Bootloader" : "APP";
        DeviceDetails.ItemsSource = new[]
        {
            new DetailLine("芯片", device is null ? "—" : (device.BootInfo?.Chip ?? chip).ToString()),
            new DetailLine("APP 版本", device?.AppVersion?.ToString() ?? "—"),
            new DetailLine("设备状态", mode),
            new DetailLine("Flash 容量", device?.BootInfo is F103BootInfo info ? $"{info.FlashKiB} KiB" : "—"),
            new DetailLine("Bootloader", device?.BootInfo?.BootloaderVersion.ToString() ?? "—"),
            new DetailLine("设备 UID", device?.Uid ?? "—")
        };
    }

    private void RefreshActiveDevice()
    {
        if (F103ProbePanel.Visibility != Visibility.Visible)
        {
            RefreshDeviceDetails(null);
            return;
        }

        PlanRow? row = SelectedUpgradeRow;
        bool downstream = IsDownstream(row);
        F103DetectedDevice? device = downstream ? DeviceFor(row) : _device;
        InstrumentTitle.Text = downstream ? DownstreamTitle(row)
            : _instrument?.Model ?? device?.Board.GetDisplayName() ?? "未识别仪器";
        InstrumentDetails.Text = downstream
            ? device is null ? $"经{GatewayName} {DownstreamLink} · 待识别"
                : $"底板 {(ushort)device.Board} · 节点 {device.NodeId} · 经{GatewayName} {DownstreamLink}"
            : device is null && IsIc2000 ? "确认 IP 和端口后，点击「识别中位机」。"
            : device is null ? "选择串口后自动识别。旧版 APP 运行时可按复位键。"
                : $"底板 {(ushort)device.Board} · 模块 {device.NodeId}";
        if (!downstream && device is not null && _instrument is null)
            InstrumentDetails.Text += "\n该设备暂无可用的升级模块清单。";
        RefreshDeviceDetails(device);
        RefreshFirmwareSummary();
    }

    private void RefreshConnectionStatus(F103DetectedDevice? device)
    {
        ConnectionBadge.Background = device is null ? ThemeBrush("Soft") : StatusColors.Succeeded.Surface;
        PortStatus.Foreground = device is null ? ThemeBrush("Muted") : StatusColors.Succeeded.Ink;
        if (IsIc2000)
            PortStatus.Text = device is null ? "待识别" : device.InBootloader ? "已识别 · Boot" : "已识别 · APP";
        else if (PortPicker.SelectedItem is string port)
            PortStatus.Text = device is null ? $"待识别 · {port}" : $"已识别 · {port}";
        else
            PortStatus.Text = "无可用串口";
    }

    private void AddLog(string message, string level = "INFO")
    {
        Brush levelInk = level switch
        {
            "OK" => StatusColors.Succeeded.Ink,
            "WARN" => StatusColors.Attention.Ink,
            "ERROR" => StatusColors.Failed.Ink,
            _ => StatusColors.Active.Ink
        };
        foreach (string line in message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _logLines.Add(new LogLine(DateTime.Now.ToString("HH:mm:ss.fff"), level, line, levelInk));
        while (_logLines.Count > 400)
            _logLines.RemoveAt(0);
        ScrollLog();
    }

    private void ScrollLog()
    {
        if (AutoScrollCheck.IsChecked == true && _logLines.Count > 0)
            LiveLog.ScrollIntoView(_logLines[^1]);
    }

    private void OnClearLog(object sender, RoutedEventArgs e) => _logLines.Clear();

    private void OnExportLog(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出升级日志",
            FileName = $"ota-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            Filter = "日志文件 (*.log)|*.log"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            File.WriteAllLines(dialog.FileName, _logLines.Select(line => $"[{line.Time}] [{line.Level}] {line.Message}"));
            AddLog($"已导出日志 · {dialog.FileName}", "OK");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AddLog($"导出日志失败 · {error.Message}", "ERROR");
        }
    }

    private static Brush ThemeBrush(string name) => (Brush)Application.Current.FindResource(name);

    private sealed record WorkflowStage(int Number, string Label, Brush Surface, Brush Chip, Brush ChipText, Brush Ink);
    private sealed record DetailLine(string Label, string Value);
    private sealed record LogLine(string Time, string Level, string Message, Brush LevelInk);

    private sealed record StatusColors(Brush Ink, Brush Surface, Brush Progress)
    {
        public static readonly StatusColors Waiting = new(ThemeBrush("StateIdleInk"), ThemeBrush("StateIdleFill"), ThemeBrush("Accent"));
        public static readonly StatusColors Active = new(ThemeBrush("AccentDark"), ThemeBrush("StateActiveFill"), ThemeBrush("Accent"));
        public static readonly StatusColors Succeeded = new(ThemeBrush("StateSuccessInk"), ThemeBrush("StateSuccessFill"), ThemeBrush("StateSuccessAccent"));
        public static readonly StatusColors Failed = new(ThemeBrush("StateErrorInk"), ThemeBrush("StateErrorFill"), ThemeBrush("StateErrorInk"));
        public static readonly StatusColors Attention = new(ThemeBrush("StateWarningInk"), ThemeBrush("StateWarningFill"), ThemeBrush("StateWarningAccent"));

        public static StatusColors For(string status) => status switch
        {
            "升级成功" or "成功" or "已运行" or "无需升级" => Succeeded,
            "升级失败" or "失败" => Failed,
            "升级中" or "进行中" or "写入中" or "校验中" => Active,
            "已写入" or "待确认" or "已取消" or "暂缓" => Attention,
            _ => Waiting
        };
    }
}
