using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TransVfpack.Core;

internal static class LabelWriters
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static byte[] AqLabel(ImageMetadata image, string toolType, IReadOnlyList<LabelColumn> columns,
        PageContext? pageContext = null)
    {
        var p = new ProtoWriter();
        int dataset = toolType switch
        {
            "Segmentation" or "UnsuperSegmentation" or "ELUnsuperSegmentation" => 1,
            "Detection" or "FastDetection" or "OCR" => 2,
            "Classification" or "UnsuperClassification" => 3,
            "Location" => 4,
            _ => 0
        };
        p.Int(1, dataset);
        p.Message(2, s => { s.Float(1, image.Width); s.Float(2, image.Height); });
        foreach (var column in columns)
        {
            string role = Role(column.Name);
            if (role == "tagged_polygons") continue;
            foreach (var r in column.Regions)
            {
                if (r.Name == "VFLOW:Without-Training") { p.Message(6, w => Polygon(w, r)); continue; }
                if (r.Name == "VFLOW:Hard-Case") { p.Message(7, w => Polygon(w, r)); continue; }
                if (role != "truth") continue;
                p.Message(5, w =>
                {
                    w.Message(1, poly => Polygon(poly, r));
                    w.Text(2, r.Name);
                    w.Float(3, r.Score);
                    float degree = (360f - r.Angle * 180f / MathF.PI) % 360f;
                    if (degree < 0) degree += 360f;
                    w.Float(5, degree);
                    if (dataset == 4 && r.Outer.Count > 0)
                    {
                        // Location readers require the first keypoint (center/size/angle).
                        var rect = LocationRect(r);
                        w.Message(4, k =>
                        {
                            k.Message(1, point => { point.Float(1, rect.X); point.Float(2, rect.Y); });
                            k.Text(2, r.Name); k.Float(3, r.Score); k.Float(4, degree);
                            k.Float(6, rect.Width); k.Float(7, rect.Height);
                        });
                    }
                    w.Extension(15, "vfpack", r);
                });
            }
        }
        // Preserve all columns, train/test tags, IDs and extra fields; unknown Any
        // payload is valid protobuf BytesValue and does not affect older readers.
        p.Extension(15, "vfpack", new { image, toolType, columns, pageContext });
        return p.ToArray();
    }

    private static (float X, float Y, float Width, float Height) LocationRect(LabelRegion r)
    {
        float c = MathF.Cos(r.Angle), s = MathF.Sin(r.Angle);
        var points = r.Outer.Select(v => (X: v.X * c + v.Y * s, Y: -v.X * s + v.Y * c)).ToArray();
        float minX = points.Min(v => v.X), maxX = points.Max(v => v.X);
        float minY = points.Min(v => v.Y), maxY = points.Max(v => v.Y);
        float x = (minX + maxX) / 2, y = (minY + maxY) / 2;
        return (x * c - y * s, x * s + y * c, maxX - minX, maxY - minY);
    }
    private static void Polygon(ProtoWriter p, LabelRegion r)
    {
        // SDK's Aqlabel loader reverses rings; reverse here to round-trip winding.
        p.Message(1, w => Ring(w, r.Outer));
        foreach (var hole in r.Holes) p.Message(2, w => Ring(w, hole));
    }
    private static void Ring(ProtoWriter p, IReadOnlyList<Vertex> ring)
    {
        foreach (var v in ring.Reverse()) p.Message(1, w => { w.Float(1, v.X); w.Float(2, v.Y); });
    }
    internal static string Role(string column) => column[(column.LastIndexOf('/') + 1)..];

    public static byte[] LabelMe(ImageMetadata image, string relativeImage, IReadOnlyList<LabelColumn> columns,
        PageContext? pageContext = null, IReadOnlyDictionary<string, bool>? imageFlags = null,
        object? sourceAnnotation = null)
    {
        var shapes = new List<object>();
        int group = 0;
        foreach (var col in columns)
        {
            string role = Role(col.Name);
            if (role == "tagged_polygons") continue;
            foreach (var region in col.Regions)
            {
                bool special = region.Name is "VFLOW:Without-Training" or "VFLOW:Hard-Case";
                if (role != "truth" && !special) continue;
                int id = ++group;
                foreach (var polygon in StandardPolygons(region))
                {
                    shapes.Add(new
                    {
                        label = region.Name,
                        points = polygon,
                        group_id = id,
                        description = special ? "VisionFlow 特殊区域" : "",
                        shape_type = "polygon",
                        flags = new Dictionary<string, bool>(),
                        mask = (string?)null,
                        vfpack_region_id = region.Id,
                        vfpack_column = region.Column,
                        vfpack_score = region.Score,
                        vfpack_angle = region.Angle,
                        vfpack_extra_fields = region.ExtraFields
                    });
                }
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = "5.5.0",
            flags = imageFlags ?? new Dictionary<string, bool>(),
            shapes,
            imagePath = relativeImage.Replace('\\', '/'),
            imageData = (string?)null,
            imageHeight = (int)image.Height,
            imageWidth = (int)image.Width,
            vfpack = new { image, columns, pageContext, sourceAnnotation }
        }, JsonOptions);
    }

    /// <summary>
    /// LabelMe polygons have no native hole semantics. Split holed polygons into
    /// exact horizontal trapezoids with a shared group_id instead of filling holes
    /// or misrepresenting inner rings as additional foreground regions.
    /// </summary>
    internal static IEnumerable<double[][]> StandardPolygons(LabelRegion region)
    {
        if (region.Outer.Count < 3) throw new InvalidDataException($"区域 {region.Id} 少于三个顶点。");
        if (region.Holes.Count == 0)
        {
            yield return region.Outer.Select(p => new[] { (double)p.X, p.Y }).ToArray();
            yield break;
        }
        var rings = new[] { region.Outer }.Concat(region.Holes).ToArray();
        if (rings.Any(r => r.Count < 3)) throw new InvalidDataException("内环少于三个顶点。");
        var ys = rings.SelectMany(r => r).Select(v => (double)v.Y).Distinct().Order().ToArray();
        var edges = rings.SelectMany(r => Enumerable.Range(0, r.Count)
            .Select(i => (A: r[i], B: r[(i + 1) % r.Count])))
            .Where(e => e.A.Y != e.B.Y).ToArray();
        for (int i = 0; i < ys.Length - 1; i++)
        {
            double top = ys[i], bottom = ys[i + 1], mid = (top + bottom) / 2;
            var crossings = edges.Where(e => mid > Math.Min(e.A.Y, e.B.Y) && mid < Math.Max(e.A.Y, e.B.Y))
                .Select(e => (e.A, e.B, MidX: XAt(e.A, e.B, mid))).OrderBy(e => e.MidX).ToArray();
            if (crossings.Length % 2 != 0) throw new InvalidDataException("多边形内外环交点不成对。");
            for (int j = 0; j < crossings.Length; j += 2)
            {
                var left = crossings[j]; var right = crossings[j + 1];
                if (right.MidX - left.MidX <= 1e-10) continue;
                yield return new[]
                {
                    new[] { XAt(left.A, left.B, top), top },
                    new[] { XAt(right.A, right.B, top), top },
                    new[] { XAt(right.A, right.B, bottom), bottom },
                    new[] { XAt(left.A, left.B, bottom), bottom }
                }.DistinctBy(v => (v[0], v[1])).ToArray();
            }
        }
    }
    private static double XAt(Vertex a, Vertex b, double y) => a.X + (y - a.Y) * ((double)b.X - a.X) / ((double)b.Y - a.Y);
}

/// <summary>Minimal protobuf wire writer for the published aqlabel.proto schema.</summary>
internal sealed class ProtoWriter
{
    private readonly MemoryStream stream = new();
    private void Varint(ulong value)
    {
        while (value >= 128) { stream.WriteByte((byte)((value & 127) | 128)); value >>= 7; }
        stream.WriteByte((byte)value);
    }
    public void Int(int field, int value) { Varint((ulong)(field << 3)); Varint((ulong)value); }
    public void Float(int field, float value)
    {
        Varint((ulong)((field << 3) | 5));
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes, value);
        stream.Write(bytes);
    }
    public void Bytes(int field, byte[] value)
    {
        Varint((ulong)((field << 3) | 2)); Varint((ulong)value.Length); stream.Write(value);
    }
    public void Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));
    public void Message(int field, Action<ProtoWriter> write)
    {
        var child = new ProtoWriter(); write(child); Bytes(field, child.ToArray());
    }
    public void Extension(int field, string key, object value)
    {
        Message(field, entry =>
        {
            entry.Text(1, key);
            entry.Message(2, any =>
            {
                any.Text(1, "type.googleapis.com/google.protobuf.BytesValue");
                any.Message(2, bytes => bytes.Bytes(1, JsonSerializer.SerializeToUtf8Bytes(value, LabelWriters.JsonOptions)));
            });
        });
    }
    public byte[] ToArray() => stream.ToArray();
}
