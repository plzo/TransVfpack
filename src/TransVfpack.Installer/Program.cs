using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TransVfpack.Installer;

public sealed class InstallerApp : Application
{
    [STAThread]
    public static void Main(string[] args)
    {
        var app = new InstallerApp();
        app.Run(new InstallerWindow(args));
    }
}

internal sealed class InstallerWindow : Window
{
    private readonly StackPanel _page = new();
    private readonly Button _next = new() { Width = 100, Padding = new Thickness(8), IsDefault = true };
    private readonly Button _back = new() { Content = "取消", Width = 90, Padding = new Thickness(8), Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBox _path = new() { Padding = new Thickness(7), FontSize = 14 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 10) };
    private readonly ProgressBar _progress = new() { Height = 8, Minimum = 0, Maximum = 100 };
    private readonly bool _uninstall;
    private readonly bool _upgrade;
    private int _step;
    private bool _busy;

    internal InstallerWindow(string[] args)
    {
        _uninstall = args.Length >= 2 && args[0].Equals("--uninstall", StringComparison.OrdinalIgnoreCase);
        _path.Text = _uninstall ? args[1] : InstallerOperations.GetDefaultInstallPath();
        _upgrade = !_uninstall && InstallerOperations.HasRegisteredInstallation();
        Title = _uninstall ? "FramePort / 帧舟 VFPack — 卸载" : _upgrade
            ? "FramePort / 帧舟 VFPack — 原目录更新" : "FramePort / 帧舟 VFPack — 安装向导";
        Width = 660;
        Height = 430;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Background = new SolidColorBrush(Color.FromRgb(246, 248, 251));
        var root = new Grid { Margin = new Thickness(32) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new TextBlock { Text = "FramePort  /  帧舟 VFPack", FontSize = 27, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(23, 58, 92)), Margin = new Thickness(0, 0, 0, 22) };
        root.Children.Add(title);
        Grid.SetRow(_page, 1);
        root.Children.Add(_page);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_back);
        buttons.Children.Add(_next);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);
        Content = root;
        _back.Click += (_, _) => { if (_step == 1 && !_uninstall) { _step = 0; ShowPage(); } else Close(); };
        _next.Click += async (_, _) => await NextAsync();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        ShowPage();
        if (args.Length == 2 && args[0] == "--smoke-test")
        {
            Loaded += async (_, _) =>
            {
                try
                {
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    UpdateLayout();
                    var image = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    image.Render(this);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(image));
                    using var output = File.Create(Path.GetFullPath(args[1]));
                    png.Save(output);
                    Application.Current.Shutdown(0);
                }
                catch { Application.Current.Shutdown(1); }
            };
        }
    }

    private void ShowPage()
    {
        _page.Children.Clear();
        _back.Content = _step == 1 && !_uninstall ? "上一步" : "取消";
        if (_uninstall)
        {
            AddText("卸载确认", 20);
            AddText("只删除安装清单中未被修改的程序文件，不递归删除目录，也不会删除转换生成的图像和标注。卸载程序 Uninstall.exe 将保留。\n\n安装目录：" + _path.Text);
            _next.Content = "确认卸载";
        }
        else if (_step == 0)
        {
            AddText(_upgrade ? "已找到原安装，直接更新" : "欢迎使用安装向导", 20);
            AddText(_upgrade
                ? "将直接更新到原安装目录，无需卸载或重新选择位置：\n" + _path.Text + "\n\n请先关闭 FramePort。更新会保留图像、标注及其他用户文件，失败时回滚本次程序文件更改。\n\n点击“在原目录更新”开始。"
                : "将 VFPack 转换为原始图像与 AQLABEL / LabelMe 标注。\n\n此安装包包含完整运行环境，无需安装 .NET、Python 或其他软件。仅为当前用户安装，不请求管理员权限，不访问网络。\n\n点击“下一步”选择安装目录。");
            _next.Content = _upgrade ? "在原目录更新" : "下一步";
            _next.Width = _upgrade ? 130 : 100;
        }
        else
        {
            AddText("选择安装位置", 20);
            AddText("已安装时自动沿用登记目录，安全校验通过后原位升级；首次安装请选择全新目录。升级仅替换未修改的程序文件，不删除图像、标注、配置或其他用户数据。请先关闭正在运行的 FramePort。");
            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 8) };
            var browse = new Button { Content = "浏览…", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            if (_path.Parent is Panel oldParent) oldParent.Children.Remove(_path);
            row.Children.Add(_path);
            browse.Click += (_, _) =>
            {
                var picker = new OpenFolderDialog { Title = "选择父文件夹（已有安装请保留预填位置）" };
                if (picker.ShowDialog(this) == true) _path.Text = Path.Combine(picker.FolderName, "FramePort");
            };
            _page.Children.Add(row);
            AddText("支持中文路径。安装完成后创建桌面和开始菜单快捷方式。");
            _next.Content = "开始安装";
        }
    }

    private void AddText(string text, double size = 14) => _page.Children.Add(new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Foreground = new SolidColorBrush(Color.FromRgb(48, 62, 77)) });

    private async Task NextAsync()
    {
        if (_step == 3) { Close(); return; }
        if (!_uninstall && !_upgrade && _step == 0) { _step = 1; ShowPage(); return; }
        var requestedPath = _path.Text;
        _busy = true;
        _next.IsEnabled = _back.IsEnabled = false;
        _page.Children.Clear();
        AddText(_uninstall ? "正在卸载" : "正在安装", 20);
        if (_status.Parent is Panel oldStatusParent) oldStatusParent.Children.Remove(_status);
        if (_progress.Parent is Panel oldProgressParent) oldProgressParent.Children.Remove(_progress);
        _page.Children.Add(_status);
        _page.Children.Add(_progress);
        void Report(string text, int value) => Dispatcher.Invoke(() => { _status.Text = text; _progress.Value = value; });
        try
        {
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try { completion.SetResult(_uninstall ? InstallerOperations.Uninstall(requestedPath, Report) : InstallerOperations.Install(requestedPath, Report)); }
                catch (Exception ex) { completion.SetException(ex); }
            }) { IsBackground = true };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            _status.Text = await completion.Task;
            _progress.Value = 100;
            _step = 3;
            _next.Content = "完成";
            _back.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "FramePort — 操作未完成", MessageBoxButton.OK, MessageBoxImage.Error);
            ShowPage();
        }
        finally { _busy = false; _next.IsEnabled = _back.IsEnabled = true; }
    }
}

internal sealed class PayloadFile
{
    public string Path { get; set; } = string.Empty;
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

internal sealed class PayloadIndex
{
    public int FormatVersion { get; set; }
    public string Product { get; set; } = string.Empty;
    public List<PayloadFile> Files { get; set; } = new();
}

internal sealed class InstallManifest
{
    public int FormatVersion { get; set; } = 1;
    public string Product { get; set; } = "FramePort";
    public string InstallDirectory { get; set; } = string.Empty;
    public List<PayloadFile> Files { get; set; } = new();
    public PayloadFile? Uninstaller { get; set; }
    public List<string> Shortcuts { get; set; } = new();
}

internal sealed class InstallChange
{
    public string Relative { get; init; } = string.Empty;
    public PayloadFile After { get; set; } = new();
    public PayloadFile? Before { get; init; }
    public string? BackupPath { get; set; }
    public bool Written { get; set; }
}

internal static class InstallerOperations
{
    private const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FramePort";
    private const string ManifestName = "frameport.install.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static string InstallerDisplayVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? throw new IOException("无法读取安装包版本。");

    internal static bool HasRegisteredInstallation()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        return key is not null;
    }

    internal static string GetDefaultInstallPath()
    {
        // Opening the wizard is read-only; registration changes only after an explicit install.
        try { if (GetRegisteredInstallPath() is { } registered) return registered; }
        catch { /* An unreadable/stale registration is checked again and blocks actual installation. */ }
        return Directory.Exists(@"D:\") ? @"D:\yang.xie\software\FramePort" : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FramePort");
    }

    private static string? GetRegisteredInstallPath()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
        if (key is null) return null;
        if (key.GetValue("InstallLocation") is not string location) throw new IOException("FramePort 安装登记缺少有效目录，请先检查原安装，未改动文件。");
        return NormalizeInstallPath(location);
    }

    internal static string Install(string requestedPath, Action<string, int> report)
    {
        var destination = NormalizeInstallPath(requestedPath);
        var parent = Directory.GetParent(destination)?.FullName ?? throw new IOException("安装目录无效。");
        EnsureSafePath(destination);
        var registered = GetRegisteredInstallPath();
        if (registered is not null && !PathsEqual(registered, destination)) throw new IOException("当前用户已有 FramePort 安装，请保留原登记目录进行升级：\n" + registered);
        var index = ReadPayloadIndex();
        if (registered is not null) return Upgrade(destination, index, report);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("目录已存在但未登记为本产品安装。为保护已有文件，请选择全新目录；不会接管任意已有目录。");
        Directory.CreateDirectory(parent);
        EnsureSafePath(parent);
        var staging = Path.Combine(parent, ".FramePort-installing-" + Guid.NewGuid().ToString("N"));
        var manifest = new InstallManifest { InstallDirectory = destination, Files = index.Files };
        var processPath = Environment.ProcessPath ?? throw new IOException("无法定位安装程序自身。");
        EnsureSafePath(processPath);
        var moved = false;
        try
        {
            Directory.CreateDirectory(staging);
            report("正在校验并解压程序文件…", 10);
            ExtractPayload(staging, index, report);
            File.Copy(processPath, Path.Combine(staging, "Uninstall.exe"), false);
            manifest.Uninstaller = DescribeFile(Path.Combine(staging, "Uninstall.exe"), "Uninstall.exe");
            WriteManifest(staging, manifest);
            EnsureSafePath(destination);
            report("正在放置安装目录…", 80);
            Directory.Move(staging, destination);
            moved = true;
            report("正在创建快捷方式…", 88);
            var warnings = CreateShortcuts(destination, manifest);
            WriteManifest(destination, manifest);
            report("正在登记当前用户卸载信息…", 95);
            RegisterUninstall(destination);
            return warnings.Count == 0 ? "安装完成。请通过桌面或开始菜单启动 FramePort。" : "安装完成。以下快捷方式未创建（已有同名文件或系统限制）：\n" + string.Join("\n", warnings);
        }
        catch (Exception ex)
        {
            var cleanupRoot = moved ? destination : staging;
            try
            {
                if (moved) { RemoveShortcuts(destination, manifest); RemoveRegistration(destination); }
                CleanupWrittenFiles(cleanupRoot, index, processPath);
            }
            catch { }
            throw new IOException("安装未完成：" + ex.Message + "\n如目录中残留文件，请检查后手动处理：" + cleanupRoot, ex);
        }
    }

    private static string Upgrade(string destination, PayloadIndex index, Action<string, int> report)
    {
        if (!Directory.Exists(destination)) throw new IOException("已登记的安装目录不存在，请先检查原安装，未改动文件。");
        var (previous, manifestSnapshot) = ReadUpgradeManifest(destination);
        var previousFiles = previous.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var workspace = Path.Combine(Directory.GetParent(destination)!.FullName, ".FramePort-updating-" + Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(workspace, "new");
        var backup = Path.Combine(workspace, "backup");
        var changes = new List<InstallChange>();
        var createdDirectories = new List<string>();
        var committed = false;
        var retainBackups = false;
        try
        {
            EnsureSafePath(workspace);
            Directory.CreateDirectory(staging);
            EnsureSafePath(staging);
            report("正在完整校验新版程序，原安装尚未改动…", 5);
            ExtractPayload(staging, index, report);
            var processPath = Environment.ProcessPath ?? throw new IOException("无法定位安装程序自身。");
            EnsureSafePath(processPath);
            var uninstaller = SafeChild(staging, "Uninstall.exe");
            File.Copy(processPath, uninstaller, false);
            var manifest = new InstallManifest { InstallDirectory = destination, Files = index.Files, Uninstaller = DescribeFile(uninstaller, "Uninstall.exe"), Shortcuts = new List<string>(previous.Shortcuts) };
            WriteManifest(staging, manifest);

            // New index restricts replaceable paths, not old hashes; validate old bytes against OLD manifest.
            foreach (var file in index.Files)
            {
                previousFiles.TryGetValue(file.Path, out var oldFile);
                changes.Add(PlanChange(destination, file, oldFile));
            }
            var oldUninstallerPath = SafeChild(destination, "Uninstall.exe");
            EnsureSafePath(oldUninstallerPath);
            // 1.0.0 omitted this hash. Only an already-registered, manifest-validated installation
            // gets the legacy exception: snapshot and back up its Uninstall.exe before replacing it.
            var oldUninstaller = previous.Uninstaller ?? (File.Exists(oldUninstallerPath) ? DescribeFile(oldUninstallerPath, "Uninstall.exe") : null);
            changes.Add(PlanChange(destination, manifest.Uninstaller!, oldUninstaller));
            changes.Add(PlanChange(destination, DescribeFile(SafeChild(staging, ManifestName), ManifestName), manifestSnapshot));
            if (GetRegisteredInstallPath() is not { } registered || !PathsEqual(registered, destination)) throw new IOException("安装登记已变化，未改动原安装，请重新运行安装包。");

            // All existing targets are backed up before the first replacement.
            report("正在备份原程序文件…", 77);
            foreach (var change in changes.Where(c => c.Before is not null))
            {
                var target = SafeChild(destination, change.Relative);
                VerifyUnchangedTarget(target, change.Before);
                var copy = SafeChild(backup, change.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                EnsureSafePath(copy);
                File.Copy(target, copy, false);
                if (!FileMatches(copy, change.Before!)) throw new IOException("原程序在备份期间发生变化：" + change.Relative);
                change.BackupPath = copy;
            }
            report("正在更新程序文件，请勿关闭安装包…", 82);
            foreach (var change in changes)
            {
                var target = SafeChild(destination, change.Relative);
                VerifyUnchangedTarget(target, change.Before);
                CreateTrackedParents(target, createdDirectories);
                EnsureSafePath(target);
                File.Move(SafeChild(staging, change.Relative), target, change.Before is not null);
                change.Written = true;
            }
            committed = true;
            try
            {
                report("正在更新快捷方式和当前用户卸载信息…", 95);
                var warnings = CreateShortcuts(destination, manifest);
                WriteManifest(destination, manifest);
                RegisterUninstall(destination);
                return warnings.Count == 0 ? "升级完成，已沿用原安装目录；图像、标注、配置和其他用户文件均保留。"
                    : "升级完成，用户数据均保留。以下快捷方式未创建：\n" + string.Join("\n", warnings);
            }
            catch (Exception ex)
            {
                // Files are complete: report incomplete registration accurately rather than fake rollback/success.
                throw new IOException("程序文件已升级完成，用户数据均保留，但快捷方式或卸载登记未完成。请关闭软件后重新运行安装包修复登记。\n" + ex.Message, ex);
            }
        }
        catch (Exception ex) when (!committed)
        {
            var problems = RollbackUpgrade(destination, changes, createdDirectories);
            retainBackups = problems.Count != 0;
            throw new IOException("升级未完成。请关闭正在运行的 FramePort（包括命令行及卸载程序）后重试，不会自动终止任何进程。\n" + ex.Message
                + (retainBackups ? "\n部分文件无法安全回滚，已保留备份，请勿删除：" + backup + "\n" + string.Join("\n", problems)
                    : "\n本次已写入的程序文件已回滚；未删除用户数据。"), ex);
        }
        finally { if (!retainBackups) CleanupUpgradeWorkspace(workspace, index); }
    }

    private static (InstallManifest Manifest, PayloadFile Snapshot) ReadUpgradeManifest(string root)
    {
        var path = SafeChild(root, ManifestName);
        EnsureSafePath(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) throw new IOException("已登记目录缺少有效安装清单，拒绝覆盖任何文件。");
        var bytes = File.ReadAllBytes(path);
        var manifest = JsonSerializer.Deserialize<InstallManifest>(bytes, JsonOptions) ?? throw new InvalidDataException("原安装清单损坏。");
        if (manifest.FormatVersion != 1 || manifest.Product != "FramePort" || !PathsEqual(manifest.InstallDirectory, root)
            || manifest.Files is null || manifest.Files.Count == 0 || manifest.Files.Count > 20000 || manifest.Shortcuts is null || manifest.Shortcuts.Count > 2)
            throw new InvalidDataException("原安装清单与本产品或登记目录不匹配，拒绝升级。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (!ValidFileDescription(file) || !seen.Add(file.Path) || file.Path.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) || file.Path.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("原安装清单包含无效或重复的程序文件。");
        }
        if (!seen.Contains("FramePort.exe") || !seen.Contains("FramePort.Cli.exe")
            || manifest.Shortcuts.Any(p => !ShortcutLocations().Any(allowed => PathsEqual(p, allowed)))
            || (manifest.Uninstaller is not null && (!ValidFileDescription(manifest.Uninstaller) || !manifest.Uninstaller.Path.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("原安装清单不完整或包含无效卸载程序/快捷方式。");
        return (manifest, new PayloadFile { Path = ManifestName, Length = bytes.LongLength, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
    }

    private static bool ValidFileDescription(PayloadFile? file) => file is not null && ValidRelative(file.Path) && file.Length >= 0 && file.Sha256 is { Length: 64 } && file.Sha256.All(Uri.IsHexDigit);

    private static PayloadFile DescribeFile(string path, string relative)
    {
        EnsureSafePath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new PayloadFile { Path = relative, Length = stream.Length, Sha256 = Convert.ToHexString(SHA256.HashData(stream)) };
    }

    private static InstallChange PlanChange(string root, PayloadFile after, PayloadFile? allowedBefore)
    {
        var target = SafeChild(root, after.Path);
        EnsureSafePath(target);
        if (Directory.Exists(target)) throw new IOException("目标程序路径已是目录，拒绝覆盖：" + after.Path);
        PayloadFile? before = null;
        if (File.Exists(target))
        {
            if (allowedBefore is null || !FileMatches(target, allowedBefore)) throw new IOException("文件不属于原程序清单或已被修改，拒绝覆盖：" + after.Path);
            before = allowedBefore;
        }
        return new InstallChange { Relative = after.Path, After = after, Before = before };
    }

    private static void VerifyUnchangedTarget(string path, PayloadFile? before)
    {
        EnsureSafePath(path);
        if (Directory.Exists(path) || (before is null ? File.Exists(path) : !File.Exists(path) || !FileMatches(path, before)))
            throw new IOException("目标文件发生变化，已停止以保护用户文件：" + path);
    }

    private static void CreateTrackedParents(string path, List<string> created)
    {
        var pending = new Stack<string>();
        for (var parent = Path.GetDirectoryName(path); parent is not null && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
        {
            EnsureSafePath(parent);
            if (File.Exists(parent)) throw new IOException("程序子目录被文件占用：" + parent);
            pending.Push(parent);
        }
        while (pending.TryPop(out var directory))
        {
            EnsureSafePath(directory);
            Directory.CreateDirectory(directory);
            created.Add(directory);
            EnsureSafePath(directory);
        }
    }

    private static List<string> RollbackUpgrade(string root, List<InstallChange> changes, List<string> createdDirectories)
    {
        var problems = new List<string>();
        foreach (var change in changes.Where(c => c.Written).Reverse())
        {
            try
            {
                var target = SafeChild(root, change.Relative);
                EnsureSafePath(target);
                if (Directory.Exists(target) || (File.Exists(target) && !FileMatches(target, change.After))) throw new IOException("文件已变化，未覆盖：" + change.Relative);
                if (change.Before is not null)
                {
                    if (change.BackupPath is null) throw new IOException("缺少回滚备份：" + change.Relative);
                    EnsureSafePath(change.BackupPath);
                    if (!FileMatches(change.BackupPath, change.Before)) throw new IOException("回滚备份校验失败：" + change.Relative);
                    File.Move(change.BackupPath, target, true);
                }
                else if (File.Exists(target)) File.Delete(target);
            }
            catch (Exception ex) { problems.Add(ex.Message); }
        }
        foreach (var directory in createdDirectories.AsEnumerable().Reverse())
        {
            try { EnsureSafePath(directory); if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false); } catch { }
        }
        return problems;
    }

    private static void CleanupUpgradeWorkspace(string workspace, PayloadIndex index)
    {
        // Only known workspace files and their empty parents; never recurse-delete user trees.
        var relatives = index.Files.Select(f => f.Path).Concat(new[] { "Uninstall.exe", ManifestName }).ToArray();
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workspace };
        foreach (var area in new[] { "new", "backup" })
        {
            var root = Path.Combine(workspace, area);
            directories.Add(root);
            foreach (var relative in relatives)
            {
                var file = SafeChild(root, relative);
                try { EnsureSafePath(file); if (File.Exists(file)) File.Delete(file); } catch { }
                for (var parent = Path.GetDirectoryName(file); parent is not null && !PathsEqual(parent, workspace); parent = Path.GetDirectoryName(parent)) directories.Add(parent);
            }
        }
        foreach (var directory in directories.OrderByDescending(p => p.Length))
        {
            try { EnsureSafePath(directory); if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false); } catch { }
        }
    }

    internal static string Uninstall(string requestedPath, Action<string, int> report)
    {
        var root = NormalizeInstallPath(requestedPath);
        EnsureSafePath(root);
        var manifestPath = SafeChild(root, ManifestName);
        EnsureSafePath(manifestPath);
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 16 * 1024 * 1024) throw new IOException("未找到有效安装清单，未删除任何文件。");
        var manifest = JsonSerializer.Deserialize<InstallManifest>(File.ReadAllText(manifestPath), JsonOptions) ?? throw new InvalidDataException("安装清单无效。");
        if (manifest.FormatVersion != 1 || manifest.Product != "FramePort" || !PathsEqual(manifest.InstallDirectory, root)) throw new InvalidDataException("安装清单与目录不匹配，已停止。");
        var trusted = ReadPayloadIndex().Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        if (manifest.Files is null || manifest.Shortcuts is null || manifest.Files.Count > trusted.Count || manifest.Shortcuts.Count > 2) throw new InvalidDataException("安装清单无效。");
        foreach (var file in manifest.Files)
        {
            if (!trusted.TryGetValue(file.Path, out var expected) || file.Length != expected.Length || !file.Sha256.Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装文件清单被修改，未删除任何文件。");
            _ = SafeChild(root, file.Path);
        }
        report("正在移除本安装的快捷方式…", 15);
        RemoveShortcuts(root, manifest);
        var retained = new List<string>();
        for (var i = 0; i < manifest.Files.Count; i++)
        {
            var file = manifest.Files[i];
            report("正在移除：" + file.Path, 20 + 70 * i / Math.Max(1, manifest.Files.Count));
            try
            {
                var full = SafeChild(root, file.Path);
                EnsureSafePath(full);
                if (!File.Exists(full)) continue;
                if (!FileMatches(full, file)) { retained.Add(file.Path); continue; }
                File.Delete(full);
            }
            catch { retained.Add(file.Path); }
        }
        report("正在清理卸载登记…", 95);
        RemoveRegistration(root);
        if (retained.Count == 0) { EnsureSafePath(manifestPath); File.Delete(manifestPath); }
        return retained.Count == 0
            ? "卸载完成。转换数据与目录均保留；Uninstall.exe 为正在运行的卸载程序，请关闭后按需手动删除。"
            : "卸载完成，已修改或无法安全删除的文件已保留（" + retained.Count + " 个）。转换数据、卸载清单与 Uninstall.exe 均保留，可检查后手动处理。";
    }

    private static PayloadIndex ReadPayloadIndex()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FramePort.Payload.json") ?? throw new IOException("安装包缺少文件校验索引，请重新构建。");
        var index = JsonSerializer.Deserialize<PayloadIndex>(stream, JsonOptions) ?? throw new InvalidDataException("内置文件索引损坏。");
        if (index.FormatVersion != 1 || index.Product != "FramePort" || index.Files is null || index.Files.Count == 0) throw new InvalidDataException("内置文件索引无效。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in index.Files)
        {
            if (!ValidRelative(file.Path) || !seen.Add(file.Path) || file.Length < 0 || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit) || file.Path.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) || file.Path.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("内置文件索引包含无效路径或校验值。");
        }
        if (!seen.Contains("FramePort.exe") || !seen.Contains("FramePort.Cli.exe")) throw new InvalidDataException("安装包缺少主程序或命令行程序。");
        return index;
    }

    private static void ExtractPayload(string root, PayloadIndex index, Action<string, int> report)
    {
        var expected = index.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FramePort.Payload.zip") ?? throw new IOException("安装包缺少程序文件。");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count != expected.Count) throw new InvalidDataException("安装包文件数量不匹配。");
        foreach (var entry in archive.Entries)
        {
            var relative = entry.FullName.Replace('\\', '/');
            if (!ValidRelative(relative) || !expected.TryGetValue(relative, out var file) || !extracted.Add(relative) || entry.Length != file.Length) throw new InvalidDataException("安装包存在额外、重复或损坏的文件：" + relative);
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("安装包包含不允许的链接文件。");
            var full = SafeChild(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            EnsureSafePath(full);
            using (var input = entry.Open())
            using (var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                long length = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    length += read;
                    if (length > file.Length) throw new InvalidDataException("文件解压大小超出索引。");
                    output.Write(buffer, 0, read);
                }
            }
            if (!FileMatches(full, file)) throw new InvalidDataException("文件校验失败：" + relative);
            report("正在校验：" + relative, 10 + 65 * extracted.Count / expected.Count);
        }
    }

    private static bool FileMatches(string path, PayloadFile expected)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return stream.Length == expected.Length && Convert.ToHexString(SHA256.HashData(stream)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeInstallPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("请选择本机磁盘中的完整安装路径。");
        var full = Path.GetFullPath(path.Trim()).TrimEnd('\\', '/');
        if (full.Length <= 3 || full.Equals(Path.GetPathRoot(full)?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) throw new IOException("不能安装到磁盘根目录。");
        return full;
    }

    private static bool ValidRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains('\\') || path.Contains(':')) return false;
        return path.Split('/').All(part => part.Length > 0 && part != "." && part != ".." && !part.EndsWith('.') && !part.EndsWith(' ') && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !IsDeviceName(part));
    }

    private static bool IsDeviceName(string part)
    {
        var name = part.Split('.')[0].ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" || (name.Length == 4 && (name.StartsWith("COM") || name.StartsWith("LPT")) && name[3] is >= '1' and <= '9');
    }

    private static string SafeChild(string root, string relative)
    {
        if (!ValidRelative(relative)) throw new IOException("清单路径无效：" + relative);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("路径越界，已停止。");
        return full;
    }

    private static void EnsureSafePath(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? throw new IOException("路径无效。");
        foreach (var part in full[current.Length..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("路径包含重解析点，为避免误删或越界已停止：" + current);
                if ((attributes & FileAttributes.Directory) == 0 && !PathsEqual(current, full)) throw new IOException("程序路径的父目录被文件占用：" + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static bool PathsEqual(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void WriteManifest(string root, InstallManifest manifest)
    {
        var target = SafeChild(root, ManifestName);
        EnsureSafePath(target);
        var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) JsonSerializer.Serialize(output, manifest, JsonOptions);
        File.Move(temporary, target, true);
    }

    private static string[] ShortcutLocations() => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FramePort.lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FramePort.lnk")
    };

    private static List<string> CreateShortcuts(string root, InstallManifest manifest)
    {
        var warnings = new List<string>();
        foreach (var path in ShortcutLocations())
        {
            object? shell = null;
            object? link = null;
            try
            {
                EnsureSafePath(path);
                if (File.Exists(path) || Directory.Exists(path)) { warnings.Add(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("WScript.Shell 不可用。"));
                dynamic dynamicShell = shell!;
                link = dynamicShell.CreateShortcut(path);
                dynamic shortcut = link;
                shortcut.TargetPath = Path.Combine(root, "FramePort.exe");
                shortcut.WorkingDirectory = root;
                shortcut.Description = "帧舟 FramePort VFPack 转换工具";
                shortcut.Save();
                if (!manifest.Shortcuts.Any(p => PathsEqual(p, path))) manifest.Shortcuts.Add(path);
                WriteManifest(root, manifest);
            }
            catch { warnings.Add(path); }
            finally { if (link is not null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link); if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell); }
        }
        return warnings;
    }

    private static void RemoveShortcuts(string root, InstallManifest manifest)
    {
        var allowed = ShortcutLocations();
        foreach (var path in manifest.Shortcuts)
        {
            object? shell = null;
            object? link = null;
            try
            {
                if (!allowed.Any(p => PathsEqual(p, path))) continue;
                EnsureSafePath(path);
                if (!File.Exists(path)) continue;
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
                dynamic dynamicShell = shell!;
                link = dynamicShell.CreateShortcut(path);
                dynamic shortcut = link;
                string target = shortcut.TargetPath;
                if (PathsEqual(target, Path.Combine(root, "FramePort.exe"))) File.Delete(path);
            }
            catch { }
            finally { if (link is not null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link); if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell); }
        }
    }

    private static void RegisterUninstall(string root)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, true) ?? throw new IOException("无法登记当前用户卸载信息。");
        key.SetValue("InstallLocation", root);
        key.SetValue("DisplayName", "FramePort / 帧舟 VFPack");
        key.SetValue("DisplayVersion", InstallerDisplayVersion);
        key.SetValue("Publisher", "FramePort");
        key.SetValue("DisplayIcon", Path.Combine(root, "FramePort.exe"));
        key.SetValue("UninstallString", "\"" + Path.Combine(root, "Uninstall.exe") + "\" --uninstall \"" + root + "\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void RemoveRegistration(string root)
    {
        var remove = false;
        using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath))
        {
            if (key?.GetValue("InstallLocation") is string location) remove = PathsEqual(location, root);
        }
        if (remove) Registry.CurrentUser.DeleteSubKey(RegistryPath, false);
    }

    private static void CleanupWrittenFiles(string root, PayloadIndex index, string processPath)
    {
        if (!Directory.Exists(root)) return;
        EnsureSafePath(root);
        var allowed = index.Files.Select(file => file.Path)
            .Concat(new[] { "Uninstall.exe", ManifestName })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in allowed)
        {
            var full = SafeChild(root, relative);
            try
            {
                EnsureSafePath(full);
                if (File.Exists(full) && !PathsEqual(full, processPath)) File.Delete(full);
            }
            catch { }
        }
        // Never recurse-delete the destination: remove only empty directories we created.
        RemoveEmptyDirectories(root);
    }

    private static void RemoveEmptyDirectories(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            try
            {
                EnsureSafePath(directory);
                RemoveEmptyDirectories(directory);
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false);
            }
            catch { }
        }
        try { if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root, false); } catch { }
    }
}
