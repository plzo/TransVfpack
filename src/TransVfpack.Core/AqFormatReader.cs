using System.Buffers.Binary;
using System.Text;

namespace TransVfpack.Core;

public sealed record AqLabelData(float Width, float Height, int DatasetType, string ToolType,
    IReadOnlyList<LabelColumn> Columns, IReadOnlyDictionary<string, bool> ImageFlags,
    IReadOnlyList<string> Warnings, string OriginalBase64);

/// <summary>Bounded protobuf decoding for the published AQIMG and AQLABEL schemas.</summary>
public static class AqFormatReader
{
    private readonly record struct Field(int Id, int Wire, ulong Integer, byte[] Bytes)
    {
        public float Float()
        {
            if (Wire != 5) throw new InvalidDataException("浮点字段编码类型错误。");
            float value = BitConverter.Int32BitsToSingle(unchecked((int)Integer));
            if (!float.IsFinite(value)) throw new InvalidDataException("标注包含非有限坐标或属性。");
            return value;
        }
        public byte[] Message() => Wire == 2 ? Bytes : throw new InvalidDataException("消息字段编码类型错误。");
        public string Text() => new UTF8Encoding(false, true).GetString(Message());
    }

    private static IReadOnlyList<Field> Fields(byte[] bytes, int depth = 0)
    {
        if (depth > 12) throw new InvalidDataException("protobuf 嵌套过深。");
        var fields = new List<Field>(); int offset = 0;
        ulong Varint()
        {
            ulong value = 0;
            for (int i = 0; i < 10; i++)
            {
                if (offset == bytes.Length) throw new InvalidDataException("protobuf varint 被截断。");
                byte b = bytes[offset++];
                if (i == 9 && b > 1) throw new InvalidDataException("protobuf varint 溢出。");
                value |= (ulong)(b & 127) << (i * 7);
                if ((b & 128) == 0) return value;
            }
            throw new InvalidDataException("protobuf varint 过长。");
        }
        byte[] Take(int length)
        {
            if (length < 0 || length > bytes.Length - offset) throw new InvalidDataException("protobuf 字段被截断。");
            byte[] data = bytes.AsSpan(offset, length).ToArray(); offset += length; return data;
        }
        while (offset < bytes.Length)
        {
            if (fields.Count >= 2_000_000) throw new InvalidDataException("protobuf 字段数量超出限制。");
            ulong tag = Varint(); int wire = (int)(tag & 7);
            if ((tag >> 3) is 0 or > 536870911) throw new InvalidDataException("protobuf 字段编号无效。");
            int id = (int)(tag >> 3); ulong integer = 0; byte[] data = [];
            switch (wire)
            {
                case 0: integer = Varint(); break;
                case 1: data = Take(8); break;
                case 2:
                    ulong length = Varint();
                    if (length > int.MaxValue) throw new InvalidDataException("protobuf 字段长度溢出。");
                    data = Take((int)length); break;
                case 5: integer = BinaryPrimitives.ReadUInt32LittleEndian(Take(4)); break;
                default: throw new InvalidDataException("不支持或损坏的 protobuf 编码类型。");
            }
            fields.Add(new(id, wire, integer, data));
        }
        return fields;
    }

    public static IReadOnlyList<byte[]> ReadImages(byte[] data)
    {
        var pages = new List<byte[]>();
        foreach (var f in Fields(data))
        {
            if (f.Id != 1) continue;
            byte[] page = f.Message();
            if (page.Length == 0 || pages.Count >= 4096) throw new InvalidDataException("AQIMG 存在空页或超过4096页。");
            pages.Add(page);
        }
        if (pages.Count == 0) throw new InvalidDataException("AQIMG 没有图像页。");
        return pages;
    }

    public static AqLabelData ReadLabel(byte[] data)
    {
        if (data.Length == 0) throw new InvalidDataException("AQLABEL 文件为空。");
        float width = 0, height = 0; int dataset = 0; string name = "";
        var regions = new List<byte[]>(); var masks = new List<byte[]>(); var hardcases = new List<byte[]>();
        foreach (var f in Fields(data))
        {
            switch (f.Id)
            {
                case 1:
                    if (f.Wire != 0 || f.Integer > int.MaxValue) throw new InvalidDataException("AQLABEL 数据集类型编码无效。");
                    dataset = (int)f.Integer; break;
                case 2:
                    foreach (var s in Fields(f.Message(), 1))
                    { if (s.Id == 1) width = s.Float(); else if (s.Id == 2) height = s.Float(); }
                    break;
                case 3: name = f.Text(); break;
                case 4: _ = f.Float(); break;
                case 5: regions.Add(f.Message()); break;
                case 6: masks.Add(f.Message()); break;
                case 7: hardcases.Add(f.Message()); break;
            }
        }
        if (width <= 0 || height <= 0 || width != MathF.Truncate(width) || height != MathF.Truncate(height)
            || width >= int.MaxValue || height >= int.MaxValue)
            throw new InvalidDataException("AQLABEL 缺少有效的整数图像尺寸。");
        var truth = new List<LabelRegion>(); var special = new List<LabelRegion>();
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal); var warnings = new List<string>();
        if (dataset == 3 && name.Length > 0) flags[name] = true;
        for (int i = 0; i < regions.Count; i++)
        {
            var r = Region(regions[i], i, dataset);
            if (dataset == 3 && r.Outer.Count == 0 && r.Holes.Count == 0 && r.Name.Length > 0)
            { flags[r.Name] = true; continue; }
            CheckPolygon(r); truth.Add(r);
        }
        void AddSpecial(IEnumerable<byte[]> values, string label)
        {
            foreach (var bytes in values)
            {
                var p = Polygon(bytes);
                var r = new LabelRegion("special-" + special.Count, p.Outer, p.Holes, 0, label, 0,
                    new Dictionary<string, string>(), "aqlabel/mask");
                CheckPolygon(r); special.Add(r);
            }
        }
        AddSpecial(masks, "VFLOW:Without-Training"); AddSpecial(hardcases, "VFLOW:Hard-Case");
        string type = dataset switch { 1 => "Segmentation", 2 => "Detection", 3 => "Classification", 4 => "Location", _ => "Unknown" };
        if (type == "Unknown") warnings.Add("AQLABEL 数据集类型未知；已按显式多边形转换，未猜测任务类型。");
        return new(width, height, dataset, type,
            new[] { new LabelColumn("aqlabel/truth", "visionflow::props::PolygonRegionList", truth),
                new LabelColumn("aqlabel/mask", "visionflow::props::PolygonRegionList", special) },
            flags, warnings, Convert.ToBase64String(data));
    }

    private static LabelRegion Region(byte[] bytes, int index, int dataset)
    {
        IReadOnlyList<Vertex> outer = Array.Empty<Vertex>(); IReadOnlyList<IReadOnlyList<Vertex>> holes = Array.Empty<IReadOnlyList<Vertex>>();
        string name = ""; float score = 0, angle = 0; var keypoints = new List<byte[]>();
        foreach (var f in Fields(bytes, 1))
        {
            switch (f.Id)
            {
                case 1: var p = Polygon(f.Message()); outer = p.Outer; holes = p.Holes; break;
                case 2: name = f.Text(); break;
                case 3: score = f.Float(); break;
                case 4: keypoints.Add(f.Message()); break;
                case 5: angle = Radians(f.Float()); break;
            }
        }
        if (dataset == 4)
        {
            if (keypoints.Count == 0) throw new InvalidDataException("定位标注缺少关键点。");
            Vertex center = new(0, 0); float w = 0, h = 0;
            foreach (var f in Fields(keypoints[0], 2))
            {
                switch (f.Id)
                {
                    case 1: center = Point(f.Message()); break;
                    case 2: name = f.Text(); break;
                    case 3: score = f.Float(); break;
                    case 4: angle = Radians(f.Float()); break;
                    case 5: _ = f.Float(); break;
                    case 6: w = f.Float(); break;
                    case 7: h = f.Float(); break;
                }
            }
            if (w < 0 || h < 0) throw new InvalidDataException("定位框长宽不能为负。");
            if (w == 0 || h == 0) w = h = 80;
            if (!float.IsFinite(w * h) || !float.IsFinite(center.X + w) || !float.IsFinite(center.Y + h))
                throw new InvalidDataException("定位框坐标或尺寸溢出。");
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            outer = new[] { (w / 2, h / 2), (-w / 2, h / 2), (-w / 2, -h / 2), (w / 2, -h / 2) }
                .Select(p => new Vertex(center.X + p.Item1 * c - p.Item2 * s, center.Y + p.Item1 * s + p.Item2 * c)).ToArray();
            holes = Array.Empty<IReadOnlyList<Vertex>>();
        }
        return new("region-" + index, outer, holes, angle, name, score,
            new Dictionary<string, string> { ["aqlabel_region_base64"] = Convert.ToBase64String(bytes) }, "aqlabel/truth");
    }
    private static (IReadOnlyList<Vertex> Outer, IReadOnlyList<IReadOnlyList<Vertex>> Holes) Polygon(byte[] bytes)
    {
        IReadOnlyList<Vertex> outer = Array.Empty<Vertex>(); var holes = new List<IReadOnlyList<Vertex>>();
        foreach (var f in Fields(bytes, 2))
        { if (f.Id == 1) outer = Ring(f.Message()); else if (f.Id == 2) holes.Add(Ring(f.Message())); }
        return (outer, holes);
    }
    private static IReadOnlyList<Vertex> Ring(byte[] bytes)
    {
        var vertices = new List<Vertex>();
        foreach (var f in Fields(bytes, 3)) if (f.Id == 1) vertices.Add(Point(f.Message()));
        vertices.Reverse(); // Match official Aqlabel::convert winding.
        return vertices;
    }
    private static Vertex Point(byte[] bytes)
    {
        float x = 0, y = 0;
        foreach (var f in Fields(bytes, 4)) { if (f.Id == 1) x = f.Float(); else if (f.Id == 2) y = f.Float(); }
        return new(x, y);
    }
    private static void CheckPolygon(LabelRegion r)
    {
        if (r.Outer.Count < 3 || r.Holes.Any(h => h.Count < 3))
            throw new InvalidDataException("AQLABEL 多边形或内环少于三个顶点，不能静默丢弃。");
    }
    private static float Radians(float degree) => ((360 - degree % 360) % 360) * MathF.PI / 180;
}
