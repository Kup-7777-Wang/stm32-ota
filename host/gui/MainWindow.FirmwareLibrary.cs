using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class MainWindow
{
    private readonly FirmwareLibrary _library;
    private readonly HashSet<ushort> _manualChoices = [];
    private bool _libraryRefreshPending;
    private bool _libraryScanScheduled;

    private sealed record LibraryItem(LibraryFirmware Source, string Label, string Details, string Action, bool CanSelect);

    internal void ShowLibraryStatus(IEnumerable<string> messages, string? error, bool importOnly)
    {
        foreach (string message in messages)
        {
            AddLog(message);
            LibraryMessage.Text = message;
        }
        foreach (string warning in _library.Warnings)
            AddLog(warning, "WARN");
        if (error is not null)
        {
            AddLog(error, "ERROR");
            LibraryMessage.Text = error;
        }
        RefreshLibraryPanel();
        if (importOnly)
        {
            ProbeStatusText = LibraryMessage.Text;
            LibraryPopup.IsOpen = true;
        }
    }

    internal void OnLibraryChanged()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (_cancellation is not null)
        {
            _libraryRefreshPending = true;
            AddLog("固件库有更新，当前操作结束后再加载。");
            return;
        }
        _libraryRefreshPending = false;
        try
        {
            _library.Reload();
            ShowLibraryStatus(["本地固件库已刷新。"], null, false);
            MatchLibrary();
            ScheduleLibraryScan();
            LibraryPopup.IsOpen = true;
        }
        catch (Exception e) when (FirmwareLibrary.IsFileError(e))
        {
            ReportLibraryError(e);
        }
    }

    private void RefreshLibraryPanel()
    {
        LibraryButton.Content = $"固件库 · {_library.Items.Count}";
        LibraryHint.Text = _library.Items.Count == 0
            ? "暂无可用固件。请双击 .otapkg 文件或点击「导入固件包」。"
            : "自动选中较新版本。未读到版本时，请核对目标后手动选用。";
        LibraryList.ItemsSource = _library.Items.OrderBy(s => s.Node).Select(source =>
        {
            var row = _rows.FirstOrDefault(r => r.Module is not null && source.Matches(r.Module));
            Version? current = DeviceFor(row)?.AppVersion;
            string action = row is null ? "未连接" : current == source.AppVersion ? "已是此版" :
                current > source.AppVersion ? "设备版本更高" : row.LibrarySource == source ? "已选用" : "选用";
            return new LibraryItem(source, $"{Path.GetFileName(source.Path)}  ·  发布 {source.Version}",
                $"APP {source.AppVersion}  ·  底板 {source.Board}  ·  节点 {source.Node}  ·  {source.Size:N0} 字节",
                action, action == "选用");
        }).ToArray();
    }

    private void OnOpenLibrary(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null) return;
        RefreshLibraryPanel();
        LibraryPopup.IsOpen = true;
    }

    private void OnCloseLibrary(object sender, RoutedEventArgs e) => LibraryPopup.IsOpen = false;

    private void OnImportPackage(object sender, RoutedEventArgs e)
    {
        LibraryPopup.IsOpen = false;
        var picker = new OpenFileDialog
        {
            Filter = "离线固件包 (*.otapkg)|*.otapkg", Title = "导入离线固件包", CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true || _cancellation is not null)
            return;
        try
        {
            var result = _library.Import(picker.FileName);
            string message = $"已导入 {Path.GetFileName(picker.FileName)} · {result}";
            ShowLibraryStatus([message], null, false);
            MatchLibrary();
            ProbeStatusText = message;
            LibraryPopup.IsOpen = true;
            ScheduleLibraryScan();
        }
        catch (Exception error) when (FirmwareLibrary.IsFileError(error))
        {
            ReportLibraryError(error);
        }
    }

    private void ReportLibraryError(Exception error)
    {
        AddLog(error.Message, "ERROR");
        MessageBox.Show(this, error.Message, "固件库操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnUseLibraryItem(object sender, RoutedEventArgs e)
    {
        if (_cancellation is not null || sender is not Button { DataContext: LibraryItem { Source: var source } })
            return;
        LibraryPopup.IsOpen = false;
        var row = _rows.FirstOrDefault(r => r.Module is not null && source.Matches(r.Module));
        if (row?.Module is not InstrumentModule module || DeviceFor(row)?.AppVersion >= source.AppVersion ||
            _library.Find(module) != source)
            return;
        _manualChoices.Add(module.Address);
        SelectLibraryFirmware(row.Number - 1, row, source);
        ResetUpgradeSummary();
        RefreshFirmwareSummary();
        SetWorkflowStep(2);
        UpdateSerialActions();
    }

    private void SelectLibraryFirmware(int index, PlanRow row, LibraryFirmware source)
    {
        ReplaceRow(index, row with
        {
            LibrarySource = source, ImagePath = source.Path, TargetVersion = source.AppVersion,
            Status = "待升级", Percent = 0, Message = $"发布 {source.Version} · 目标 APP {source.AppVersion}"
        });
        AddLog($"已匹配 {Path.GetFileName(source.Path)} · 发布 {source.Version} · 目标 APP {source.AppVersion}");
    }

    private void MatchLibrary()
    {
        if (_instrument is null || _cancellation is not null) return;
        bool changed = false;
        for (int index = 0; index < _rows.Count; index++)
        {
            PlanRow row = _rows[index];
            if (row.Module is not InstrumentModule module || _manualChoices.Contains(module.Address))
                continue;
            var current = DeviceFor(row);
            var source = _library.Find(module);
            if (source is not null && source.IsUpgradeFor(module, current))
            {
                if (source == row.LibrarySource) continue;
                SelectLibraryFirmware(index, row, source);
                changed = true;
            }
            else if (row.LibrarySource is not null || source is not null)
            {
                string state = source is null || current?.AppVersion is null ? "待识别" : "无需升级";
                string info = source is null ? string.Empty : current?.AppVersion is null
                    ? $"固件库 v{source.Version} · 未读到设备版本，请核对目标后手动选用"
                    : current.AppVersion > source.AppVersion ? "设备 APP 版本较高，已跳过" : "设备 APP 与固件库版本一致";
                if (row.LibrarySource is null && (row.Status == "已运行" || (row.Status == state && row.Message == info)))
                    continue;
                ReplaceRow(index, row with
                {
                    LibrarySource = null, ImagePath = null, TargetVersion = null,
                    Status = state, Message = info, Percent = 0
                });
                changed = true;
            }
        }
        if (changed)
        {
            ResetUpgradeSummary();
            SetWorkflowStep(_rows.Any(r => r.ImagePath is not null) ? 2 : 1);
            RefreshFirmwareSummary();
            UpdateSerialActions();
        }
        RefreshLibraryPanel();
    }

    // Query only APP identities, only once per identification/import. Never request Boot to find versions.
    private void ScheduleLibraryScan()
    {
        if (IsIc2000 || _libraryScanScheduled || _closeWhenIdle || !HasDownstream || _device is not { InBootloader: false } ||
            _library.Items.Count == 0) return;
        _libraryScanScheduled = true;
        Dispatcher.InvokeAsync(async () =>
        {
            _libraryScanScheduled = false;
            if (IsIc2000 || _closeWhenIdle || _cancellation is not null || _handshakeCancellation is not null ||
                _device is not { InBootloader: false } || !HasDownstream)
                return;
            var modules = _rows.Where(IsDownstream).Select(r => r.Module!)
                .Where(m => _library.Find(m) is not null && !_manualChoices.Contains(m.Address)).ToArray();
            if (modules.Length > 0)
                await ReadDownstreamVersions(modules);
        });
    }

    private async Task GuardLibraryWrite(bool runAfterWrite)
    {
        if (_cancellation is not null) return;
        var rows = _rows.Where(row => row.LibrarySource is not null && row.ImagePath is not null &&
            (HasDownstream && runAfterWrite || row == SelectedUpgradeRow)).ToArray();
        var holds = new List<IDisposable>();
        try
        {
#if OTA_INTERNAL_TEST
            if (rows.Length > 0 && MessageBox.Show(this,
                "联调固件仅用于测试板，可能不含仪器业务功能。请确认接入的是空闲测试板，再继续写入。",
                "确认写入联调固件", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
#endif
            foreach (var row in rows)
            {
                var source = row.LibrarySource!;
                var module = row.Module!;
                if (row.ImagePath != source.Path || _library.Find(module) != source ||
                    DeviceFor(row)?.AppVersion >= source.AppVersion ||
                    (!_manualChoices.Contains(module.Address) && !source.IsUpgradeFor(module, DeviceFor(row))))
                    throw new InvalidDataException($"{module.FirmwareName} 的版本或连接状态已变化，请重新识别设备并选择固件。");
                holds.Add(source.Pin(module));
            }
            if (IsIc2000 && runAfterWrite)
                await RunNetworkAction(NetworkAction.Upgrade);
            else if (HasDownstream && runAfterWrite)
                await RunHostUpgrade();
            else
                await RunUpgrade(runAfterWrite);
        }
        catch (Exception error) when (FirmwareLibrary.IsFileError(error))
        {
            ReportLibraryError(error);
        }
        finally
        {
            foreach (var hold in holds) hold.Dispose();
            // A second click must not put an already verified module back in the batch.
            if (_cancellation is null && !_closeWhenIdle && rows.Length > 0)
            {
                foreach (var row in _rows.Where(r => r.LibrarySource is not null && r.Status == "已运行").ToArray())
                {
                    _manualChoices.Remove(row.Module!.Address);
                    ReplaceRow(row.Number - 1, row with { ImagePath = null, LibrarySource = null });
                }
                RefreshFirmwareSummary();
                UpdateSerialActions();
            }
        }
    }
}
