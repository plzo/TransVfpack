using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using TransVfpack.Core;

namespace TransVfpack.App;

public partial class MainWindow : Window
{
    private const int MaximumLogCharacters = 280_000;
    private readonly ObservableCollection<InputFileItem> _inputFiles = [];
    private readonly HashSet<string> _knownFiles = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _operationCts;
    private Task? _activeOperation;
    private bool _isConverting;
    private bool _isAdding;
    private bool _isClosingAfterCancel;
    private bool _allowClose;
    private bool _viewReady;
    private bool _smokeTestMode;
    private int _runNumber;
    private int _logCharacters;
    private string? _lastOutputDirectory;

    public ObservableCollection<InputFileItem> InputFiles => _inputFiles;
    private bool IsBusy => _isAdding || _isConverting;
    private bool IsDatasetMode => DatasetModeRadio.IsChecked == true;

    private void InputMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_viewReady || IsBusy) return;
        _inputFiles.Clear(); _knownFiles.Clear();
        if (IsDatasetMode) LabelMeRadio.IsChecked = true;
        UpdateControls();
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        _viewReady = true;
        _smokeTestMode = ((App)Application.Current).SmokeTestImagePath is not null;
        OutputPathTextBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "帧舟输出");
        AddLog("欢迎使用帧舟 VFPack。添加文件后，选择新的空输出目录即可开始。");
        AddLog("输入文件始终只读；图像与标注按原始名称配对，结果清单保存在 report.json。");
        UpdateControls();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (((App)Application.Current).SmokeTestImagePath is not { } screenshotPath)
        {
            // A source/label directory passed to the executable opens dataset mode.
            var inputPaths = Environment.GetCommandLineArgs().Skip(1)
                .Where(path => !path.StartsWith("--", StringComparison.Ordinal)).ToArray();
            if (inputPaths.Length == 1 && Directory.Exists(Path.Combine(inputPaths[0], "source"))
                && Directory.Exists(Path.Combine(inputPaths[0], "label"))) DatasetModeRadio.IsChecked = true;
            if (inputPaths.Length > 0)
            {
                _activeOperation = AddPathsAsync(inputPaths);
                await _activeOperation;
            }
            return;
        }
        // Wait for first layout and the normal dispatcher work; do not touch the conversion API.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(250);
        var exitCode = 0;
        try
        {
            var fullPath = Path.GetFullPath(screenshotPath);
            if (File.Exists(fullPath)) throw new IOException("截图文件已存在，请使用新的 PNG 文件路径。");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            UpdateLayout();
            var dpi = VisualTreeHelper.GetDpi(this);
            var bitmap = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY)),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(this);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"FramePort UI smoke test failed: {ex}");
            exitCode = 1;
        }
        finally
        {
            _allowClose = true;
            Application.Current.Shutdown(exitCode);
        }
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !IsBusy && !_smokeTestMode && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (IsBusy || _smokeTestMode || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            _activeOperation = AddPathsAsync(paths);
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || _smokeTestMode) return;
        var dialog = new OpenFileDialog
        {
            Title = "添加 VFPack 文件",
            Filter = "VFPack 文件 (*.vfpack)|*.vfpack",
            Multiselect = true,
            CheckFileExists = true,
            RestoreDirectory = true
        };
        if (dialog.ShowDialog(this) == true) _activeOperation = AddPathsAsync(dialog.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || _smokeTestMode) return;
        var dialog = new OpenFolderDialog
        {
            Title = IsDatasetMode ? "选择同时包含 source 和 label 的数据集目录" : "选择包含 .vfpack 的文件夹",
            Multiselect = !IsDatasetMode
        };
        if (dialog.ShowDialog(this) == true) _activeOperation = AddPathsAsync(dialog.FolderNames);
    }

    private async Task AddPathsAsync(string[] paths)
    {
        if (IsDatasetMode)
        {
            if (paths.Length != 1 || !Directory.Exists(Path.Combine(paths[0], "source")) || !Directory.Exists(Path.Combine(paths[0], "label")))
            {
                ShowMessage("请选择一个同时包含 source 和 label 的数据集目录。", MessageBoxImage.Warning);
                return;
            }
            string directory = Path.GetFullPath(paths[0]);
            _inputFiles.Clear(); _knownFiles.Clear(); _knownFiles.Add(directory);
            _inputFiles.Add(new InputFileItem(directory));
            AddLog($"目录模式输入：{directory}；目标固定 LabelMe，AQIMG 按页解析，普通图片与已有 JSON 按需复制。");
            UpdateControls();
            return;
        }
        var recursive = RecursiveCheckBox.IsChecked == true;
        _isAdding = true;
        using var cancellation = new CancellationTokenSource();
        _operationCts = cancellation;
        UpdateControls();
        StatusText.Text = "正在添加文件…";
        ProgressText.Text = "扫描文件夹";
        DetailText.Text = recursive ? "包含子目录；不会修改输入文件。" : "仅扫描所选文件夹，不包含子目录。";
        ConversionProgressBar.IsIndeterminate = true;
        try
        {
            // The scanner receives only plain data. No WPF object is accessed by this worker.
            var scan = await Task.Run(() => DiscoverFiles(paths, recursive, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var added = 0;
            foreach (var path in scan.Files)
            {
                if (!_knownFiles.Add(path)) continue;
                _inputFiles.Add(new InputFileItem(path));
                added++;
                if (added % 250 == 0)
                {
                    await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                    cancellation.Token.ThrowIfCancellationRequested();
                }
            }
            AddLog($"已添加 {added} 个 VFPack 文件；列表共 {_inputFiles.Count} 个。" +
                (scan.IgnoredFiles == 0 ? string.Empty : $" 忽略 {scan.IgnoredFiles} 个非 VFPack 文件。"));
            foreach (var warning in scan.Warnings) AddLog($"[扫描警告] {warning}");
            if (scan.Warnings.Count > 0 && !_isClosingAfterCancel)
                ShowMessage("部分路径无法完整扫描，请查看日志后补充这些文件，避免遗漏。", MessageBoxImage.Warning);
            StatusText.Text = "准备就绪";
            ProgressText.Text = $"已选择 {_inputFiles.Count} 个文件";
            DetailText.Text = "确认输出目录与标注格式，然后开始转换。";
        }
        catch (OperationCanceledException)
        {
            AddLog("文件扫描已取消。");
        }
        catch (Exception ex)
        {
            AddLog($"[错误] 添加文件失败：{ex.Message}");
            if (!_isClosingAfterCancel) ShowMessage($"添加文件失败：{ex.Message}", MessageBoxImage.Warning);
        }
        finally
        {
            _operationCts = null;
            _isAdding = false;
            ConversionProgressBar.IsIndeterminate = false;
            UpdateControls();
        }
    }

    private static FileScanResult DiscoverFiles(string[] paths, bool recursive, CancellationToken token)
    {
        var result = new FileScanResult();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(paths.Reverse());
        while (pending.TryPop(out var suppliedPath))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var path = Path.GetFullPath(suppliedPath);
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (string.Equals(Path.GetExtension(path), ".vfpack", StringComparison.OrdinalIgnoreCase))
                    {
                        if (files.Add(path)) result.Files.Add(path);
                    }
                    else result.IgnoredFiles++;
                    continue;
                }

                // Resolve directory links only for cycle detection; keep the user's original paths.
                var identity = path;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    identity = new DirectoryInfo(path).ResolveLinkTarget(true)?.FullName ?? path;
                if (!visitedDirectories.Add(Path.TrimEndingDirectorySeparator(identity))) continue;
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var childAttributes = File.GetAttributes(child);
                        if ((childAttributes & FileAttributes.Directory) != 0)
                        {
                            if (recursive) pending.Push(child);
                        }
                        else if (string.Equals(Path.GetExtension(child), ".vfpack", StringComparison.OrdinalIgnoreCase))
                        {
                            if (files.Add(child)) result.Files.Add(child);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        result.Warnings.Add($"{child}：{ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                result.Warnings.Add($"{suppliedPath}：{ex.Message}");
            }
        }
        return result;
    }

    private void InputListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_viewReady) UpdateControls();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        foreach (var item in InputListBox.SelectedItems.Cast<InputFileItem>().ToArray())
        {
            _knownFiles.Remove(item.FullPath);
            _inputFiles.Remove(item);
        }
        UpdateControls();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy) return;
        _inputFiles.Clear();
        _knownFiles.Clear();
        UpdateControls();
        AddLog("输入列表已清空；不会删除任何文件。");
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy) ChooseOutputDirectory();
    }

    private bool ChooseOutputDirectory()
    {
        var dialog = new OpenFolderDialog { Title = "请选择新的空输出文件夹" };
        if (Directory.Exists(OutputPathTextBox.Text)) dialog.InitialDirectory = OutputPathTextBox.Text;
        if (dialog.ShowDialog(this) != true) return false;
        OutputPathTextBox.Text = dialog.FolderName;
        return true;
    }

    private void OutputPath_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_viewReady) UpdateControls();
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || _smokeTestMode) return;
        _activeOperation = StartConversionAsync();
    }

    private async Task StartConversionAsync()
    {
        if (_inputFiles.Count == 0) return;
        string outputPath;
        while (true)
        {
            try
            {
                var enteredPath = OutputPathTextBox.Text.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(enteredPath) || !Path.IsPathFullyQualified(enteredPath))
                {
                    ShowMessage("请输入完整的输出目录路径，或使用“浏览”选择文件夹。", MessageBoxImage.Warning);
                    return;
                }
                outputPath = Path.GetFullPath(enteredPath);
                if (File.Exists(outputPath))
                {
                    ShowMessage("输出路径指向一个文件，请选择新的空文件夹。", MessageBoxImage.Warning);
                    return;
                }
                if (!Directory.Exists(outputPath) || !Directory.EnumerateFileSystemEntries(outputPath).Any()) break;
                ShowMessage("输出目录中已有内容。为避免覆盖或混淆，请选择一个新的空目录。\n\n不会删除或覆盖已有文件。", MessageBoxImage.Warning);
                if (!ChooseOutputDirectory()) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                ShowMessage($"输出目录不可用：{ex.Message}", MessageBoxImage.Warning);
                return;
            }
        }

        OutputPathTextBox.Text = outputPath;
        var formats = BothFormatsRadio.IsChecked == true
            ? LabelFormats.AqLabel | LabelFormats.LabelMe
            : AqLabelRadio.IsChecked == true ? LabelFormats.AqLabel : LabelFormats.LabelMe;
        var options = new ConversionOptions(_inputFiles.Select(item => item.FullPath).ToArray(), outputPath, formats,
            SplitPagesCheckBox.IsChecked == true ? MultiPageExportMode.Split : MultiPageExportMode.Preserve);
        var datasetOptions = IsDatasetMode ? new DatasetConversionOptions(_inputFiles[0].FullPath, outputPath) : null;
        var openWhenFinished = OpenWhenFinishedCheckBox.IsChecked == true;
        using var cancellation = new CancellationTokenSource();
        _operationCts = cancellation;
        _isConverting = true;
        var run = ++_runNumber;
        _lastOutputDirectory = outputPath;
        UpdateControls();
        ConversionProgressBar.Value = 0;
        ConversionProgressBar.IsIndeterminate = true;
        StatusText.Text = "正在转换";
        ProgressText.Text = "正在读取样本";
        DetailText.Text = datasetOptions != null ? "解析 AQIMG/AQLABEL 并复制普通图片/已有 LabelMe…" : "正在读取 VFPack 数据，请稍候…";
        AddLog($"开始转换：{_inputFiles.Count} 个文件 → {outputPath}");

        var progress = new Progress<ConversionProgress>(update =>
        {
            // Progress<T> posts to this UI synchronization context; ignore stale queued callbacks.
            if (_isConverting && run == _runNumber) OnProgress(update);
        });
        try
        {
            var service = new ConversionService();
            var result = datasetOptions != null
                ? await service.ConvertDatasetAsync(datasetOptions, progress, cancellation.Token)
                : await service.ConvertAsync(options, progress, cancellation.Token);
            HandleResult(result, outputPath, openWhenFinished);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
            DetailText.Text = "已安全停止；已生成的文件保留在输出目录。请使用新的空目录重新转换。";
            AddLog("转换已取消。已完成的输出不会删除。");
        }
        catch (Exception ex)
        {
            StatusText.Text = "转换失败";
            DetailText.Text = "请查看日志，并使用新的空输出目录重试。";
            AddLog($"[错误] 转换失败：{ex.Message}");
            if (!_isClosingAfterCancel) ShowMessage($"转换失败：{ex.Message}\n\n输入文件未被修改。请查看日志与输出目录。", MessageBoxImage.Error);
        }
        finally
        {
            _operationCts = null;
            _isConverting = false;
            ConversionProgressBar.IsIndeterminate = false;
            UpdateControls();
        }
    }

    private void OnProgress(ConversionProgress progress)
    {
        ConversionProgressBar.IsIndeterminate = progress.Total <= 0;
        ConversionProgressBar.Value = progress.Total <= 0 ? 0 : Math.Clamp(progress.Completed * 100d / progress.Total, 0, 100);
        ProgressText.Text = progress.Total <= 0 ? "正在读取样本" : $"{progress.Completed:N0} / {progress.Total:N0} 个样本";
        if (_operationCts?.IsCancellationRequested != true) DetailText.Text = progress.Message;
        if (!string.IsNullOrWhiteSpace(progress.Message)) AddLog(progress.Message);
    }

    private void HandleResult(ConversionResult result, string requestedOutputPath, bool openWhenFinished)
    {
        _lastOutputDirectory = string.IsNullOrWhiteSpace(result.OutputDirectory) ? requestedOutputPath : result.OutputDirectory;
        ConversionProgressBar.IsIndeterminate = false;
        ConversionProgressBar.Value = result.TotalSamples == 0 ? 0 : Math.Clamp(result.ConvertedSamples * 100d / result.TotalSamples, 0, 100);
        StatusText.Text = result.Cancelled ? "已取消" : !result.Success ? "转换存在未完成项" :
            result.TotalSamples == 0 ? "未发现可转换样本" : result.Warnings.Count > 0 ? "转换完成，含警告" : "转换完成";
        ProgressText.Text = $"{result.ConvertedSamples:N0} / {result.TotalSamples:N0} 个样本";
        DetailText.Text = $"完成 {result.ConvertedSamples:N0} 个样本 · {result.Samples.Sum(s => s.Images.Count):N0} 个图像文件 / {result.Samples.Sum(s => s.Pages):N0} 个源页 · 错误 {result.Errors.Count:N0} 项 · 详见 report.json";
        AddLog($"{StatusText.Text}：{result.ConvertedSamples}/{result.TotalSamples} 个样本，错误 {result.Errors.Count} 项，警告 {result.Warnings.Count} 项。");
        foreach (var issue in result.Errors) AddLog(FormatIssue("错误", issue));
        foreach (var issue in result.Warnings) AddLog(FormatIssue("警告", issue));
        AddLog($"结果清单：{Path.Combine(_lastOutputDirectory, "report.json")}");
        if (_isClosingAfterCancel) return;
        if (!result.Success && !result.Cancelled)
            ShowMessage($"部分样本未完成：{result.ConvertedSamples} / {result.TotalSamples}。\n\n请查看日志与 report.json；已生成的输出会保留，输入文件未被修改。", MessageBoxImage.Warning);
        else if (result.TotalSamples == 0 && !result.Cancelled)
            ShowMessage("输入文件中未发现可转换样本，请查看日志与 report.json。", MessageBoxImage.Information);
        if (result.Success && result.TotalSamples > 0 && openWhenFinished) OpenDirectory(_lastOutputDirectory);
    }

    private static string FormatIssue(string kind, ConversionIssue issue) =>
        $"[{kind}] {issue.Package}{(issue.SampleId is null ? string.Empty : $" / 样本 {issue.SampleId}")}：{issue.Message}";

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy || _operationCts?.IsCancellationRequested == true) return;
        _operationCts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消…";
        DetailText.Text = "正在等待当前工作安全结束，请稍候。已完成的输出不会删除。";
        AddLog("已请求取消，正在等待安全停止…");
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || !IsBusy) return;
        e.Cancel = true;
        if (_isClosingAfterCancel) return;
        var message = _isConverting ? "转换尚未完成，确定取消并关闭吗？\n\n将等待转换安全停止，已生成的结果会保留。" : "正在扫描输入文件，确定取消并关闭吗？";
        if (MessageBox.Show(this, message, "确认关闭", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _isClosingAfterCancel = true;
        Cancel_Click(this, new RoutedEventArgs());
        var operation = _activeOperation;
        try
        {
            if (operation is not null) await operation;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastOutputDirectory)) OpenDirectory(_lastOutputDirectory);
    }

    private void OpenDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("输出目录不存在或已被移动。");
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AddLog($"[提示] 无法打开输出目录：{ex.Message}");
            if (!_isClosingAfterCancel) ShowMessage($"无法打开输出目录：{ex.Message}\n\n您可以手动打开：{path}", MessageBoxImage.Information);
        }
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(LogTextBox.Text); }
        catch (Exception ex) { ShowMessage($"无法复制日志，请稍后重试：{ex.Message}", MessageBoxImage.Warning); }
    }

    private void UpdateControls()
    {
        if (!_viewReady) return;
        var canEdit = !IsBusy && !_isClosingAfterCancel;
        InputButtons.IsEnabled = canEdit;
        InputListBox.IsEnabled = canEdit;
        OutputControls.IsEnabled = canEdit;
        FormatControls.IsEnabled = canEdit && !IsDatasetMode;
        SplitPagesCheckBox.IsEnabled = canEdit && !IsDatasetMode;
        VfpackModeRadio.IsEnabled = DatasetModeRadio.IsEnabled = canEdit;
        AddFilesButton.Visibility = IsDatasetMode ? Visibility.Collapsed : Visibility.Visible;
        RecursiveCheckBox.Visibility = IsDatasetMode ? Visibility.Collapsed : Visibility.Visible;
        AddFolderButton.Content = IsDatasetMode ? "选择 source / label 目录" : "添加文件夹";
        InputHintText.Text = IsDatasetMode ? "选择含 source 与 label 的文件夹；输出 LabelMe" : "添加 .vfpack 文件，或拖入文件与文件夹";
        OpenWhenFinishedCheckBox.IsEnabled = canEdit;
        InputCountText.Text = $"{_inputFiles.Count:N0} 个文件";
        EmptyInputHint.Visibility = _inputFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = canEdit && _inputFiles.Count > 0;
        RemoveButton.IsEnabled = canEdit && InputListBox.SelectedItems.Count > 0;
        StartButton.IsEnabled = canEdit && _inputFiles.Count > 0 && !string.IsNullOrWhiteSpace(OutputPathTextBox.Text);
        StartButton.Visibility = IsBusy ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = IsBusy && _operationCts?.IsCancellationRequested != true;
        OpenOutputButton.IsEnabled = !IsBusy && _lastOutputDirectory is not null && Directory.Exists(_lastOutputDirectory);
    }

    private void AddLog(string message)
    {
        // Called only by UI handlers and Progress<T>; conversion/scanning workers never use controls.
        var follow = LogTextBox.VerticalOffset + LogTextBox.ViewportHeight >= LogTextBox.ExtentHeight - 3;
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}\r\n";
        LogTextBox.AppendText(line);
        _logCharacters += line.Length;
        if (_logCharacters > MaximumLogCharacters)
        {
            var retained = LogTextBox.Text[^180_000..];
            var firstLineBreak = retained.IndexOf('\n');
            if (firstLineBreak >= 0) retained = retained[(firstLineBreak + 1)..];
            LogTextBox.Text = "[提示] 为保持流畅，仅显示最近日志；完整结果与问题请查看 report.json。\r\n" + retained;
            _logCharacters = LogTextBox.Text.Length;
        }
        if (follow) LogTextBox.ScrollToEnd();
    }

    internal void ReportUnexpectedException(Exception exception)
    {
        AddLog($"[界面错误] {exception.Message}");
        if (IsBusy) Cancel_Click(this, new RoutedEventArgs());
        ShowMessage($"程序遇到错误：{exception.Message}\n\n请查看日志。输入文件不会被修改；若正在转换，已请求安全取消。", MessageBoxImage.Error);
    }

    private void ShowMessage(string message, MessageBoxImage image) =>
        MessageBox.Show(this, message, "帧舟 VFPack / FramePort", MessageBoxButton.OK, image);

    private sealed class FileScanResult
    {
        public List<string> Files { get; } = [];
        public List<string> Warnings { get; } = [];
        public int IgnoredFiles { get; set; }
    }
}

public sealed class InputFileItem(string fullPath)
{
    public string FullPath { get; } = fullPath;
    public string Name { get; } = Path.GetFileName(fullPath);
    public string Directory { get; } = Path.GetDirectoryName(fullPath) ?? string.Empty;
}
