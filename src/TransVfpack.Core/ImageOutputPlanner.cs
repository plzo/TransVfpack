namespace TransVfpack.Core;

internal sealed record ImageOutputPlan(string RelativePath, int? SourcePageIndex,
    IReadOnlyList<int> SourcePages, string? Notice);

/// <summary>Plans all output names before writing, including fallback and split collisions.</summary>
internal static class ImageOutputPlanner
{
    public static IReadOnlyList<ImageOutputPlan> Plan(string originalName, ImageMetadata info, MultiPageExportMode mode,
        string? encodedExtension = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentException("无效的多页导出方式。");
        int pages = info.Channels.Count;
        if (pages < 1 || pages != info.Depths.Count) throw new InvalidDataException("图像页数或深度信息无效。");
        string extension = Path.GetExtension(originalName).ToLowerInvariant();
        if (pages == 1)
        {
            if (IsJpeg(extension) && encodedExtension != null && !IsJpeg(encodedExtension))
            {
                string losslessExtension = encodedExtension == ".png" ? ".png" : ".tif";
                string losslessName = Path.ChangeExtension(originalName, losslessExtension);
                return [new(losslessName, null, [1],
                    $"原记录为 {extension}，但包内保存的是 {encodedExtension} 编码；已保留原主名并无损导出 {losslessName}，不进行有损 JPEG 再压缩。原始路径保留在 report.json。")];
            }
            return [new(originalName, null, [1], null)];
        }
        if (mode == MultiPageExportMode.Split)
        {
            string stem = Path.GetFileNameWithoutExtension(originalName);
            return Enumerable.Range(0, pages).Select(i => new ImageOutputPlan(
                $"{stem}__page-{i + 1}{(info.Depths[i] == 5 ? ".tif" : ".png")}", i, [i + 1], null)).ToArray();
        }
        if (extension is ".tif" or ".tiff" or ".aqimg")
            return [new(originalName, null, Enumerable.Range(1, pages).ToArray(), null)];
        string fallback = Path.ChangeExtension(originalName, ".tif");
        return [new(fallback, null, Enumerable.Range(1, pages).ToArray(),
            $"原扩展名 {extension} 不能容纳 {pages} 页，已无损保存为同主文件名的多页 TIFF：{fallback}。未重新压缩为 JPEG，原始路径保留在 report.json。")];
    }

    internal static bool IsJpeg(string extension) => extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif";

    internal static string? EncodedExtension(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
        if (header.StartsWith(new byte[] { 255, 216, 255 })) return ".jpg";
        if (header.StartsWith(new byte[] { 73, 73, 42, 0 }) || header.StartsWith(new byte[] { 77, 77, 0, 42 })
            || header.StartsWith(new byte[] { 73, 73, 43, 0 }) || header.StartsWith(new byte[] { 77, 77, 0, 43 })) return ".tif";
        if (header.StartsWith(new byte[] { 66, 77 })) return ".bmp";
        return null;
    }
}
