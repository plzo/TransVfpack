using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TransVfpack.Core;

internal static class ImageExporter
{
    internal static ImageMetadata Inspect(byte[] encoded, string originalPath)
    {
        using var stream = new MemoryStream(encoded, false);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) throw new InvalidDataException("图像没有可读取的页。");
        var channels = new List<uint>();
        var depths = new List<int>();
        foreach (var frame in decoder.Frames)
        {
            if (frame.PixelWidth != decoder.Frames[0].PixelWidth || frame.PixelHeight != decoder.Frames[0].PixelHeight)
                throw new InvalidDataException("同一图像各页尺寸不一致。");
            var type = frame.Format == PixelFormats.Gray8 ? (1u, 0)
                : frame.Format == PixelFormats.Bgr24 || frame.Format == PixelFormats.Rgb24 ? (3u, 0)
                : frame.Format == PixelFormats.Bgra32 ? (4u, 0)
                : frame.Format == PixelFormats.Bgr32 ? (3u, 0)
                : frame.Format == PixelFormats.Gray16 ? (1u, 2)
                : frame.Format == PixelFormats.Rgb48 ? (3u, 2)
                : frame.Format == PixelFormats.Rgba64 ? (4u, 2)
                : frame.Format == PixelFormats.Gray32Float ? (1u, 5)
                : frame.Format == PixelFormats.Indexed8 ? (3u, 0)
                : throw new InvalidDataException($"暂不支持解析该图像像素格式：{frame.Format}。");
            channels.Add(type.Item1); depths.Add(type.Item2);
        }
        return new(originalPath, decoder.Frames[0].PixelWidth, decoder.Frames[0].PixelHeight, channels, depths, "", false, []);
    }

    public static (int Pages, string Hash) Export(byte[] encoded, string destination, ImageMetadata info,
        int? sourcePageIndex = null)
    {
        using var input = new MemoryStream(encoded, false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count != info.Channels.Count) throw new InvalidDataException($"图像页数不符：元数据 {info.Channels.Count}，实际 {decoder.Frames.Count}。");
        for (int i = 0; i < decoder.Frames.Count; i++) Validate(decoder.Frames[i], info, i);
        if (sourcePageIndex is int index && (index < 0 || index >= decoder.Frames.Count))
            throw new InvalidDataException("拆分图像页索引超出范围。");
        IReadOnlyList<BitmapFrame> frames = sourcePageIndex is int pageIndex
            ? new[] { decoder.Frames[pageIndex] } : decoder.Frames;
        string extension = Path.GetExtension(destination).ToLowerInvariant();
        string container = Container(extension);
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            if (sourcePageIndex == null && container == decoder.CodecInfo.ContainerFormat.ToString()) output.Write(encoded);
            else if (extension == ".aqimg")
            {
                var writer = new ProtoWriter();
                foreach (var frame in frames)
                {
                    using var page = new MemoryStream();
                    BitmapEncoder encoder = info.Depths.Any(d => d == 5)
                        ? new TiffBitmapEncoder { Compression = TiffCompressOption.None }
                        : new PngBitmapEncoder();
                    SaveFrames(encoder, new[] { frame }, page);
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
                SaveFrames(encoder, frames, output);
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

    private static void SaveFrames(BitmapEncoder encoder, IReadOnlyList<BitmapFrame> frames, Stream output)
    {
        if (encoder is TiffBitmapEncoder && frames.Any(f => f.Format == PixelFormats.Gray32Float))
        {
            WriteUncompressedFloatTiff(frames, output);
            return;
        }
        foreach (var frame in frames) encoder.Frames.Add(BitmapFrame.Create(frame));
        encoder.Save(output);
    }

    // WIC's TIFF encoder can silently quantize Gray32Float to Gray16. A small
    // baseline TIFF writer keeps IEEE float bits (and mixed-page depths) intact.
    private static void WriteUncompressedFloatTiff(IReadOnlyList<BitmapFrame> frames, Stream output)
    {
        const int entryCount = 12;
        const int directoryBytes = 2 + entryCount * 12 + 4;
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write((ushort)0x4949); writer.Write((ushort)42); writer.Write((uint)8);
        long offset = 8;
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            bool floating = frame.Format == PixelFormats.Gray32Float;
            if (!floating && frame.Format != PixelFormats.Gray8 && frame.Format != PixelFormats.Gray16)
                throw new InvalidDataException("浮点混合 TIFF 暂仅支持灰度页。");
            byte[] pixels = Pixels(frame);
            long pixelsOffset = checked(offset + directoryBytes);
            long next = checked(pixelsOffset + pixels.Length + (pixels.Length & 1));
            if (next > uint.MaxValue) throw new InvalidDataException("导出 TIFF 超出经典 TIFF 的 4 GiB 限制。");
            writer.Write((ushort)entryCount);
            void Tag(ushort id, ushort type, uint value)
            { writer.Write(id); writer.Write(type); writer.Write((uint)1); writer.Write(value); }
            Tag(256, 4, (uint)frame.PixelWidth); Tag(257, 4, (uint)frame.PixelHeight);
            Tag(258, 3, (uint)frame.Format.BitsPerPixel); Tag(259, 3, 1); // no compression
            Tag(262, 3, 1); Tag(273, 4, (uint)pixelsOffset); Tag(274, 3, 1);
            Tag(277, 3, 1); Tag(278, 4, (uint)frame.PixelHeight);
            Tag(279, 4, (uint)pixels.Length); Tag(284, 3, 1); Tag(339, 3, floating ? 3u : 1u);
            writer.Write(i + 1 == frames.Count ? 0u : (uint)next);
            writer.Write(pixels);
            if ((pixels.Length & 1) != 0) writer.Write((byte)0);
            offset = next;
        }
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
