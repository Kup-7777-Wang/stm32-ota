using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<PlanRow> _rows = [];
    private readonly Dictionary<string, int> _rowIndexes = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cancellation;
    private bool _isProbing;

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
        SerialPortPanel.Visibility = usesSerial ? Visibility.Visible : Visibility.Collapsed;
        F103ProbePanel.Visibility = profile.Id == "f103" ? Visibility.Visible : Visibility.Collapsed;
        if (usesSerial)
            RefreshPorts();
    }

    private void OnRefreshPorts(object sender, RoutedEventArgs e) => RefreshPorts();

    private void OnPortChanged(object sender, SelectionChangedEventArgs e)
    {
        ProbeButton.IsEnabled = InfoButton.IsEnabled = PortPicker.SelectedItem is string;
        ProbeStatus.Text = string.Empty;
    }

    private async void OnProbeF103(object sender, RoutedEventArgs e) =>
        await RunSerialCheck(port => $"通信成功 · {F103SerialProbe.Check(port)}");

    private async void OnReadF103Info(object sender, RoutedEventArgs e) =>
        await RunSerialCheck(port => F103SerialProbe.ReadInfo(port).ToString());

    private async Task RunSerialCheck(Func<string, string> check)
    {
        if (_isProbing || _cancellation is not null || PortPicker.SelectedItem is not string portName)
            return;

        _isProbing = true;
        SetOperationControlsEnabled(false);
        ProbeStatus.Text = $"正在检测 {portName}…";
        try
        {
            ProbeStatus.Text = await Task.Run(() => check(portName));
        }
        catch (Exception error) when (error is IOException or InvalidDataException
            or ArgumentException or PlatformNotSupportedException)
        {
            ProbeStatus.Text = error.Message;
        }
        finally
        {
            _isProbing = false;
            SetOperationControlsEnabled(true);
        }
    }

    private void SetOperationControlsEnabled(bool enabled)
    {
        RunButton.IsEnabled = ProfilePicker.IsEnabled = SerialPortPanel.IsEnabled = enabled;
    }

    private void RefreshPorts()
    {
        string? selectedPort = PortPicker.SelectedItem as string;
        ProbeStatus.Text = string.Empty;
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
        if (ProfilePicker.SelectedItem is not ProductProfile profile || _cancellation is not null || _isProbing)
            return;

        LoadPlan(profile);
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        SetOperationControlsEnabled(false);
        CancelButton.IsEnabled = true;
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
            _cancellation = null;
            SetOperationControlsEnabled(true);
            CancelButton.IsEnabled = false;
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
        _cancellation?.Cancel();
    }

    private sealed record PlanRow(int Number, string Route, string Chip, string Link, string Status, string Message);
}
