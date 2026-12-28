using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TransVfpack.Core;

// Dependency-free, executable regression suite. Artifacts stay out of source.
string workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
string artifacts = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(workspace, ".agent-artifacts", "regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(artifacts);
int passed = 0;
async Task Test(string name, Func<Task> action)
{
    try { await action(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex) { Console.Error.WriteLine("FAIL " + name + ": " + ex); Environment.ExitCode = 1; }
}
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
string Pack(string name, Action<ZipArchive> fill)
{
    string file = Path.Combine(artifacts, name + ".vfpack");
    using var zip = ZipFile.Open(file, ZipArchiveMode.Create); fill(zip); return file;
}
void Entry(ZipArchive z, string name, byte[] bytes)
{
    using var s = z.CreateEntry(name).Open(); s.Write(bytes);
}
byte[] Archive(Action<BinaryWriter> write)
{
    using var m = new MemoryStream(); using (var w = new BinaryWriter(m, Encoding.UTF8, true)) { w.Write((byte)1); write(w); } return m.ToArray();
}
void Text(BinaryWriter w, string text) { byte[] b = Encoding.UTF8.GetBytes(text); w.Write((ulong)b.Length); w.Write(b); }
byte[] Png(byte value)
{
    var b = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new byte[] { value, 2, 3, 4 }, 2);
    var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(b)); using var m = new MemoryStream(); e.Save(m); return m.ToArray();
}
byte[] Info(string path, string fingerprint, int pages = 1) => Archive(w =>
{
    w.Write((uint)2); Text(w, path); w.Write(2f); w.Write(2f);
    w.Write((ulong)pages); for (int i = 0; i < pages; i++) w.Write((uint)1);
    w.Write((ulong)pages); for (int i = 0; i < pages; i++) w.Write((int)0);
    Text(w, fingerprint); w.Write(false); w.Write((long)0);
    w.Write((uint)0); w.Write((ulong)0); w.Write((ulong)0); // Tags v0 once; two sets.
    w.Write((ulong)0); Text(w, ""); w.Write((ulong)0);
});
byte[] EmptyLabel() => Archive(w => { w.Write((uint)1); Text(w, "visionflow::props::PolygonRegionList"); w.Write((ulong)0); });
string hash = Convert.ToBase64String(MD5.HashData(Encoding.UTF8.GetBytes("分割/truth"))).Replace('+', '-').Replace('/', '_');
void Base(ZipArchive z, params (uint Id, string Name)[] samples)
{
    Entry(z, "metadata.json", JsonSerializer.SerializeToUtf8Bytes(new
    {
        pack_version = 1,
        label_column_ids = new[] { "分割/truth" },
        view_column_ids = Array.Empty<string>(),
        extra_fields = new Dictionary<string, string> { ["from-tool_type_map"] = "{\"分割\":\"Segmentation\"}" }
    }));
    Entry(z, "sample_idx", Archive(w =>
    {
        w.Write((uint)1); w.Write((ulong)samples.Length);
        foreach (var s in samples) { w.Write(s.Id); Text(w, "fp-" + s.Id); }
        w.Write(samples.Length > 0 ? samples.Max(s => s.Id) : 0u);
    }));
    foreach (var s in samples)
    {
        Entry(z, "image_infos/" + s.Id, Info("C:\\中文路径\\" + s.Name, "fp-" + s.Id));
        Entry(z, "images/" + s.Id, Png((byte)s.Id));
        Entry(z, $"labels/{hash}/{s.Id}", EmptyLabel());
    }
}
async Task<ConversionResult> Run(string pack, string output, LabelFormats formats = LabelFormats.AqLabel | LabelFormats.LabelMe,
    CancellationToken token = default) => await new ConversionService().ConvertAsync(new([pack], Path.Combine(artifacts, output), formats), cancellationToken: token);

await Test("稀疏ID、中文输入和原名、同主名隔离、空标签双格式", async () =>
{
    string pack = Pack("中文输入", z => Base(z, (3, "同名.png"), (99, "同名.tif")));
    var r = await Run(pack, "中文输出"); Check(r.Success && r.ConvertedSamples == 2, "转换未全部成功");
    Check(r.Samples.All(s => s.ImagePath.Contains("sample-")), "重名未隔离");
    Check(r.Samples.All(s => s.LabelPaths.Count == 2), "双格式缺失");
    foreach (var s in r.Samples)
    {
        Check(Path.GetFileName(s.ImagePath) == (s.SampleId == 3 ? "同名.png" : "同名.tif"), "原名变更");
        foreach (string l in s.LabelPaths) Check(Path.GetFileNameWithoutExtension(l) == "同名", "标注名不匹配");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(r.OutputDirectory, s.LabelPaths.Single(l => l.EndsWith(".json")))));
        Check(doc.RootElement.GetProperty("shapes").GetArrayLength() == 0, "空标签非空");
    }
    try { await Run(pack, "中文输出"); throw new Exception("允许覆盖非空目录"); } catch (IOException) { }
});
await Test("只输出指定标注格式", async () =>
{
    string pack = Pack("单格式", z => Base(z, (1, "图像.png")));
    var r = await Run(pack, "单格式输出", LabelFormats.LabelMe);
    Check(r.Success && r.Samples[0].LabelPaths.Count == 1 && r.Samples[0].LabelPaths[0].EndsWith(".json"), "格式选择失效");
});
await Test("缺图会明确失败且不留下半成品", async () =>
{
    string pack = Pack("缺图", z => Base(z, (1, "图像.png")));
    using (var z = ZipFile.Open(pack, ZipArchiveMode.Update)) z.GetEntry("images/1")!.Delete();
    var r = await Run(pack, "缺图输出"); Check(!r.Success && r.Errors.Count > 0 && r.ConvertedSamples == 0, "缺图未报告");
    Check(!Directory.EnumerateFiles(Path.Combine(r.OutputDirectory, "label"), "*", SearchOption.AllDirectories).Any(), "留下不匹配标注");
});
await Test("损坏标注严格拒绝而不静默转空标签", async () =>
{
    string pack = Pack("坏标签", z => Base(z, (1, "图像.png")));
    using (var z = ZipFile.Open(pack, ZipArchiveMode.Update)) { z.GetEntry($"labels/{hash}/1")!.Delete(); Entry(z, $"labels/{hash}/1", [1, 1]); }
    var r = await Run(pack, "坏标签输出"); Check(!r.Success && r.ConvertedSamples == 0 && r.Errors.Count > 0, "坏标签未报告");
});
await Test("路径穿越名称不会逃出输出目录", async () =>
{
    string pack = Pack("路径穿越", z => Base(z, (1, "../../安全名.png")));
    var r = await Run(pack, "穿越输出"); Check(r.Success, "合法basename未提取");
    Check(r.Samples[0].ImagePath == Path.Combine("source", "安全名.png"), "输出穿越");
});
await Test("预取消不处理样本但写报告", async () =>
{
    string pack = Pack("取消", z => Base(z, (1, "图像.png")));
    using var c = new CancellationTokenSource(); c.Cancel(); var r = await Run(pack, "取消输出", token: c.Token);
    Check(r.Cancelled && !r.Success && File.Exists(Path.Combine(r.OutputDirectory, "report.json")), "取消未报告");
});
await Test("内环分解保留精确面积与孔洞", () =>
{
    IReadOnlyList<Vertex> outer = [new(0, 0), new(10, 0), new(10, 10), new(0, 10)];
    IReadOnlyList<Vertex> hole = [new(2, 2), new(2, 8), new(8, 8), new(8, 2)];
    var region = new LabelRegion("id", outer, [hole], 0, "NG", 0, new Dictionary<string, string>());
    var polygons = LabelWriters.StandardPolygons(region).ToArray();
    double area = polygons.Sum(p => Math.Abs(Enumerable.Range(0, p.Length).Sum(i => p[i][0] * p[(i + 1) % p.Length][1] - p[(i + 1) % p.Length][0] * p[i][1])) / 2);
    Check(Math.Abs(area - 64) < 1e-8, "孔洞面积被填充");
    Check(polygons.All(p => p.Length >= 3), "存在退化片段"); return Task.CompletedTask;
});
await Test("大端与尾部校验", () =>
{
    byte[] bytes = [0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    Check(CerealReader.ReadIndex(bytes).Count == 0, "大端空索引读取失败");
    try { CerealReader.ReadIndex(bytes.Concat(new byte[] { 1 }).ToArray()); throw new Exception("未拒绝尾部"); }
    catch (InvalidDataException) { } return Task.CompletedTask;
});
await Test("多页 TIFF 保留全部页", async () =>
{
    string pack = Pack("多页", z => Base(z, (8, "双页.tif")));
    using (var z = ZipFile.Open(pack, ZipArchiveMode.Update))
    {
        z.GetEntry("image_infos/8")!.Delete(); Entry(z, "image_infos/8", Info("C:\\双页.tif", "fp-8", 2));
        z.GetEntry("images/8")!.Delete(); var e = new TiffBitmapEncoder();
        for (byte i = 0; i < 2; i++) { using var p = new MemoryStream(Png(i)); var d = BitmapDecoder.Create(p, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); e.Frames.Add(BitmapFrame.Create(d.Frames[0])); }
        using var m = new MemoryStream(); e.Save(m); Entry(z, "images/8", m.ToArray());
    }
    var r = await Run(pack, "多页输出"); Check(r.Success && r.Samples[0].Pages == 2, "多页丢失");
});
Console.WriteLine($"{passed}/9 passed. Artifacts: {artifacts}");
