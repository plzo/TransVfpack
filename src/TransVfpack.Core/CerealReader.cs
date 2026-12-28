using System.Buffers.Binary;
using System.Text;

namespace TransVfpack.Core;

/// <summary>Bounded reader for the SDK's cereal PortableBinary archives.</summary>
internal sealed class CerealReader
{
    private readonly byte[] data;
    private readonly bool littleEndian;
    private readonly Dictionary<string, uint> versions = [];
    private int position;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public CerealReader(byte[] bytes)
    {
        data = bytes;
        byte endian = Byte();
        if (endian > 1) throw new InvalidDataException("无效的 cereal 字节序标志。");
        littleEndian = endian == 1;
    }

    public int Remaining => data.Length - position;
    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > Remaining) throw new InvalidDataException("数据被截断或字段长度无效。");
        var span = data.AsSpan(position, count);
        position += count;
        return span;
    }
    public byte Byte() => Take(1)[0];
    public uint UInt32() => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(Take(4)) : BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public ulong UInt64() => littleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(Take(8)) : BinaryPrimitives.ReadUInt64BigEndian(Take(8));
    public float Single()
    {
        float value = BitConverter.Int32BitsToSingle(unchecked((int)UInt32()));
        if (!float.IsFinite(value)) throw new InvalidDataException("存在非有限浮点坐标或属性。");
        return value;
    }
    public int Count(int minimumBytes = 1)
    {
        ulong value = UInt64();
        if (value > int.MaxValue || value > (ulong)(Remaining / minimumBytes))
            throw new InvalidDataException("容器长度超出剩余数据范围。");
        return (int)value;
    }
    public string String() => StrictUtf8.GetString(Take(Count()));
    public void SkipBlob() => Take(Count());
    public uint Version(string type, params uint[] accepted)
    {
        if (versions.TryGetValue(type, out var existing)) return existing;
        uint version = UInt32();
        if (!accepted.Contains(version)) throw new InvalidDataException($"不支持的 {type} 版本：{version}。");
        versions.Add(type, version);
        return version;
    }
    public void End()
    {
        if (Remaining != 0) throw new InvalidDataException($"数据含有未解析的尾部（{Remaining} 字节），为避免遗漏已停止。");
    }
    public IReadOnlyList<Vertex> Ring()
    {
        int count = Count(8);
        var points = new Vertex[count];
        for (int i = 0; i < count; i++) points[i] = new(Single(), Single());
        return points;
    }
    public IReadOnlyDictionary<string, string> StringMap()
    {
        int count = Count(16);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
            if (!fields.TryAdd(String(), String())) throw new InvalidDataException("重复的扩展字段键。");
        return fields;
    }

    private IReadOnlyList<string> Tags()
    {
        Version("Tags", 0);
        int count = Count(8);
        var tags = new string[count];
        for (int i = 0; i < count; i++) tags[i] = String();
        return tags;
    }
    public static ImageMetadata ReadImageInfo(byte[] data)
    {
        var r = new CerealReader(data);
        uint version = r.Version("ImageInfo", 1, 2);
        string path = r.String();
        float width = r.Single(), height = r.Single();
        int pageCount = r.Count(4);
        var channels = new uint[pageCount];
        for (int i = 0; i < pageCount; i++) channels[i] = r.UInt32();
        int depthCount = r.Count(4);
        var depths = new int[depthCount];
        for (int i = 0; i < depthCount; i++) depths[i] = checked((int)r.UInt32());
        string fingerprint = r.String();
        byte camera = r.Byte();
        if (camera > 1) throw new InvalidDataException("无效的相机来源标志。");
        r.UInt64(); // import_time
        var tags = r.Tags();
        var descriptorTags = r.Tags();
        r.SkipBlob(); // thumbnail image is not the source image.
        r.SkipBlob(); // prop_image_dump_prefix can contain binary, not UTF-8.
        if (version >= 2)
        {
            int count = r.Count(4);
            for (int i = 0; i < count; i++) r.Single();
            if (count != 0 && count != 6) throw new InvalidDataException("无效的三维转换系数。");
        }
        r.End();
        if (width <= 0 || height <= 0 || width != MathF.Truncate(width) || height != MathF.Truncate(height)
            || width > int.MaxValue || height > int.MaxValue || pageCount == 0 || pageCount != depthCount)
            throw new InvalidDataException("图像元数据的尺寸、页数或深度无效。");
        return new(path, width, height, channels, depths, fingerprint, camera == 1,
            tags.Concat(descriptorTags).Distinct().ToArray());
    }

    public static IReadOnlyDictionary<uint, string> ReadIndex(byte[] data)
    {
        var r = new CerealReader(data);
        r.Version("DataPackSampleIndex", 1);
        int count = r.Count(12);
        var ids = new SortedDictionary<uint, string>();
        for (int i = 0; i < count; i++)
            if (!ids.TryAdd(r.UInt32(), r.String())) throw new InvalidDataException("样本索引含有重复 ID。");
        r.UInt32(); // max_sample_id is not a sample count: IDs can be sparse.
        r.End();
        return ids;
    }

    public static LabelColumn ReadLabel(string column, byte[] data)
    {
        var r = new CerealReader(data);
        r.Version("Label", 1);
        string type = r.String();
        int count = r.Count(12);
        var regions = new List<LabelRegion>(count);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = r.String();
            if (!keys.Add(key)) throw new InvalidDataException("标注区域含有重复 ID。");
            r.Version("LabelRegion", 1);
            var outer = r.Ring();
            int holeCount = r.Count(8);
            var holes = new List<IReadOnlyList<Vertex>>(holeCount);
            for (int j = 0; j < holeCount; j++) holes.Add(r.Ring());
            regions.Add(new(key, outer, holes, r.Single(), r.String(), r.Single(), r.StringMap(), column));
        }
        r.End();
        return new(column, type, regions);
    }
}
