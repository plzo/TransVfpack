using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TransVfpack.Core;

Console.OutputEncoding = Encoding.UTF8;
if (args.Length < 3 || args[0] is not ("convert" or "dataset"))
{
    Console.WriteLine("FramePort.Cli convert <输入文件或目录> <空输出目录> [aqlabel|labelme|both] [preserve|split]");
    Console.WriteLine("FramePort.Cli dataset <含source与label的输入目录> <空输出目录>  （AQIMG/AQLABEL → LabelMe，普通图片/JSON复制）");
    return 2;
}
try
{
    string input = Path.GetFullPath(args[1]);
    string[] inputs = args[0] == "dataset" ? [] : Directory.Exists(input)
        ? Directory.EnumerateFiles(input, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetExtension(p).Equals(".vfpack", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray()
        : [input];
    var formats = args.ElementAtOrDefault(3)?.ToLowerInvariant() switch
    {
        null or "both" => LabelFormats.AqLabel | LabelFormats.LabelMe,
        "aqlabel" => LabelFormats.AqLabel,
        "labelme" => LabelFormats.LabelMe,
        _ => throw new ArgumentException("格式必须为 aqlabel、labelme 或 both。")
    };
    var multiPageMode = args.ElementAtOrDefault(4)?.ToLowerInvariant() switch
    {
        null or "preserve" => MultiPageExportMode.Preserve,
        "split" => MultiPageExportMode.Split,
        _ => throw new ArgumentException("多页方式必须为 preserve（完整保存）或 split（按页拆分）。")
    };
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
    var progress = new Progress<ConversionProgress>(p => Console.WriteLine(p.Message));
    var service = new ConversionService();
    var result = args[0] == "dataset"
        ? await service.ConvertDatasetAsync(new(input, args[2]), progress, cancel.Token)
        : await service.ConvertAsync(new(inputs, args[2], formats, multiPageMode), progress, cancel.Token);
    Console.WriteLine($"成功 {result.ConvertedSamples}/{result.TotalSamples} 个样本，输出 {result.Samples.Sum(s => s.Images.Count)} 个图像文件 / {result.Samples.Sum(s => s.Pages)} 个源页，错误 {result.Errors.Count}，提示 {result.Warnings.Count}。");
    foreach (var warning in result.Warnings) Console.WriteLine($"[提示] 样本 {warning.SampleId}: {warning.Message}");
    foreach (var error in result.Errors) Console.Error.WriteLine($"{error.Package} / {error.SampleId}: {error.Message}");
    Console.WriteLine($"报告：{Path.Combine(result.OutputDirectory, "report.json")}");
    return result.Success ? 0 : result.Cancelled ? 3 : 1;
}
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
