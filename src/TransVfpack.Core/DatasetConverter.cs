using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TransVfpack.Core;

public sealed partial class ConversionService
{
    private sealed record DatasetPage(byte[] Encoded, ImageMetadata Info, int? Index, int Number);
    private sealed record DatasetImage(string Path, int? PageNumber);
    private sealed record DatasetPlan(uint Id, string Input, string Key, ImageMetadata Info,
        IReadOnlyList<DatasetImage> Images, IReadOnlyList<string> Labels);
    private static readonly HashSet<string> DatasetImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".aqimg", ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".bmp", ".dib", ".tif", ".tiff" };

    /// <summary>Convert a source/label folder to LabelMe without modifying the input.</summary>
    public Task<ConversionResult> ConvertDatasetAsync(DatasetConversionOptions options,
        IProgress<ConversionProgress>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => ConvertDataset(options, progress, cancellationToken), CancellationToken.None);

    private static ConversionResult ConvertDataset(DatasetConversionOptions options,
        IProgress<ConversionProgress>? progress, CancellationToken token)
    {
        string input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.InputDirectory));
        string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutputDirectory));
        if (DatasetWithin(output, input) || DatasetWithin(input, output))
            throw new IOException("输入与输出目录不能相同或互相包含，请选择独立的新空目录。");
        string sourceRoot = Path.Combine(input, "source"), labelRoot = Path.Combine(input, "label");
        if (!Directory.Exists(sourceRoot) || !Directory.Exists(labelRoot))
            throw new DirectoryNotFoundException("输入目录必须同时包含 source 和 label 文件夹。");
        DatasetSafePath(input);
        if (File.Exists(output) || (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()))
            throw new IOException("输出目录不是新的空目录，未覆盖任何文件。");
        DatasetSafePath(output);
        Directory.CreateDirectory(output);
        using var lease = new FileStream(Path.Combine(output, ".frameport.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Directory.EnumerateFileSystemEntries(output).Any(p => Path.GetFileName(p) != ".frameport.lock"))
            throw new IOException("输出目录刚被其他程序写入，请选择新目录。");
        var result = new ConversionResult { OutputDirectory = output };
        try
        {
            var sourceFiles = DatasetFiles(sourceRoot, result, token);
            var labelFiles = DatasetFiles(labelRoot, result, token);
            result.TotalSamples = sourceFiles.Count;
            var sourceKeys = sourceFiles.GroupBy(p => DatasetKey(sourceRoot, p), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
            var matched = sourceKeys.Keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (string label in labelFiles)
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(label).ToLowerInvariant() is not (".aqlabel" or ".json"))
                { result.Errors.Add(new(label, null, "label 中不是 AQLABEL 或 LabelMe JSON 的文件，未伪装为已转换。")); continue; }
                string key = DatasetKey(labelRoot, label);
                // Exact mirrored paths win; a unique suffix additionally supports tool-NN/ labels.
                var candidates = sourceKeys.ContainsKey(key) ? new[] { key }
                    : sourceKeys.Keys.Where(k => key.EndsWith("/" + k, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (candidates.Length != 1)
                { result.Errors.Add(new(label, null, candidates.Length == 0 ? "标注没有同名对应图像。" : "标注可匹配多张图像，已拒绝猜测配对。")); continue; }
                matched[candidates[0]].Add(label);
            }
            var plans = new List<DatasetPlan>();
            for (int i = 0; i < sourceFiles.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string file = sourceFiles[i], key = DatasetKey(sourceRoot, file);
                uint id = checked((uint)i + 1);
                try
                {
                    if (sourceKeys[key].Length != 1) throw new InvalidDataException("source 中同目录主文件名重复，无法唯一关联标注。");
                    if (!DatasetImageExtensions.Contains(Path.GetExtension(file))) throw new InvalidDataException("source 中存在不支持的图像文件类型。");
                    var labels = matched[key];
                    if (labels.Count == 0) throw new InvalidDataException("缺少同名 AQLABEL / LabelMe 标注，未将其伪造为空标注。");
                    if (labels.GroupBy(p => DatasetKey(labelRoot, p), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                        throw new InvalidDataException("同一位置有多个竞争标注（例如同时有 AQLABEL 和 JSON），请先明确保留哪一份。");
                    var pages = DatasetReadPages(file);
                    var info = new ImageMetadata(file, pages[0].Info.Width, pages[0].Info.Height,
                        pages.Select(p => p.Info.Channels[p.Index ?? 0]).ToArray(),
                        pages.Select(p => p.Info.Depths[p.Index ?? 0]).ToArray(), "", false, []);
                    string relative = Path.GetRelativePath(sourceRoot, file);
                    List<DatasetImage> images = [];
                    if (!Path.GetExtension(file).Equals(".aqimg", StringComparison.OrdinalIgnoreCase))
                        images.Add(new(relative, null)); // Standard images are copied byte-for-byte.
                    else foreach (var page in pages)
                    {
                        string stem = Path.ChangeExtension(relative, null)! + (pages.Count == 1 ? "" : $"__page-{page.Number}");
                        string extension = page.Info.Depths[page.Index ?? 0] == 5 ? ".tif" : ".png";
                        images.Add(new(stem + extension, page.Number));
                    }
                    plans.Add(new(id, file, key, info, images, labels));
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                { result.Errors.Add(new(file, id, ex.Message)); }
                progress?.Report(new(0, sourceFiles.Count, $"检查目录数据 {i + 1}/{sourceFiles.Count}：{Path.GetFileName(file)}"));
            }
            // Reject all participants of a generated-name collision rather than overwrite one.
            var conflicts = plans.SelectMany(p => p.Images.Select(im => (p.Id, Key: Path.ChangeExtension(im.Path, null))))
                .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
                .SelectMany(g => g.Select(x => x.Id)).ToHashSet();
            int completed = sourceFiles.Count - plans.Count;
            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                if (conflicts.Contains(plan.Id)) result.Errors.Add(new(plan.Input, plan.Id, "AQIMG 生成页名与其他图像主名冲突，未覆盖任何文件。"));
                else try { DatasetExport(plan, labelRoot, result, token); }
                    catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
                    { result.Errors.Add(new(plan.Input, plan.Id, ex.Message)); }
                progress?.Report(new(++completed, sourceFiles.Count, $"{completed}/{sourceFiles.Count} · {plan.Input}"));
            }
            if (sourceFiles.Count == 0) result.Warnings.Add(new(input, null, "source 文件夹没有图像。"));
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { result.Errors.Add(new(input, null, ex.Message)); }
        finally
        {
            Directory.CreateDirectory(Path.Combine(output, "source")); Directory.CreateDirectory(Path.Combine(output, "label"));
            File.WriteAllBytes(Path.Combine(output, "report.json"), JsonSerializer.SerializeToUtf8Bytes(result, LabelWriters.JsonOptions));
            File.WriteAllText(Path.Combine(output, "转换报告.txt"), Summary(result), new UTF8Encoding(false));
        }
        return result;
    }

    private static void DatasetExport(DatasetPlan plan, string labelRoot, ConversionResult result, CancellationToken token)
    {
        var pages = DatasetReadPages(plan.Input);
        if (pages.Count != plan.Info.Channels.Count || pages[0].Info.Width != plan.Info.Width || pages[0].Info.Height != plan.Info.Height)
            throw new InvalidDataException("源图像在扫描后发生变化，尺寸或页数不符。");
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].Info.Channels[pages[i].Index ?? 0] != plan.Info.Channels[i] || pages[i].Info.Depths[pages[i].Index ?? 0] != plan.Info.Depths[i])
                throw new InvalidDataException("源图像在扫描后发生变化，通道或位深不符。");
        var pending = new List<(string Temp, string Final)>(); var committed = new List<string>();
        var images = new List<ConvertedImage>(); var labels = new List<string>(); var notices = new List<string>();
        int regions = 0;
        try
        {
            foreach (var image in plan.Images)
            {
                token.ThrowIfCancellationRequested();
                string final = Path.Combine(result.OutputDirectory, "source", image.Path);
                DatasetSafePath(final);
                string temp = Stage(final, pending);
                string hash;
                if (image.PageNumber is int number)
                {
                    var page = pages[number - 1];
                    hash = ImageExporter.Export(page.Encoded, temp, page.Info, page.Index).Hash;
                }
                else
                {
                    // Reuse the exact bytes that were decoded/validated above, while
                    // keeping standard images byte-identical (no re-encoding).
                    using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) dst.Write(pages[0].Encoded);
                    using var file = File.OpenRead(temp); hash = System.Convert.ToHexString(SHA256.HashData(file));
                }
                if (image.PageNumber == null && pages.Count > 1)
                    notices.Add("原 TIFF 含多页且按原字节复制；标准 LabelMe 通常只预览第一页，需要单页预览时请先拆页。");
                images.Add(new(Path.GetRelativePath(result.OutputDirectory, final),
                    image.PageNumber is int n ? new[] { n } : Enumerable.Range(1, pages.Count).ToArray(), hash));
                foreach (string label in plan.Labels)
                {
                    token.ThrowIfCancellationRequested();
                    string oldRelative = Path.GetRelativePath(labelRoot, label);
                    string newStem = Path.GetFileNameWithoutExtension(image.Path);
                    string labelRelative = Path.Combine(Path.GetDirectoryName(oldRelative)!, newStem + ".json");
                    string labelFinal = Path.Combine(result.OutputDirectory, "label", labelRelative);
                    string relativeImage = Path.GetRelativePath(Path.GetDirectoryName(labelFinal)!, final).Replace('\\', '/');
                    byte[] json;
                    if (Path.GetExtension(label).Equals(".aqlabel", StringComparison.OrdinalIgnoreCase))
                    {
                        var aq = AqFormatReader.ReadLabel(DatasetReadFile(label));
                        if (aq.Width != plan.Info.Width || aq.Height != plan.Info.Height)
                            throw new InvalidDataException($"AQLABEL 尺寸与图像不一致：{label}");
                        if (image == plan.Images[0]) regions += aq.Columns.Sum(c => c.Regions.Count);
                        notices.AddRange(aq.Warnings);
                        json = LabelWriters.LabelMe(plan.Info, relativeImage, aq.Columns,
                            new PageContext(image.PageNumber, pages.Count), aq.ImageFlags,
                            new { format = "aqlabel", datasetType = aq.DatasetType, originalBase64 = aq.OriginalBase64 });
                    }
                    else
                    {
                        byte[] original = DatasetReadFile(label);
                        var node = JsonNode.Parse(original) as JsonObject ?? throw new InvalidDataException("LabelMe 须为 JSON 对象。");
                        if (node["shapes"] is not JsonArray shapes) throw new InvalidDataException("已有 JSON 不是 LabelMe 格式（缺少 shapes）。");
                        if (node["imageWidth"]?.GetValue<int>() != plan.Info.Width || node["imageHeight"]?.GetValue<int>() != plan.Info.Height)
                            throw new InvalidDataException("已有 LabelMe 尺寸与图像不一致。");
                        if (image == plan.Images[0]) regions += shapes.Count;
                        string? oldPath = node["imagePath"]?.GetValue<string>();
                        bool linked = oldPath != null && !Path.IsPathFullyQualified(oldPath)
                            && string.Equals(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(labelFinal)!, oldPath)), final, StringComparison.OrdinalIgnoreCase);
                        if (image.PageNumber == null && linked) json = original;
                        else
                        {
                            node["imagePath"] = relativeImage;
                            if (image.PageNumber != null)
                            {
                                // An embedded AQIMG is not a LabelMe-readable bitmap. Keep it in metadata.
                                node["frameportSource"] = new JsonObject
                                {
                                    ["originalLabelBase64"] = System.Convert.ToBase64String(original),
                                    ["pageNumber"] = image.PageNumber, ["sourcePageCount"] = pages.Count
                                };
                                node["imageData"] = null;
                            }
                            json = JsonSerializer.SerializeToUtf8Bytes(node, LabelWriters.JsonOptions);
                            notices.Add("保留已有 LabelMe 标注内容，仅为输出目录/拆页调整图像链接；标准图片本身按原字节复制。");
                        }
                    }
                    DatasetSafePath(labelFinal);
                    LabelFile(labelFinal, json, pending, labels);
                }
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in pending) { DatasetSafePath(item.Final); File.Move(item.Temp, item.Final, false); committed.Add(item.Final); }
            result.Samples.Add(new(plan.Input, plan.Id, plan.Input, images[0].Path,
                labels.Select(p => Path.GetRelativePath(result.OutputDirectory, p)).ToArray(), regions, pages.Count, images[0].Sha256) { Images = images });
            if (plan.Images.Count > 1) notices.Add("AQIMG 已按原页序拆分，__page-N 是生成页号；每页复制样本共享标注，不推断独立页真值。");
            foreach (string notice in notices.Distinct()) result.Warnings.Add(new(plan.Input, plan.Id, notice));
        }
        catch { foreach (string file in committed) File.Delete(file); throw; }
        finally { foreach (var item in pending) if (File.Exists(item.Temp)) File.Delete(item.Temp); }
    }

    private static List<DatasetPage> DatasetReadPages(string path)
    {
        byte[] bytes = DatasetReadFile(path);
        bool aq = Path.GetExtension(path).Equals(".aqimg", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<byte[]> payloads = aq ? AqFormatReader.ReadImages(bytes) : new[] { bytes };
        var pages = new List<DatasetPage>();
        foreach (var encoded in payloads)
        {
            var info = ImageExporter.Inspect(encoded, path);
            for (int i = 0; i < info.Channels.Count; i++) pages.Add(new(encoded, info, info.Channels.Count == 1 ? null : i, pages.Count + 1));
        }
        if (pages.Count == 0 || pages.Count > 4096) throw new InvalidDataException("图像页数须为1至4096。");
        if (pages.Any(p => p.Info.Width != pages[0].Info.Width || p.Info.Height != pages[0].Info.Height))
            throw new InvalidDataException("AQIMG 各页尺寸不一致，不能共享坐标标注。");
        return pages;
    }
    private static byte[] DatasetReadFile(string path)
    {
        DatasetSafePath(path);
        if (new FileInfo(path).Length > 1_073_741_824) throw new InvalidDataException("单文件超过1 GiB读取限制。");
        return File.ReadAllBytes(path);
    }
    private static List<string> DatasetFiles(string root, ConversionResult result, CancellationToken token)
    {
        var found = new List<string>(); var dirs = new Stack<string>(); dirs.Push(root);
        while (dirs.TryPop(out string? dir))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                DatasetSafePath(dir);
                foreach (string file in Directory.EnumerateFileSystemEntries(dir).Order(StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    { result.Errors.Add(new(file, null, "目录或文件为重解析点，未跟随以防循环/越界。")); continue; }
                    if (Directory.Exists(file)) dirs.Push(file); else found.Add(file);
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            { result.Errors.Add(new(dir, null, "目录未能完整扫描：" + ex.Message)); }
        }
        return found.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
    private static string DatasetKey(string root, string path) => Path.ChangeExtension(Path.GetRelativePath(root, path), null)!.Replace('\\', '/');
    private static bool DatasetWithin(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static void DatasetSafePath(string path)
    {
        string full = Path.GetFullPath(path), current = Path.GetPathRoot(full)!;
        foreach (string component in full[current.Length..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("路径包含重解析点：" + current); }
            catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
        }
    }
}
