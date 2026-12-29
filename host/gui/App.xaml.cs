using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Stm32Ota.Core;

namespace Stm32Ota.Gui;

public partial class App : Application
{
#if OTA_INTERNAL_TEST
    internal const string Channel = "STM32 OTA 联调版";
#else
    internal const string Channel = "STM32 OTA";
#endif

    private EventWaitHandle? _libraryChanged;
    private RegisteredWaitHandle? _subscription;
    private readonly string _localData;

    public App() : this(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) { }

    internal App(string localData) => _localData = localData;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Opening a package must never start another serial probe or interrupt a transfer.
        string? package = e.Args switch
        {
            ["--import", var path] => path,
            [var path] => path,
            _ => null
        };
        if (e.Args.Length > 0 && (package is null ||
            !string.Equals(Path.GetExtension(package), ".otapkg", StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show("请选择一个 .otapkg 离线固件包。", Channel, MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(2);
            return;
        }

        using var key = typeof(App).Assembly.GetManifestResourceStream("FirmwarePublic.pem")!;
        using var reader = new StreamReader(key);
        string pem = reader.ReadToEnd().Trim().ReplaceLineEndings("\n");
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pem)))[..16];
        var library = new FirmwareLibrary(Path.Combine(_localData, Channel, "Firmware", fingerprint), pem);
        var messages = new List<string>();
        string? problem = null;
        try
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "Firmware", "Bundled.otapkg");
            if (File.Exists(bundled))
                messages.Add($"安装包固件 · {library.Import(bundled)}");
            else
                library.Reload();
        }
        catch (Exception error) when (FirmwareLibrary.IsFileError(error))
        {
            problem = $"预装固件加载失败 · {error.Message}";
            try { library.Reload(); }
            catch (Exception retry) when (FirmwareLibrary.IsFileError(retry))
            {
                problem += $"\n本地固件库读取失败 · {retry.Message}";
            }
        }

        if (package is not null)
        {
            try
            {
                messages.Add($"已导入 {Path.GetFileName(package)} · {library.Import(package)}");
            }
            catch (Exception error) when (FirmwareLibrary.IsFileError(error))
            {
                MessageBox.Show(error.Message, "离线固件包未导入", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
        }

        _libraryChanged = new EventWaitHandle(false, EventResetMode.AutoReset,
            $@"Local\Stm32Ota.Library.{fingerprint}", out bool first);
        if (!first)
        {
            _libraryChanged.Set();
            if (package is not null)
                MessageBox.Show(messages[^1], Channel, MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        var window = new MainWindow(library, package is not null);
        MainWindow = window;
        window.Show();
        window.ShowLibraryStatus(messages, problem, package is not null);
        _subscription = ThreadPool.RegisterWaitForSingleObject(_libraryChanged,
            (_, _) => Dispatcher.BeginInvoke(window.OnLibraryChanged), null, Timeout.Infinite, false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _subscription?.Unregister(null);
        _libraryChanged?.Dispose();
        base.OnExit(e);
    }
}
