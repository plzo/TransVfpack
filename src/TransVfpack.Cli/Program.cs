using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TransVfpack.Core;

Console.OutputEncoding = Encoding.UTF8;
if (args.Length < 3 || args[0] != "convert")
{
    Console.WriteLine("FramePort.Cli convert <输入文件或目录> <空输出目录> [aqlabel|labelme|both]");
    return 2;
}
try
{
    string input = Path.GetFullPath(args[1]);
    string[] inputs = Directory.Exists(input)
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
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
    var result = await new ConversionService().ConvertAsync(new(inputs, args[2], formats),
        new Progress<ConversionProgress>(p => Console.WriteLine(p.Message)), cancel.Token);
    Console.WriteLine($"成功 {result.ConvertedSamples}/{result.TotalSamples}，错误 {result.Errors.Count}，提示 {result.Warnings.Count}。");
    foreach (var error in result.Errors) Console.Error.WriteLine($"{error.Package} / {error.SampleId}: {error.Message}");
    Console.WriteLine($"报告：{Path.Combine(result.OutputDirectory, "report.json")}");
    return result.Success ? 0 : result.Cancelled ? 3 : 1;
}
catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
