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
int passed = 0, total = 0;
async Task Test(string name, Func<Task> action)
{
    total++;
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
byte[] Info(string path, string fingerprint, int pages = 1, uint channels = 1, int depth = 0) => Archive(w =>
{
    w.Write((uint)2); Text(w, path); w.Write(2f); w.Write(2f);
    w.Write((ulong)pages); for (int i = 0; i < pages; i++) w.Write(channels);
    w.Write((ulong)pages); for (int i = 0; i < pages; i++) w.Write(depth);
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
void ReplaceImage(string pack, uint id, string originalName, int pages)
{
    using var zip = ZipFile.Open(pack, ZipArchiveMode.Update);
    zip.GetEntry($"image_infos/{id}")!.Delete();
    Entry(zip, $"image_infos/{id}", Info("C:\\中文路径\\" + originalName, "fp-" + id, pages));
    zip.GetEntry($"images/{id}")!.Delete();
    var encoder = new TiffBitmapEncoder();
    for (int page = 0; page < pages; page++)
    {
        using var input = new MemoryStream(Png((byte)(page + 10)));
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
    }
    using var output = new MemoryStream(); encoder.Save(output);
    Entry(zip, $"images/{id}", output.ToArray());
}
byte[] PolygonLabel() => Archive(w =>
{
    w.Write((uint)1); Text(w, "visionflow::props::PolygonRegionList"); w.Write((ulong)1);
    Text(w, "region-1"); w.Write((uint)1); w.Write((ulong)4);
    foreach (var (x, y) in new[] { (0f, 0f), (2f, 0f), (2f, 2f), (0f, 2f) }) { w.Write(x); w.Write(y); }
    w.Write((ulong)0); w.Write(0f); Text(w, "缺陷"); w.Write(1f); w.Write((ulong)0);
});
async Task<ConversionResult> Run(string pack, string output, LabelFormats formats = LabelFormats.AqLabel | LabelFormats.LabelMe,
    CancellationToken token = default, MultiPageExportMode mode = MultiPageExportMode.Preserve)
    => await new ConversionService().ConvertAsync(new([pack], Path.Combine(artifacts, output), formats, mode), cancellationToken: token);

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
await Test("JPG原名双页无损回退TIFF并记录全部源页", async () =>
{
    string pack = Pack("双图JPG", z => Base(z, (1, "双图-1.jpg")));
    ReplaceImage(pack, 1, "双图-1.jpg", 2);
    var result = await Run(pack, "双图JPG输出");
    Check(result.Success && result.ConvertedSamples == 1, "多页JPG原名仍然失败");
    var sample = result.Samples.Single();
    Check(Path.GetFileName(sample.ImagePath) == "双图-1.tif", "未保留原主名回退TIFF");
    Check(sample.Pages == 2 && sample.Images.Count == 1 && sample.Images[0].SourcePages.SequenceEqual(new[] { 1, 2 }), "页映射丢失");
    Check(result.Warnings.Any(w => w.Message.Contains("多页 TIFF")), "未明确提示扩展名回退");
    Check(sample.LabelPaths.All(l => Path.GetFileNameWithoutExtension(l) == "双图-1"), "标注与回退图像未同名");
    using var bytes = File.OpenRead(Path.Combine(result.OutputDirectory, sample.ImagePath));
    var decoder = BitmapDecoder.Create(bytes, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
    Check(decoder.Frames.Count == 2, "多页回退丢图");
});
await Test("拆页PNG保留页序像素及每图同名共享标注", async () =>
{
    string pack = Pack("拆图", z => Base(z, (1, "双图-1.jpg")));
    ReplaceImage(pack, 1, "双图-1.jpg", 2);
    using (var zip = ZipFile.Open(pack, ZipArchiveMode.Update))
    { zip.GetEntry($"labels/{hash}/1")!.Delete(); Entry(zip, $"labels/{hash}/1", PolygonLabel()); }
    var result = await Run(pack, "拆图输出", mode: MultiPageExportMode.Split);
    Check(result.Success, "拆分失败");
    var sample = result.Samples.Single();
    Check(sample.Images.Count == 2 && sample.LabelPaths.Count == 4 && sample.Regions == 1, "拆分图像或标注遗漏，或重复统计真值");
    for (int i = 0; i < 2; i++)
    {
        var image = sample.Images[i];
        Check(Path.GetFileName(image.Path) == $"双图-1__page-{i + 1}.png", "生成编号或主名错误");
        Check(image.SourcePages.SequenceEqual(new[] { i + 1 }), "页序错误");
        using var input = File.OpenRead(Path.Combine(result.OutputDirectory, image.Path));
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        byte[] pixels = new byte[4]; decoder.Frames[0].CopyPixels(pixels, 2, 0);
        Check(decoder.Frames.Count == 1 && pixels[0] == i + 10, "页像素混淆");
        string label = sample.LabelPaths.Single(l => l.EndsWith(".json") && Path.GetFileNameWithoutExtension(l) == Path.GetFileNameWithoutExtension(image.Path));
        string labelPath = Path.Combine(result.OutputDirectory, label);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(labelPath));
        Check(doc.RootElement.GetProperty("shapes").GetArrayLength() == 1, "共享真值未复制");
        Check(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(labelPath)!, doc.RootElement.GetProperty("imagePath").GetString()!))
            == Path.GetFullPath(Path.Combine(result.OutputDirectory, image.Path)), "拆页JSON链接错误");
        Check(doc.RootElement.GetProperty("vfpack").GetProperty("pageContext").GetProperty("PageNumber").GetInt32() == i + 1, "标注缺少页上下文");
    }
});
await Test("生成拆页名与真实原名碰撞时隔离全部相关样本", async () =>
{
    string pack = Pack("拆页碰撞", z => Base(z, (1, "样本.jpg"), (2, "样本__page-1.png")));
    ReplaceImage(pack, 1, "样本.jpg", 2);
    var result = await Run(pack, "拆页碰撞输出", mode: MultiPageExportMode.Split);
    Check(result.Success && result.ConvertedSamples == 2, "生成名碰撞导致失败");
    Check(result.Samples.All(s => s.Images.All(im => im.Path.Contains($"sample-{s.SampleId}"))), "碰撞未隔离");
    Check(result.Samples.Sum(s => s.Images.Count) == 3, "碰撞时遗漏图像");
});
await Test("拆页失败回滚整个样本且继续处理后续样本", async () =>
{
    string pack = Pack("拆页回滚", z => Base(z, (1, "双图.jpg"), (2, "正常.png")));
    ReplaceImage(pack, 1, "双图.jpg", 2);
    // Make the second commit collide after planning; the first already committed
    // image must be rolled back without deleting this pre-existing directory.
    string output = Path.Combine(artifacts, "拆页回滚输出");
    var progress = new InlineProgress(update =>
    {
        if (update.Total == 0) Directory.CreateDirectory(Path.Combine(output, "source", "双图__page-2.png"));
    });
    var result = await new ConversionService().ConvertAsync(new([pack], output,
        MultiPageMode: MultiPageExportMode.Split), progress);
    Check(!result.Success && result.ConvertedSamples == 1 && result.Samples[0].SampleId == 2, "回滚后未继续后续样本");
    Check(Directory.Exists(Path.Combine(output, "source", "双图__page-2.png")), "删除了非自身文件夹");
    Check(!File.Exists(Path.Combine(output, "source", "双图__page-1.png")), "留下已提交首图");
    Check(!Directory.EnumerateFiles(Path.Combine(output, "label"), "*双图*", SearchOption.AllDirectories).Any(), "留下孤立标注");
    Check(!Directory.EnumerateFiles(output, "*.partial*", SearchOption.AllDirectories).Any(), "留下临时文件");
});
await Test("任意多页扩展回退规划与浮点拆分格式", () =>
{
    var info = new TransVfpack.Core.ImageMetadata("原图.jpg", 2, 2, new uint[] { 1, 1, 1 }, new[] { 0, 2, 5 }, "fp", false, []);
    foreach (string extension in new[] { ".jpg", ".jpeg", ".png", ".bmp" })
    {
        var plan = ImageOutputPlanner.Plan("原图" + extension, info, MultiPageExportMode.Preserve);
        Check(plan.Single().RelativePath == "原图.tif" && plan[0].SourcePages.Count == 3, "未完整规划回退页");
    }
    var split = ImageOutputPlanner.Plan("原图.jpg", info, MultiPageExportMode.Split);
    Check(split[0].RelativePath.EndsWith("__page-1.png") && split[1].RelativePath.EndsWith("__page-2.png")
        && split[2].RelativePath.EndsWith("__page-3.tif"), "浮点拆分应使用TIFF");
    return Task.CompletedTask;
});
await Test("三页16位拆分保留动态范围和每页值", async () =>
{
    string pack = Pack("三页16位", z => Base(z, (1, "三页.png")));
    using (var zip = ZipFile.Open(pack, ZipArchiveMode.Update))
    {
        zip.GetEntry("image_infos/1")!.Delete(); Entry(zip, "image_infos/1", Info("C:\\三页.png", "fp-1", 3, 1, 2));
        zip.GetEntry("images/1")!.Delete();
        var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.None };
        for (int i = 0; i < 3; i++)
        {
            var pixels = new ushort[] { (ushort)(50000 + i), 65535, 1234, 0 };
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray16, null, pixels, 4)));
        }
        using var data = new MemoryStream(); encoder.Save(data); Entry(zip, "images/1", data.ToArray());
    }
    var result = await Run(pack, "三页16位输出", mode: MultiPageExportMode.Split);
    Check(result.Success && result.Samples[0].Images.Count == 3, "三页拆分失败");
    for (int i = 0; i < 3; i++)
    {
        using var file = File.OpenRead(Path.Combine(result.OutputDirectory, result.Samples[0].Images[i].Path));
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var pixels = new ushort[4]; decoder.Frames[0].CopyPixels(pixels, 4, 0);
        Check(decoder.Frames[0].Format == PixelFormats.Gray16 && pixels[0] == 50000 + i && pixels[1] == 65535, "16位数据被缩成8位或页序错误");
    }
});
await Test("浮点双页拆分实际使用无损TIFF", async () =>
{
    string pack = Pack("浮点双页", z => Base(z, (1, "浮点.jpg")));
    using (var zip = ZipFile.Open(pack, ZipArchiveMode.Update))
    {
        zip.GetEntry("image_infos/1")!.Delete(); Entry(zip, "image_infos/1", Info("C:\\浮点.jpg", "fp-1", 2, 1, 5));
        zip.GetEntry("images/1")!.Delete();
        // Independent 2x2/two-page F32 fixture produced by the official SDK;
        // WIC's encoder itself converts this format to Gray16, so do not use it
        // to generate a supposedly floating-point test input.
        const string floatTiff = "SUkqABgAAAAAAKC/AADJQgAAAD4A0HlEDQD+AAQAAQAAAAIAAAAAAQMAAQAAAAIAAAABAQMAAQAAAAIAAAACAQMAAQAAACAAAAADAQMAAQAAAAEAAAAGAQMAAQAAAAEAAAARAQQAAQAAAAgAAAAVAQMAAQAAAAEAAAAWAQMAAQAAAAIAAAAXAQQAAQAAABAAAAAcAQMAAQAAAAEAAAApAQMAAgAAAAAAAgBTAQMAAQAAAAMAAADKAAAAAAAQwAAAyUIAAAA+ANB5RA0A/gAEAAEAAAACAAAAAAEDAAEAAAACAAAAAQEDAAEAAAACAAAAAgEDAAEAAAAgAAAAAwEDAAEAAAABAAAABgEDAAEAAAABAAAAEQEEAAEAAAC6AAAAFQEDAAEAAAABAAAAFgEDAAEAAAACAAAAFwEEAAEAAAAQAAAAHAEDAAEAAAABAAAAKQEDAAIAAAABAAIAUwEDAAEAAAADAAAAAAAAAA==";
        Entry(zip, "images/1", Convert.FromBase64String(floatTiff));
    }
    var result = await Run(pack, "浮点双页输出", mode: MultiPageExportMode.Split);
    Check(result.Success && result.Samples[0].Images.Count == 2, "浮点拆页失败");
    for (int i = 0; i < 2; i++)
    {
        var image = result.Samples[0].Images[i]; Check(image.Path.EndsWith(".tif"), "浮点页错误保存为PNG");
        using var file = File.OpenRead(Path.Combine(result.OutputDirectory, image.Path));
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var pixels = new float[4]; decoder.Frames[0].CopyPixels(pixels, 8, 0);
        Check(decoder.Frames[0].Format == PixelFormats.Gray32Float && pixels[0] == -1.25f - i && pixels[3] == 999.25f, "浮点精度丢失");
    }
});
await Test("单页JPG原名PNG存储无损回退且标签链接一致", async () =>
{
    string pack = Pack("单页JPG回退", z => Base(z, (1, "行李箱照片.jpg")));
    var result = await Run(pack, "单页JPG回退输出");
    Check(result.Success && result.ConvertedSamples == 1, "JPG原名PNG存储仍失败");
    var sample = result.Samples.Single();
    Check(Path.GetFileName(sample.ImagePath) == "行李箱照片.png", "未按实际编码回退PNG");
    Check(sample.OriginalPath.EndsWith("行李箱照片.jpg") && sample.LabelPaths.All(l => Path.GetFileNameWithoutExtension(l) == "行李箱照片"), "原名记录或标签主名改变");
    using var zip = ZipFile.OpenRead(pack);
    using var input = zip.GetEntry("images/1")!.Open(); using var data = new MemoryStream(); input.CopyTo(data);
    Check(File.ReadAllBytes(Path.Combine(result.OutputDirectory, sample.ImagePath)).AsSpan().SequenceEqual(data.ToArray()), "包内PNG字节不一致");
    string label = Path.Combine(result.OutputDirectory, sample.LabelPaths.Single(p => p.EndsWith(".json")));
    using var doc = JsonDocument.Parse(File.ReadAllBytes(label));
    Check(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(label)!, doc.RootElement.GetProperty("imagePath").GetString()!))
        == Path.GetFullPath(Path.Combine(result.OutputDirectory, sample.ImagePath)), "回退后的LabelMe图像链接错误");
    Check(result.Warnings.Any(w => w.Message.Contains("JPEG 再压缩")), "未提示无损回退");
});
await Test("JPG容器原样保留且单页回退不覆盖同主名", async () =>
{
    var info = new TransVfpack.Core.ImageMetadata("a.jpeg", 2, 2, new uint[] { 1 }, new[] { 0 }, "fp", false, []);
    Check(ImageOutputPlanner.Plan("a.jpeg", info, MultiPageExportMode.Preserve, ".jpg").Single().RelativePath == "a.jpeg", "真正JPEG错误改名");
    Check(ImageOutputPlanner.EncodedExtension(new byte[] { 255, 216, 255, 224 }) == ".jpg", "JPEG魔数误判");
    string pack = Pack("单页回退碰撞", z => Base(z, (1, "同图.jpg"), (2, "同图.png")));
    var result = await Run(pack, "单页回退碰撞输出");
    Check(result.Success && result.ConvertedSamples == 2, "单页回退名碰撞失败");
    Check(result.Samples.All(s => s.ImagePath.Contains($"sample-{s.SampleId}") && s.ImagePath.EndsWith("同图.png")), "单页回退未隔离");
});
string Dataset(string name)
{
    string root = Path.Combine(artifacts, name);
    Directory.CreateDirectory(Path.Combine(root, "source")); Directory.CreateDirectory(Path.Combine(root, "label"));
    return root;
}
byte[] DatasetAqLabel(string name = "缺陷")
{
    var image = new TransVfpack.Core.ImageMetadata("样本.aqimg", 2, 2, new uint[] { 1 }, new[] { 0 }, "", false, []);
    var region = new LabelRegion("id", new Vertex[] { new(0, 0), new(2, 0), new(2, 2), new(0, 2) }, [], 0, name, 0.5f, new Dictionary<string, string>());
    return LabelWriters.AqLabel(image, "Segmentation", new[] { new LabelColumn("segment/truth", "visionflow::props::PolygonRegionList", new[] { region }) });
}
byte[] ExistingLabel(string image = "../source/已有.png") => JsonSerializer.SerializeToUtf8Bytes(new
{
    version = "5.5.0", shapes = Array.Empty<object>(), imageWidth = 2, imageHeight = 2,
    imagePath = image, imageData = (string?)null, flags = new Dictionary<string, bool>(), note = "保留自定义字段"
});
await Test("目录混合AQIMG/AQLABEL解析及已有PNG/JSON字节复制", async () =>
{
    string root = Dataset("混合目录");
    var aq = new ProtoWriter(); aq.Bytes(1, Png(10)); aq.Bytes(1, Png(11));
    File.WriteAllBytes(Path.Combine(root, "source", "双图.aqimg"), aq.ToArray());
    File.WriteAllBytes(Path.Combine(root, "label", "双图.aqlabel"), DatasetAqLabel());
    byte[] png = Png(88), json = ExistingLabel();
    File.WriteAllBytes(Path.Combine(root, "source", "已有.png"), png);
    File.WriteAllBytes(Path.Combine(root, "label", "已有.json"), json);
    var result = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "混合目录输出")));
    Check(result.Success && result.ConvertedSamples == 2 && result.Samples.Sum(s => s.Images.Count) == 3, "混合目录转换失败");
    Check(File.ReadAllBytes(Path.Combine(result.OutputDirectory, "source", "已有.png")).SequenceEqual(png), "标准图片未原样复制");
    Check(File.ReadAllBytes(Path.Combine(result.OutputDirectory, "label", "已有.json")).SequenceEqual(json), "原有LabelMe被无谓修改");
    for (int i = 1; i <= 2; i++)
    {
        string label = Path.Combine(result.OutputDirectory, "label", $"双图__page-{i}.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(label));
        Check(doc.RootElement.GetProperty("shapes").GetArrayLength() == 1, "AQLABEL真值未导出");
        string path = doc.RootElement.GetProperty("imagePath").GetString()!;
        Check(File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(label)!, path))), "图像链接不正确");
    }
});
await Test("目录单页AQIMG保持主名且坏标注不输出孤图", async () =>
{
    string root = Dataset("目录错误隔离");
    var aq = new ProtoWriter(); aq.Bytes(1, Png(24));
    File.WriteAllBytes(Path.Combine(root, "source", "单页.aqimg"), aq.ToArray());
    File.WriteAllBytes(Path.Combine(root, "label", "单页.aqlabel"), DatasetAqLabel());
    File.WriteAllBytes(Path.Combine(root, "source", "损坏.png"), Png(1));
    File.WriteAllBytes(Path.Combine(root, "label", "损坏.aqlabel"), [0xff]);
    var result = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "目录错误隔离输出")));
    Check(!result.Success && result.ConvertedSamples == 1 && result.Errors.Count == 1, "错误隔离失败");
    Check(File.Exists(Path.Combine(result.OutputDirectory, "source", "单页.png")), "单页主名改变");
    Check(!File.Exists(Path.Combine(result.OutputDirectory, "source", "损坏.png")), "坏标注留下孤图");
});
await Test("目录缺失配对与生成页名冲突明确报告", async () =>
{
    string root = Dataset("目录歧义");
    var aq = new ProtoWriter(); aq.Bytes(1, Png(1)); aq.Bytes(1, Png(2));
    File.WriteAllBytes(Path.Combine(root, "source", "图.aqimg"), aq.ToArray());
    File.WriteAllBytes(Path.Combine(root, "label", "图.aqlabel"), DatasetAqLabel());
    File.WriteAllBytes(Path.Combine(root, "source", "图__page-1.png"), Png(1));
    File.WriteAllBytes(Path.Combine(root, "label", "图__page-1.json"), ExistingLabel("../source/图__page-1.png"));
    File.WriteAllBytes(Path.Combine(root, "source", "无标注.png"), Png(1));
    File.WriteAllBytes(Path.Combine(root, "label", "无图.aqlabel"), DatasetAqLabel());
    var result = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "目录歧义输出")));
    Check(!result.Success && result.ConvertedSamples == 0 && result.Errors.Count >= 4, "缺失或冲突被忽略");
    Check(!Directory.EnumerateFiles(Path.Combine(result.OutputDirectory, "source"), "*", SearchOption.AllDirectories).Any(), "冲突仍输出了图像");
});
await Test("目录递归工具标注和链接必要修正", async () =>
{
    string root = Dataset("目录递归");
    Directory.CreateDirectory(Path.Combine(root, "source", "子目录"));
    Directory.CreateDirectory(Path.Combine(root, "label", "tool-01", "子目录"));
    File.WriteAllBytes(Path.Combine(root, "source", "子目录", "图.png"), Png(1));
    File.WriteAllBytes(Path.Combine(root, "label", "tool-01", "子目录", "图.json"), ExistingLabel("C:/旧电脑/图.png"));
    var result = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "目录递归输出")));
    Check(result.Success, "递归工具目录配对失败");
    string jsonPath = Path.Combine(result.OutputDirectory, "label", "tool-01", "子目录", "图.json");
    using var doc = JsonDocument.Parse(File.ReadAllBytes(jsonPath));
    Check(doc.RootElement.GetProperty("note").GetString() == "保留自定义字段", "丢失已有JSON扩展");
    Check(File.Exists(Path.Combine(Path.GetDirectoryName(jsonPath)!, doc.RootElement.GetProperty("imagePath").GetString()!)), "未修正旧路径");
});
await Test("目录转换拒绝输入内输出和覆盖目录", async () =>
{
    string root = Dataset("目录边界");
    try { await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(root, "out"))); throw new Exception("允许输出输入子目录"); }
    catch (IOException) { }
    try { await new ConversionService().ConvertDatasetAsync(new(root, root)); throw new Exception("允许原地覆盖"); }
    catch (IOException) { }
});
await Test("protobuf截断边界与AQLABEL负样本", () =>
{
    foreach (byte[] bytes in new[] { new byte[] { 0 }, new byte[] { 10, 255 }, new byte[] { 10, 2, 1 } })
    {
        try { AqFormatReader.ReadImages(bytes); throw new Exception("未拒绝AQIMG损坏"); } catch (InvalidDataException) { }
    }
    var im = new TransVfpack.Core.ImageMetadata("x", 2, 2, new uint[] { 1 }, new[] { 0 }, "", false, []);
    var empty = AqFormatReader.ReadLabel(LabelWriters.AqLabel(im, "Segmentation", []));
    Check(empty.Width == 2 && empty.Height == 2 && empty.Columns.Sum(c => c.Regions.Count) == 0, "空真值读取失败");
    return Task.CompletedTask;
});
await Test("目录AQIMG配已有JSON拆页时保留标注且解除旧嵌入图", async () =>
{
    string root = Dataset("AQIMG配JSON");
    var aq = new ProtoWriter(); aq.Bytes(1, Png(5)); aq.Bytes(1, Png(6));
    File.WriteAllBytes(Path.Combine(root, "source", "混合.aqimg"), aq.ToArray());
    File.WriteAllBytes(Path.Combine(root, "label", "混合.json"), ExistingLabel("../source/混合.aqimg"));
    var result = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "AQIMG配JSON输出")));
    Check(result.Success && result.Samples[0].LabelPaths.Count == 2, "已有JSON配AQIMG未完整拆分");
    foreach (string label in result.Samples[0].LabelPaths)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.OutputDirectory, label)));
        Check(doc.RootElement.GetProperty("note").GetString() == "保留自定义字段", "拆页丢标注字段");
        Check(doc.RootElement.GetProperty("frameportSource").GetProperty("sourcePageCount").GetInt32() == 2, "未保留页关系");
    }
});
await Test("AQLABEL孔洞特殊区域分类及定位解析", () =>
{
    var info = new TransVfpack.Core.ImageMetadata("x", 20, 20, new uint[] { 1 }, new[] { 0 }, "", false, []);
    var outer = new Vertex[] { new(0, 0), new(20, 0), new(20, 20), new(0, 20) };
    var holes = new IReadOnlyList<Vertex>[] { new Vertex[] { new(2, 2), new(2, 4), new(4, 4), new(4, 2) } };
    var region = new LabelRegion("r", outer, holes, 0, "洞", 0.5f, new Dictionary<string, string>());
    var mask = region with { Name = "VFLOW:Without-Training" };
    var parsed = AqFormatReader.ReadLabel(LabelWriters.AqLabel(info, "Segmentation",
        new[] { new LabelColumn("t/truth", "type", new[] { region }), new LabelColumn("t/mask", "type", new[] { mask }) }));
    var truth = parsed.Columns.Single(c => c.Name.EndsWith("/truth")).Regions.Single();
    Check(truth.Name == "洞" && truth.Outer.SequenceEqual(outer) && truth.Holes[0].SequenceEqual(holes[0]), "AQLABEL孔洞或绕向丢失");
    Check(parsed.Columns.Single(c => c.Name.EndsWith("/mask")).Regions.Single().Name == "VFLOW:Without-Training", "特殊区域丢失");
    var classification = new ProtoWriter(); classification.Int(1, 3);
    classification.Message(2, s => { s.Float(1, 20); s.Float(2, 20); }); classification.Text(3, "合格");
    Check(AqFormatReader.ReadLabel(classification.ToArray()).ImageFlags["合格"], "分类图像标签丢失");
    var location = new ProtoWriter(); location.Int(1, 4);
    location.Message(2, s => { s.Float(1, 20); s.Float(2, 20); });
    location.Message(5, r => r.Message(4, k =>
    {
        k.Message(1, p => { p.Float(1, 10); p.Float(2, 10); }); k.Text(2, "定位");
        k.Float(3, 0.9f); k.Float(4, 90); k.Float(6, 6); k.Float(7, 4);
    }));
    var loc = AqFormatReader.ReadLabel(location.ToArray()).Columns.Single(c => c.Name.EndsWith("/truth")).Regions.Single();
    Check(loc.Name == "定位" && loc.Outer.Count == 4, "定位关键点未还原矩形");
    return Task.CompletedTask;
});
await Test("目录预取消与竞争标注不伪造成功", async () =>
{
    string root = Dataset("目录取消");
    File.WriteAllBytes(Path.Combine(root, "source", "图.png"), Png(1));
    File.WriteAllBytes(Path.Combine(root, "label", "图.aqlabel"), DatasetAqLabel());
    File.WriteAllBytes(Path.Combine(root, "label", "图.json"), ExistingLabel("../source/图.png"));
    var ambiguous = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "目录竞争输出")));
    Check(!ambiguous.Success && ambiguous.ConvertedSamples == 0 && ambiguous.Errors.Count > 0, "竞争标注被猜测选择");
    using var cancel = new CancellationTokenSource(); cancel.Cancel();
    var cancelled = await new ConversionService().ConvertDatasetAsync(new(root, Path.Combine(artifacts, "目录取消输出")), cancellationToken: cancel.Token);
    Check(cancelled.Cancelled && !cancelled.Success && File.Exists(Path.Combine(cancelled.OutputDirectory, "report.json")), "目录取消未记录");
});
Console.WriteLine($"{passed}/{total} passed. Artifacts: {artifacts}");

sealed class InlineProgress(Action<ConversionProgress> report) : IProgress<ConversionProgress>
{
    public void Report(ConversionProgress value) => report(value);
}
