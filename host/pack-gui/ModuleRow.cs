using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Stm32Ota.Core;

namespace Stm32Ota.Pack;

internal sealed class ModuleRow(InstrumentModule module, ReleaseHistory history) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public InstrumentModule Module => module;
    public string Name => module.Address switch
    {
        107 => "主控板", 108 => "EG 淋洗液", 103 => "高压泵", 109 => "AS160 进样器",
        110 => "Tigger 触发板", _ => module.NodeId
    };
    public string Identity => $"底板 {(ushort)module.Board}  ·  节点 {module.Address}";
    public BinSnapshot? Image { get; private set; }
    public PreviousImage? Previous => history.Find(module.Address);
    public bool Available => Image != null;
    public bool Changed => Available && Image!.Sha256 != Previous?.Sha256;
    public bool HasManifest => Image?.DeclaredVersion != null;
    public string? FullPath { get; private set; }
    public string FileName => Path.GetFileName(FullPath) ?? module.FirmwareName;
    public string SizeText => Image == null ? "—" : $"{Image.Size / 1024.0:F1} KiB";
    public string Crc => Image?.Crc32 ?? "—";
    public string? Error { get; private set; }
    private bool _selected;
    private string _version = "";

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value || !Available) return;
            _selected = value;
            Notify();
        }
    }

    public string VersionText
    {
        get => _version;
        set
        {
            if (_version == value) return;
            _version = value;
            Notify();
        }
    }

    public bool Valid => Available && ReleaseDraft.IsVersion(VersionText);
    public string State => Error != null ? "校验失败" : !Available ? "未添加" :
        !Selected ? "未选择" : !Valid ? "待填版本" : Changed ? "新固件" : "内容相同";

    private string ColorKey => Error != null ? "StateError" : !Selected ? "StateIdle" :
        !Valid ? "StateWarning" : Changed ? "StateSuccess" : "StateActive";
    public Brush StateFill => (Brush)Application.Current.FindResource(ColorKey + "Fill");
    public Brush StateInk => (Brush)Application.Current.FindResource(ColorKey == "StateActive" ? "AccentDark" : ColorKey + "Ink");
    public string Hint => Error ?? (!Available ? $"等待 {module.FirmwareName}" :
        (HasManifest ? "版本来自同名 .bin.json 清单。" : "输入设备实际回报的 APP 版本。") +
        (Previous == null ? "" : $"\n上次发布 {Previous.Version}，APP {Previous.AppVersion}。"));

    public void Load(string? path, string? error = null)
    {
        var old = Image;
        FullPath = path;
        Image = null;
        Error = error;
        if (path != null && error == null)
        {
            try { Image = ReleaseDraft.Inspect(module, path); }
            catch (Exception e) { Error = e.Message; }
        }
        _selected = Available;
        _version = Image?.DeclaredVersion ??
            (Image == null ? "" : old?.Sha256 == Image.Sha256 && old.DeclaredVersion == null ? _version :
                !Changed ? Previous?.AppVersion ?? "" : "");
        Notify();
    }

    public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
