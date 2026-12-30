using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TransVfpack.Core;

public sealed partial class ConversionService
{
    private sealed record SamplePlan(uint Id, ImageMetadata? Info, IReadOnlyList<ImageOutputPlan> Images, string? Error);
    private sealed class PackPlan(string path, int ordinal)
    {
        public string Path { get; } = path;
        public int Ordinal { get; } = ordinal;
        public List<SamplePlan> Samples { get; } = [];
        public string[] Columns { get; set; } = [];
        public Dictionary<string, string> ToolTypes { get; set; } = [];
        public string? Error { get; set; }
    }

    private static ConversionResult Convert(ConversionOptions options, IProgress<ConversionProgress>? progress, CancellationToken token)
    {
        if (options.InputFiles.Count == 0) throw new ArgumentException("请添加至少一个 .vfpack 文件。");
        if ((options.Formats & (LabelFormats.AqLabel | LabelFormats.LabelMe)) == 0)
            throw new ArgumentException("请至少选择一种标注格式。");
        string root = Path.GetFullPath(options.OutputDirectory);
        if (File.Exists(root)) throw new IOException("输出路径是文件，请选择新的空目录。");
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException("输出目录不是空目录。为防止覆盖，请选择新的空目录。");
        Directory.CreateDirectory(root);
        // Exclusive lease also prevents concurrent conversions to the same directory.
        using var lease = new FileStream(Path.Combine(root, ".frameport.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != ".frameport.lock"))
            throw new IOException("输出目录刚被其他程序写入，请选择新的空目录。");
        var result = new ConversionResult { OutputDirectory = root };
        var files = options.InputFiles.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var plans = new List<PackPlan>();
        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new(0, 0, $"检查数据包 {i + 1}/{files.Length}：{Path.GetFileName(files[i])}"));
                var plan = Scan(files[i], i + 1, result, options.MultiPageMode);
                plans.Add(plan);
                result.TotalSamples += plan.Samples.Count;
            }
            int completed = 0;
            foreach (var pack in plans)
            {
                token.ThrowIfCancellationRequested();
                if (pack.Error != null) continue;
                try
                {
                    using var zip = ZipFile.OpenRead(pack.Path);
                    foreach (var sample in pack.Samples)
                    {
                        token.ThrowIfCancellationRequested();
                        if (sample.Error != null)
                        {
                            result.Errors.Add(new(pack.Path, sample.Id, sample.Error));
                        }
                        else
                        {
                            try { ExportSample(zip, pack, sample, files.Length > 1, options, result, token); }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) when (ex is not OutOfMemoryException)
                            { result.Errors.Add(new(pack.Path, sample.Id, ex.Message)); }
                        }
                        completed++;
                        progress?.Report(new(completed, result.TotalSamples,
                            $"{completed}/{result.TotalSamples} · {sample.Info?.FilePath ?? $"样本 {sample.Id}"}"));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { result.Errors.Add(new(pack.Path, null, ex.Message)); }
            }
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { result.Errors.Add(new("", null, ex.Message)); }
        finally
        {
            Directory.CreateDirectory(Path.Combine(root, "source"));
            Directory.CreateDirectory(Path.Combine(root, "label"));
            File.WriteAllBytes(Path.Combine(root, "report.json"), JsonSerializer.SerializeToUtf8Bytes(result, LabelWriters.JsonOptions));
            File.WriteAllText(Path.Combine(root, "转换报告.txt"), Summary(result), new UTF8Encoding(false));
        }
        return result;
    }

    private static PackPlan Scan(string path, int ordinal, ConversionResult result, MultiPageExportMode mode)
    {
        var pack = new PackPlan(path, ordinal);
        try
        {
            if (!Path.GetExtension(path).Equals(".vfpack", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("输入文件不是 .vfpack。");
            using var zip = ZipFile.OpenRead(path);
            if (zip.Entries.GroupBy(e => e.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1))
                throw new InvalidDataException("ZIP 内存在重复条目，为避免读取歧义已停止该数据包。");
            using var metadata = JsonDocument.Parse(Read(zip, "metadata.json"));
            var meta = metadata.RootElement;
            if (meta.GetProperty("pack_version").GetInt32() != 1)
                throw new InvalidDataException("不支持该数据包版本。目前支持 pack_version=1。");
            pack.Columns = meta.GetProperty("label_column_ids").EnumerateArray().Select(v => v.GetString()!).ToArray();
            if (pack.Columns.Any(string.IsNullOrEmpty) || pack.Columns.Distinct().Count() != pack.Columns.Length)
                throw new InvalidDataException("标注列名称无效或重复。");
            if (meta.TryGetProperty("extra_fields", out var extra) && extra.TryGetProperty("from-tool_type_map", out var types))
                pack.ToolTypes = JsonSerializer.Deserialize<Dictionary<string, string>>(types.GetString()!) ?? [];
            var index = CerealReader.ReadIndex(Read(zip, "sample_idx"));
            var ids = new SortedSet<uint>(index.Keys);
            var knownPrefixes = pack.Columns.ToDictionary(LabelPrefix, x => x, StringComparer.Ordinal);
            foreach (var entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                string name = entry.FullName;
                string[] parts = name.Split('/');
                if (parts[0] is "images" or "image_infos" or "labels" or "views")
                {
                    if (uint.TryParse(parts[^1], out uint id))
                    {
                        if (ids.Add(id)) result.Errors.Add(new(path, id, "包内数据不在 sample_idx 索引中；已纳入转换并明确记录异常。"));
                        if (parts[0] == "labels" && !knownPrefixes.ContainsKey(name[..(name.LastIndexOf('/') + 1)]))
                            result.Errors.Add(new(path, id, $"标注列未在 metadata 声明：{name}。该未知列无法自动匹配。"));
                    }
                    else result.Errors.Add(new(path, null, $"条目不具有合法样本 ID：{name}。"));
                }
                else if (name is not ("metadata.json" or "sample_idx"))
                    result.Warnings.Add(new(path, null, $"存在非图像/标注的附加条目：{name}。"));
            }
            foreach (uint id in ids)
            {
                try
                {
                    var info = CerealReader.ReadImageInfo(Read(zip, $"image_infos/{id}"));
                    string name = OriginalName(info.FilePath);
                    var imageEntry = zip.GetEntry($"images/{id}")
                        ?? throw new InvalidDataException("包内缺少原始图像（导出 vfpack 时可能未包含图像）。");
                    string? encodedExtension = null;
                    if (info.Channels.Count == 1 && ImageOutputPlanner.IsJpeg(Path.GetExtension(name)))
                    {
                        // Inspect only the container header during planning; full data and
                        // CRC checks still run on export. Do not decompress each image twice.
                        using var stream = imageEntry.Open();
                        var header = new byte[8];
                        int length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                        encodedExtension = ImageOutputPlanner.EncodedExtension(header.AsSpan(0, length));
                    }
                    if (index.TryGetValue(id, out string? fingerprint) && fingerprint != info.Fingerprint)
                        throw new InvalidDataException("图像指纹与样本索引不一致。");
                    pack.Samples.Add(new(id, info, ImageOutputPlanner.Plan(name, info, mode, encodedExtension), null));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { pack.Samples.Add(new(id, null, [], ex.Message)); }
            }
            // Plan final names before collision detection: both a TIFF fallback and
            // generated __page-N names may collide with another sample's real name.
            var duplicates = pack.Samples.Where(s => s.Error == null)
                .SelectMany(s => s.Images.Select(image => (s.Id, Stem: Path.GetFileNameWithoutExtension(image.RelativePath))))
                .GroupBy(x => x.Stem, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).SelectMany(g => g).Select(x => x.Id).ToHashSet();
            for (int i = 0; i < pack.Samples.Count; i++)
            {
                var sample = pack.Samples[i];
                if (duplicates.Contains(sample.Id))
                {
                    pack.Samples[i] = sample with
                    {
                        Images = sample.Images.Select(image => image with
                        { RelativePath = Path.Combine($"sample-{sample.Id}", image.RelativePath) }).ToArray()
                    };
                    result.Warnings.Add(new(path, sample.Id, "输出主文件名重复，已使用 sample-ID 子目录隔离，未覆盖任何图像或标注。"));
                }
            }
            if (ids.Count == 0) result.Warnings.Add(new(path, null, "数据包没有样本。"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            pack.Error = ex.Message;
            result.Errors.Add(new(path, null, ex.Message));
        }
        return pack;
    }

    private static void ExportSample(ZipArchive zip, PackPlan pack, SamplePlan sample, bool manyPacks,
        ConversionOptions options, ConversionResult result, CancellationToken token)
    {
        var info = sample.Info!;
        var columns = new List<LabelColumn>();
        foreach (string name in pack.Columns)
        {
            var entry = zip.GetEntry(LabelPrefix(name) + sample.Id);
            columns.Add(entry != null ? CerealReader.ReadLabel(name, Read(entry)) : new(name, "", [], false));
        }
        var tools = pack.Columns.Select(Tool).Distinct(StringComparer.Ordinal).ToArray();
        if (tools.Length == 0) tools = [""];
        string prefix = manyPacks ? $"pack-{pack.Ordinal:000}" : "";
        var pending = new List<(string Temp, string Final)>();
        var committed = new List<string>();
        var images = new List<ConvertedImage>();
        var labels = new List<string>();
        var notices = new List<string>();
        try
        {
            token.ThrowIfCancellationRequested();
            byte[] encoded = Read(zip, $"images/{sample.Id}");
            if (sample.Images.Count > 1)
                notices.Add("已按源页序拆分图像，__page-N 为本工具生成的1起始编号；每页标注是原样本共享坐标标注的副本，不表示恢复了独立页标注或未保存的原始页文件名。");
            foreach (var image in sample.Images)
            {
                token.ThrowIfCancellationRequested();
                string imagePath = Path.Combine(result.OutputDirectory, "source", prefix, image.RelativePath);
                string imageTemp = Stage(imagePath, pending);
                var imageResult = ImageExporter.Export(encoded, imageTemp, info, image.SourcePageIndex);
                images.Add(new(Path.GetRelativePath(result.OutputDirectory, imagePath), image.SourcePages, imageResult.Hash));
                if (image.Notice != null) notices.Add(image.Notice);
                var pageContext = new PageContext(image.SourcePageIndex is int index ? index + 1 : null, info.Channels.Count);
                foreach (string tool in tools)
                {
                    var toolColumns = columns.Where(c => Tool(c.Name) == tool).ToArray();
                    if (!toolColumns.Any(c => LabelWriters.Role(c.Name) == "truth" && c.Present))
                        notices.Add($"工具 {tool} 没有 truth 数据，已输出空常规标注；不是已确认的负样本。");
                    foreach (var c in toolColumns.Where(c => LabelWriters.Role(c.Name) is not ("truth" or "mask" or "tagged_polygons") && c.Regions.Count > 0))
                        notices.Add($"{c.Name} 不是 truth，仅保存在标注扩展字段中，未混入真值。");
                    string toolDir = tools.Length > 1 ? $"tool-{Array.IndexOf(tools, tool) + 1:00}" : "";
                    string stem = Path.Combine(result.OutputDirectory, "label", toolDir, prefix,
                        Path.ChangeExtension(image.RelativePath, null));
                    string type = pack.ToolTypes.GetValueOrDefault(tool, "Unknown");
                    if (type == "Unknown") notices.Add($"工具 {tool} 类型未知，AQLABEL dataset_type=Unknown。");
                    if (options.Formats.HasFlag(LabelFormats.AqLabel))
                        LabelFile(stem + ".aqlabel", LabelWriters.AqLabel(info, type, toolColumns, pageContext), pending, labels);
                    if (options.Formats.HasFlag(LabelFormats.LabelMe))
                        LabelFile(stem + ".json", LabelWriters.LabelMe(info,
                            Path.GetRelativePath(Path.GetDirectoryName(stem)!, imagePath), toolColumns, pageContext), pending, labels);
                }
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in pending)
            {
                File.Move(item.Temp, item.Final, false);
                committed.Add(item.Final);
            }
            result.Samples.Add(new(pack.Path, sample.Id, info.FilePath,
                images[0].Path, labels.Select(p => Path.GetRelativePath(result.OutputDirectory, p)).ToArray(),
                columns.Where(c => LabelWriters.Role(c.Name) == "truth").Sum(c => c.Regions.Count),
                info.Channels.Count, images[0].Sha256) { Images = images });
            foreach (string notice in notices.Distinct()) result.Warnings.Add(new(pack.Path, sample.Id, notice));
        }
        catch
        {
            // Roll back only files created by this sample, never pre-existing files.
            foreach (string file in committed) File.Delete(file);
            throw;
        }
        finally
        {
            foreach (var item in pending) if (File.Exists(item.Temp)) File.Delete(item.Temp);
        }
    }
    private static void LabelFile(string path, byte[] content, List<(string, string)> pending, List<string> labels)
    {
        string temp = Stage(path, pending);
        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(content);
        labels.Add(path);
    }
    private static string Stage(string final, List<(string, string)> pending)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        // Keep the actual extension for the image encoder selection.
        string temp = Path.Combine(Path.GetDirectoryName(final)!, $".{Guid.NewGuid():N}.partial{Path.GetExtension(final)}");
        pending.Add((temp, final));
        return temp;
    }
    private static byte[] Read(ZipArchive zip, string name) => Read(zip.GetEntry(name)
        ?? throw new InvalidDataException($"数据包缺少条目 {name}。"));
    private static byte[] Read(ZipArchiveEntry entry)
    {
        if (entry.Length > 1_073_741_824) throw new InvalidDataException("单个条目超过 1 GiB 安全读取限制。");
        using var stream = entry.Open();
        using var memory = new MemoryStream((int)entry.Length);
        stream.CopyTo(memory);
        if (memory.Length != entry.Length) throw new InvalidDataException("ZIP 条目长度不符。");
        byte[] data = memory.ToArray();
        if (Crc32(data) != entry.Crc32) throw new InvalidDataException($"ZIP 条目校验失败：{entry.FullName}。");
        return data;
    }
    private static readonly uint[] CrcTable = BuildCrcTable();
    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320u : 0);
            table[i] = value;
        }
        return table;
    }
    private static uint Crc32(byte[] data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data) crc = (crc >> 8) ^ CrcTable[(crc ^ b) & 255];
        return ~crc;
    }
    private static string Tool(string column) => column.Contains('/') ? column[..column.LastIndexOf('/')] : "";
    private static string LabelPrefix(string column) => "labels/" +
        System.Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes(column))).Replace('+', '-').Replace('/', '_') + "/";
    private static string OriginalName(string originalPath)
    {
        string name = originalPath.Replace('\\', '/').Split('/')[^1];
        string stem = Path.GetFileNameWithoutExtension(name);
        string device = stem.Split('.')[0];
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith(' ') || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || string.IsNullOrEmpty(stem) ||
            new[] { "CON", "PRN", "AUX", "NUL" }.Contains(device, StringComparer.OrdinalIgnoreCase) ||
            (device.Length == 4 && (device.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || device.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && device[3] is >= '1' and <= '9'))
            throw new InvalidDataException("原始文件名在 Windows 上无效，不能在不改名的情况下输出。");
        return name;
    }
    private static string Summary(ConversionResult result)
    {
        var text = new StringBuilder();
        text.AppendLine(result.Cancelled ? "转换已取消（已完成的样本予以保留）" : result.Success ? "转换完成" : "转换结束，存在失败或异常，请核对");
        text.AppendLine($"样本总数：{result.TotalSamples}；成功：{result.ConvertedSamples}；错误：{result.Errors.Count}；提示：{result.Warnings.Count}");
        text.AppendLine($"图像文件：{result.Samples.Sum(s => s.Images.Count)}；源图像页：{result.Samples.Sum(s => s.Pages)}。图像在 source，标注在 label；多页回退/拆分及完整对应关系见 report.json。");
        foreach (var item in result.Errors) text.AppendLine($"[错误] {Path.GetFileName(item.Package)} / {item.SampleId}：{item.Message}");
        foreach (var item in result.Warnings) text.AppendLine($"[提示] {Path.GetFileName(item.Package)} / {item.SampleId}：{item.Message}");
        return text.ToString();
    }
}
