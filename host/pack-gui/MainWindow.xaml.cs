using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Stm32Ota.Core;

namespace Stm32Ota.Pack;

public partial class MainWindow : Window
{
    private readonly ReleaseHistory _history = new();
    private readonly ModuleRow[] _rows;
    private readonly string _pem;
    private string? _folder;
    private string? _lastOutput;
    private string? _keyError;
    private int _ignored;
    private bool _updating;

    public MainWindow()
    {
        InitializeComponent();
        using var source = typeof(App).Assembly.GetManifestResourceStream("FirmwarePublic.pem")!;
        using var reader = new StreamReader(source);
        _pem = reader.ReadToEnd();
        _rows = ReleaseDraft.Modules.Select(m => new ModuleRow(m, _history)).ToArray();
        foreach (var row in _rows)
            row.PropertyChanged += (_, _) => UpdateSummary();
        Rows.ItemsSource = _rows;
        CheckSigningKey();
        Release.Text = _history.NextRelease();

        var initial = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "bin", "IC1000"),
            @"D:\777-Git\stm32-ota\bin\IC1000"
        }.FirstOrDefault(Directory.Exists);
        if (initial != null) ScanFolder(initial);
        else UpdateSummary();
    }

    private Brush ColorOf(string key) => (Brush)FindResource(key);

    private void CheckSigningKey()
    {
        try
        {
            using var key = PackageSigner.ReadPublicKey(_pem);
            PackageSigner.CheckKey(key);
            _keyError = null;
            KeyBadge.ToolTip = "公钥指纹 SHA-256\n" + PackageSigner.Fingerprint(key);
        }
        catch (Exception e)
        {
            _keyError = e.Message;
            KeyBadge.ToolTip = _keyError;
        }
        KeyState.Text = _keyError == null ? "签名密钥可用" : "签名密钥不可用";
        KeyState.Foreground = ColorOf(_keyError == null ? "StateSuccessInk" : "StateErrorInk");
        KeyBadge.Background = ColorOf(_keyError == null ? "StateSuccessFill" : "StateErrorFill");
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择包含 IC1000 固件的目录" };
        if (_folder != null) dialog.InitialDirectory = _folder;
        if (dialog.ShowDialog(this) == true) ScanFolder(dialog.FolderName);
    }

    private void AddFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "固件文件 (*.bin)|*.bin", Multiselect = true };
        if (_folder != null) dialog.InitialDirectory = _folder;
        if (dialog.ShowDialog(this) == true) LoadFiles(dialog.FileNames);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        e.Handled = true;
        if (paths.Length == 1 && Directory.Exists(paths[0])) ScanFolder(paths[0]);
        else if (paths.Length == 1 && Path.GetExtension(paths[0]).Equals(".otapkg", StringComparison.OrdinalIgnoreCase))
            VerifyFile(paths[0]);
        else LoadFiles(paths);
    }

    private void ScanFolder(string folder, bool refresh = false)
    {
        try { LoadFiles(Directory.GetFiles(folder, "*.bin"), folder, refresh); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void LoadFiles(string[] paths, string? folder = null, bool refresh = false)
    {
        var unknown = paths.Where(p => !_rows.Any(r => r.Module.AcceptsFileName(Path.GetFileName(p)))).ToArray();
        if (folder == null && unknown.Length != 0)
        {
            ShowError(new InvalidDataException($"无法识别 {Path.GetFileName(unknown[0])}。请按对应模块的固件文件名命名。"));
            return;
        }
        if (folder == null && _rows.Any(r => paths.Count(p => r.Module.AcceptsFileName(Path.GetFileName(p))) > 1))
        {
            ShowError(new InvalidDataException("同一模块有多份 BIN，请只添加一份。"));
            return;
        }
        bool replace = folder != null || _folder != null;
        _folder = folder;
        _ignored = unknown.Length;
        _updating = true;
        try
        {
            foreach (var row in _rows)
            {
                var matching = paths.Where(p => row.Module.AcceptsFileName(Path.GetFileName(p))).ToArray();
                if (matching.Length == 0 && !replace) continue;
                bool keepExcluded = refresh && row.Available && !row.Selected;
                row.Load(matching.FirstOrDefault(), matching.Length > 1 ? "该模块有多份 BIN，请只添加一份。" : null);
                if (keepExcluded) row.Selected = false;
            }
        }
        finally { _updating = false; }
        UpdateSummary();
    }

    private void RefreshFiles(object sender, RoutedEventArgs e)
    {
        CheckSigningKey();
        if (_folder != null) ScanFolder(_folder, refresh: true);
        else if (_rows.Any(r => r.FullPath != null))
            LoadFiles(_rows.Where(r => r.FullPath != null).Select(r => r.FullPath!).ToArray(), refresh: true);
        else ChooseFolder(sender, e);
    }

    private void SelectAll(object sender, RoutedEventArgs e)
    {
        bool value = All.IsChecked == true;
        foreach (var row in _rows) row.Selected = value;
    }

    private void SelectChanged(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.Selected = row.Changed;
    }

    private void OnReleaseChanged(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (_updating) return;
        var selected = _rows.Where(r => r.Selected).ToArray();
        var failed = _rows.FirstOrDefault(r => r.Error != null);
        var missingVersion = selected.FirstOrDefault(r => !r.Valid);
        int count = _rows.Count(r => r.Available);
        All.IsEnabled = count > 0;
        All.IsChecked = selected.Length == 0 ? false : selected.Length == count ? true : null;
        SelectionText.Text = $"已选 {selected.Length} / {_rows.Length}  ·  {selected.Sum(r => r.Image!.Size) / 1024.0:F1} KiB";
        SourceText.Text = _folder ?? (_rows.All(r => r.FullPath == null) ? "选择目录或将 BIN 拖到窗口" :
            "手动选择的固件  ·  悬停文件名查看完整路径");
        if (_ignored > 0) SourceText.Text += $"  ·  已忽略 {_ignored} 个未匹配文件";
        string version = Release.Text;
        bool valid = ReleaseDraft.IsVersion(version);
        OutputName.Text = valid ? $"IC1000-Firmware-{version}.otapkg" : "请填写发布版本";
        ReleaseHint.Text = $"上次发布 {_history.LastRelease}   ·   发布版本用于固件库排序，APP 版本用于判断设备是否需要升级。";
        string? problem = _keyError != null ? $"无法签名，仍可校验已有包。{_keyError}" :
            !valid ? "发布版本须为三段数字，每段 0 至 255。" :
            Version.Parse(version) <= _history.LastRelease ? $"请使用高于 {_history.LastRelease} 的新发布版本，避免导入冲突。" :
            selected.Length == 0 ? "请选择需要发布的模块。" :
            missingVersion != null ? $"请填写{missingVersion.Name}的 APP 版本，每段 0 至 255，例如 1.2.3。" : null;
        Generate.IsEnabled = problem == null;
        Message.Text = (failed == null ? "" : $"{failed.Name}已排除，{failed.Error}  ") +
                       (problem ?? (selected.All(r => !r.Changed) ?
                           "所选 BIN 内容与上次发布相同。仅提高发布版本不会触发设备自动升级。" :
                           "已完成预检。生成后将使用上位机公钥校验固件包。"));
        Message.Foreground = ColorOf(problem != null || failed != null ? "StateWarningInk" : "Muted");
    }

    private void CreatePackage(object sender, RoutedEventArgs e)
    {
        UpdateSummary();
        if (!Generate.IsEnabled) return;
        var selection = _rows.Where(r => r.Selected).ToArray();
        var warnings = selection.Where(r => r.Previous != null &&
            (r.Changed ? Version.Parse(r.VersionText) <= Version.Parse(r.Previous.AppVersion) :
                r.VersionText != r.Previous.AppVersion)).ToArray();

        if (warnings.Length > 0 && MessageBox.Show(this,
            string.Join("\n", warnings.Select(r => $"{r.Name}    APP {r.Previous!.AppVersion} → {r.VersionText}")) +
            "\n\n固件变化但 APP 版本未提高，或同一份 BIN 填写了不同版本。设备可能不会自动升级，或升级后版本校验失败。\n\n确认这是设备实际回报的版本并继续生成？",
            "核对 APP 版本", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var dialog = new SaveFileDialog
        {
            Title = "保存签名固件包", FileName = OutputName.Text, DefaultExt = ".otapkg",
            Filter = "STM32 OTA 固件包 (*.otapkg)|*.otapkg", AddExtension = true, OverwritePrompt = false
        };
        if (_lastOutput != null) dialog.InitialDirectory = Path.GetDirectoryName(_lastOutput)!;
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            using var key = PackageSigner.ReadPublicKey(_pem);
            var verified = ReleaseDraft.Create(key, selection.Select(r => new ReleaseItem(r.Image!, r.VersionText)).ToArray(),
                Release.Text, dialog.FileName);
            _lastOutput = dialog.FileName;
            string suffix = "";
            try { _history.Remember(verified); }
            catch (Exception ex) { suffix = $"  本机发布历史保存失败，{ex.Message}"; }
            foreach (var row in _rows) row.Notify();
            Release.Text = _history.NextRelease();
            ShowFolder.Visibility = Visibility.Visible;
            Message.Foreground = ColorOf("StateSuccessInk");
            Message.Text = $"已生成并验签通过 · {verified.Count} 个模块 · {_lastOutput}{suffix}";
            MessageBox.Show(this, $"固件包已生成并校验通过，共 {verified.Count} 个模块。\n\n{_lastOutput}\n\n双击此文件即可交给上位机导入。{suffix}",
                "生成完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void VerifyPackage(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "STM32 OTA 固件包 (*.otapkg)|*.otapkg" };
        if (dialog.ShowDialog(this) == true) VerifyFile(dialog.FileName);
    }

    private void VerifyFile(string path)
    {
        try
        {
            using var key = PackageSigner.ReadPublicKey(_pem);
            var images = FirmwarePackage.Read(path, key);
            string lines = string.Join("\n", images.Select(i =>
                $"{i.FileName}    发布 {i.Version}    APP {i.AppVersion}    CRC32 {i.Crc32}"));
            MessageBox.Show(this, $"签名和内容校验通过，共 {images.Count} 个模块。\n\n{lines}",
                Path.GetFileName(path), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void RevealPackage(object sender, RoutedEventArgs e)
    {
        if (_lastOutput == null) return;
        try { Process.Start(new ProcessStartInfo(Path.GetDirectoryName(_lastOutput)!) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowError(Exception error) => MessageBox.Show(this, error.Message,
        "固件打包工具", MessageBoxButton.OK, MessageBoxImage.Warning);
}
