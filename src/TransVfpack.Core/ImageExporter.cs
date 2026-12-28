using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TransVfpack.Core;

internal static class ImageExporter
{
    public static (int Pages, string Hash) Export(byte[] encoded, string destination, ImageMetadata info)
    {
        using var input = new MemoryStream(encoded, false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var frames = decoder.Frames;
        if (frames.Count != info.Channels.Count) throw new InvalidDataException($"图像页数不符：元数据 {info.Channels.Count}，实际 {frames.Count}。");
        for (int i = 0; i < frames.Count; i++) Validate(frames[i], info, i);
        string extension = Path.GetExtension(destination).ToLowerInvariant();
        string container = Container(extension);
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            if (container == decoder.CodecInfo.ContainerFormat.ToString()) output.Write(encoded);
            else if (extension == ".aqimg")
            {
                var writer = new ProtoWriter();
                foreach (var frame in frames)
                {
                    using var page = new MemoryStream();
                    BitmapEncoder encoder = info.Depths.Any(d => d == 5)
                        ? new TiffBitmapEncoder { Compression = TiffCompressOption.None }
                        : new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(frame)); encoder.Save(page);
                    writer.Bytes(1, page.ToArray());
                }
                output.Write(writer.ToArray());
            }
            else
            {
                if (frames.Count > 1 && extension is not (".tif" or ".tiff"))
                    throw new InvalidDataException("原扩展名不支持多页图像，无法无损恢复全部页。");
                BitmapEncoder encoder = extension switch
                {
                    ".tif" or ".tiff" => new TiffBitmapEncoder { Compression = TiffCompressOption.None },
                    ".png" => new PngBitmapEncoder(),
                    ".bmp" or ".dib" => new BmpBitmapEncoder(),
                    ".jpg" or ".jpeg" or ".jpe" or ".jfif" => throw new InvalidDataException(
                        "包内编码不是 JPEG，重新编码为 JPEG 会损失像素；该样本已明确标记为失败。"),
                    _ => throw new InvalidDataException($"无法恢复原始图像格式：{extension}。")
                };
                foreach (var frame in frames) encoder.Frames.Add(BitmapFrame.Create(frame));
                encoder.Save(output);
            }
        }
        // Reopen and compare decoded pixels after re-encoding: reject automatic WIC
        // format conversion, precision loss, frame loss or an encoder truncation.
        if (extension != ".aqimg")
        {
            using var output = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            var check = BitmapDecoder.Create(output, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (check.Frames.Count != frames.Count) throw new InvalidDataException("导出后图像页数发生变化。");
            for (int i = 0; i < frames.Count; i++)
                if (!Pixels(frames[i]).AsSpan().SequenceEqual(Pixels(check.Frames[i])) || check.Frames[i].Format != frames[i].Format)
                    throw new InvalidDataException("导出后像素或位深不一致，已拒绝有损转换。");
        }
        using var file = File.OpenRead(destination);
        return (frames.Count, Convert.ToHexString(SHA256.HashData(file)));
    }

    private static string Container(string extension) => extension switch
    {
        ".png" => "1b7cfaf4-713f-473c-bbcd-6137425faeaf",
        ".tif" or ".tiff" => "163bcc30-e2e9-4f0b-961d-a3e9fdb788a3",
        ".bmp" or ".dib" => "0af1d87e-fcfe-4188-bdeb-a7906471cbe3",
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "19e4a5aa-5662-4fc5-a0c0-1758028e1057",
        _ => ""
    };
    private static void Validate(BitmapFrame frame, ImageMetadata info, int page)
    {
        if (frame.PixelWidth != info.Width || frame.PixelHeight != info.Height)
            throw new InvalidDataException("图像尺寸与元数据不一致。");
        PixelFormat expected = (info.Depths[page], info.Channels[page]) switch
        {
            (0, 1) => PixelFormats.Gray8, (0, 3) => PixelFormats.Bgr24,
            (0, 4) => PixelFormats.Bgra32, (2, 1) => PixelFormats.Gray16,
            (2, 3) => PixelFormats.Rgb48, (2, 4) => PixelFormats.Rgba64,
            (5, 1) => PixelFormats.Gray32Float,
            _ => throw new InvalidDataException("不支持的图像通道数或深度。")
        };
        if (frame.Format != expected)
            throw new InvalidDataException($"图像像素格式 {frame.Format} 与元数据 {expected} 不符，无法保证原样导出。");
    }
    private static byte[] Pixels(BitmapSource frame)
    {
        int stride = checked((frame.PixelWidth * frame.Format.BitsPerPixel + 7) / 8);
        byte[] pixels = new byte[checked(stride * frame.PixelHeight)];
        frame.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}
