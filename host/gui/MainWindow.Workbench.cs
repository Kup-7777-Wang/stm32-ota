using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private static readonly string[] StepLabels = ["选择固件", "预检镜像", "写入与校验", "确认结果"];
    private readonly ObservableCollection<LogLine> _logLines = [];
    private int _workflowStep;
    private bool _workflowCompleted;
    private bool _appStartAcknowledged;

    private void InitializeWorkbench()
    {
        LiveLog.ItemsSource = _logLines;
        AutoDetectCheck.Checked += OnAutoDetectChanged;
        AutoDetectCheck.Unchecked += OnAutoDetectChanged;
        AutoScrollCheck.Checked += (_, _) => ScrollLog();
        SetWorkflowStep(1);
    }

    private void OnNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string section } selected)
            return;

        foreach (Button button in new[] { WorkbenchNav, ModulesNav, LogsNav })
        {
            button.Background = button == selected ? (Brush)FindResource("Accent") : Brushes.Transparent;
            button.Foreground = button == selected ? Brushes.White : Brushes.AliceBlue;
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
                _handshakePort = null;
            UpdateAutomaticHandshake();
        }
        else if (CancelAutomaticHandshake())
        {
            HandshakeStatus.Text = "自动识别已暂停";
        }
    }

    private void SetWorkflowStep(int activeStep, bool completed = false)
    {
        if (_workflowStep == activeStep && _workflowCompleted == completed)
            return;

        _workflowStep = activeStep;
        _workflowCompleted = completed;
        WorkflowSteps.ItemsSource = StepLabels.Select((label, index) =>
        {
            int number = index + 1;
            bool done = number < activeStep || completed;
            bool active = number == activeStep && !done;
            return new WorkflowStage(number, label,
                done ? "#EAF6EE" : active ? "#E9F1FF" : "#F2F5F9",
                done ? "#208848" : active ? "#195FD5" : "#DCE5F0",
                done || active ? "#FFFFFF" : "#4C6281",
                done ? "#196839" : active ? "#174EAF" : "#53647D");
        }).ToArray();
    }

    private void OnPlanGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ResizePlanColumns();
    }

    private void ResizePlanColumns()
    {
        if (RouteColumn is null || FirmwareColumn is null || PlanGrid.ActualWidth <= 0)
            return;

        double fixedWidth = PlanGrid.Columns.Where(column => column != RouteColumn && column != FirmwareColumn &&
            column.Visibility == Visibility.Visible).Sum(column => column.Width.Value);
        double available = PlanGrid.ActualWidth - fixedWidth - SystemParameters.VerticalScrollBarWidth - 4;
        if (FirmwareColumn.Visibility == Visibility.Visible)
        {
            double module = Math.Max(105, available * .51);
            RouteColumn.Width = module;
            FirmwareColumn.Width = Math.Max(95, available - module);
        }
        else
        {
            RouteColumn.Width = Math.Max(170, available);
        }
    }

    private void RefreshFirmwareSummary()
    {
        PlanRow[] modules = _rows.Where(row => row.Module is not null).ToArray();
        if (modules.Length == 1 && modules[0].ImagePath is string path)
        {
            FirmwareSummary.Text = Path.GetFileName(path);
            try
            {
                FirmwareSummary.Text += $" · {new FileInfo(path).Length / 1024.0:F1} KiB";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Keep the selected filename visible so the user can replace an unavailable file.
            }
            FirmwareSummary.ToolTip = path;
            return;
        }

        FirmwareSummary.ToolTip = null;
        FirmwareSummary.Text = modules.Length == 0 ? "识别仪器后选择固件" : modules.Length == 1
            ? $"待选择 {modules[0].Module?.FirmwareName}"
            : $"已分配 {modules.Count(row => row.ImagePath is not null)} / {modules.Length} 个固件";
    }

    private void RefreshDeviceDetails(F103DetectedDevice? device)
    {
        SideMode.Text = device is null ? ModeLabel.Text : $"{PortPicker.SelectedItem} · {ModeLabel.Text}";
        RefreshConnectionStatus(device);
        string mode = device is null ? "—" : _appStartAcknowledged ? "APP 启动待确认"
            : device.InBootloader ? "Bootloader" : "APP";
        DeviceDetails.ItemsSource = new[]
        {
            new DetailLine("芯片", device is null ? "—" : "STM32F103"),
            new DetailLine("设备状态", mode),
            new DetailLine("Bootloader", device?.BootInfo?.BootloaderVersion.ToString() ?? "—"),
            new DetailLine("APP 版本", device?.AppVersion?.ToString() ?? "—"),
            new DetailLine("Flash 容量", device?.BootInfo is F103BootInfo info ? $"{info.FlashKiB} KiB" : "—"),
            new DetailLine("设备 UID", device?.Uid ?? "—")
        };
    }

    private void RefreshConnectionStatus(F103DetectedDevice? device)
    {
        ConnectionBadge.Background = device is null ? (Brush)FindResource("Soft") : Brushes.Honeydew;
        PortStatus.Foreground = device is null ? (Brush)FindResource("Muted") : Brushes.DarkGreen;
        if (PortPicker.SelectedItem is string port)
            PortStatus.Text = device is null ? $"待识别 · {port}" : $"已识别 · {port}";
    }

    private void AddLog(string message, string level = "INFO")
    {
        string brush = level switch
        {
            "OK" => "#8AE3A2",
            "WARN" => "#F0CD76",
            "ERROR" => "#FF9C93",
            _ => "#83BDFF"
        };
        foreach (string line in message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _logLines.Add(new LogLine(DateTime.Now.ToString("HH:mm:ss.fff"), level, line, brush));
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

    private sealed record WorkflowStage(int Number, string Label, string Surface, string Chip, string ChipText, string Ink);
    private sealed record DetailLine(string Label, string Value);
    private sealed record LogLine(string Time, string Level, string Message, string Brush);
}
