# 帧舟 VFPack · FramePort

将 VisionFlow / AIDI 的 `.vfpack` 转换为原始图像与标注；也可直接将含 `source`、`label` 的数据集目录转为 LabelMe，自动解析 AQIMG / AQLABEL，支持中文路径和混合格式。

## 安装与启动

适用于 **Windows 10 / 11 64 位**，运行不需要安装 Python、AIDI SDK 或 .NET。

- **便携版**：解压整个 ZIP，双击 `FramePort.exe`。不要只复制 EXE。
- **安装版**：运行 `FramePort-1.1.0-win-x64-setup.exe`。已有安装会直接显示原目录和“在原目录更新”按钮，无需卸载或重新选位置；更新前关闭软件。首次安装默认到 `D:\yang.xie\software\FramePort`。

## 使用

1. 添加一个或多个 `.vfpack`，也可以选择目录或拖放文件。
2. 选择一个**新的空输出目录**，避免覆盖已有数据。
3. 选择 **AQLABEL**、**LabelMe** 或**两种格式**。
4. 双图/多图默认完整保存；若希望每页单独查看，勾选“多图按页拆分”。
5. 点击“开始转换”，完成后查看输出及转换报告。

```text
输出目录/
├─ source/
│  └─ 原始图像名.tif
├─ label/
│  ├─ 原始图像名.aqlabel
│  └─ 原始图像名.json
├─ report.json
└─ 转换报告.txt
```

- 对受支持的图像，保留原主文件名、尺寸、位深和全部图像页。单页通常按原扩展名恢复；原名 JPG 但包内为 PNG/TIFF 时，按实际编码无损导出 `.png` / `.tif`，不重新有损压缩。多页遇到不能容纳全部页的原扩展名时，无损保存为同主名 `.tif`。格式调整会在报告中说明。
- 标注与图像的**主文件名一致**。多包、重名样本或多工具会使用子目录隔离，不擅自改名或覆盖。具体对应关系见 `report.json`。
- AQLABEL 是可供 AIDI / VisionFlow 使用的二进制标注；LabelMe 是 JSON，使用相对路径关联 `source` 中的图像，请保持两目录的相对位置。
- 常规标注来自 `truth`；训练/测试区域不当作缺陷。其他列、稳定区域 ID、训练标签等保存在扩展信息中。

## source / label 目录转 LabelMe

1. 在输入区选择 **“source + label → LabelMe”**。
2. 选择数据集根目录（下面必须同时有 `source` 和 `label`），再选独立的新空输出目录。
3. 点击开始转换，目标固定为 LabelMe，不需要先打成 VFPack。

```text
输入/                          输出/
├─ source/                     ├─ source/
│  ├─ 双图.aqimg               │  ├─ 双图__page-1.png
│  └─ 已有.jpg                 │  ├─ 双图__page-2.png
└─ label/                      │  └─ 已有.jpg
   ├─ 双图.aqlabel             └─ label/
   └─ 已有.json                   ├─ 双图__page-1.json
                                  ├─ 双图__page-2.json
                                  └─ 已有.json
```

- `source` 中的 AQIMG 按保存顺序解析全部页，单页保留主名，多页加 `__page-N`；无损保存为 PNG（浮点灰度页为 TIFF）。
- 已经是 PNG / JPG / BMP / TIFF 的图像保持文件名与原始字节复制，不重新压缩。普通多页 TIFF 也原样复制，不在此目录模式自动拆页。
- `label` 中 AQLABEL 转成同主名 LabelMe JSON，保留类别、分数、孔洞和特殊区域，原始 AQLABEL 字节保存在 JSON 扩展信息中；分类标签使用图像级 flags。
- 已有 LabelMe JSON 若相对图片路径仍正确则原字节复制；若旧路径失效或 AQIMG 拆页，则仅修正图像关联并保留标注内容。拆页标注是原样本共享标注的副本。
- 递归保留子目录结构。按相同相对路径与主名配对，支持独立工具标注子目录；缺图、缺标注、竞争标注、生成文件名冲突或损坏数据会明确报错，不覆盖、不伪造空标注。
- 输入与输出不能相同或互相包含。不会原地改动数据；完整对应关系仍在 `report.json`。

## 双图 / 多图导出

- **默认完整保存**：例如原记录为 `样本-1.jpg`、包内有两页，输出 `source/样本-1.tif`，配套 `label/样本-1.aqlabel` / `.json`；TIFF 内保留两页及原顺序。原名本就是多页 TIFF / AQIMG 时继续使用原名。
- **勾选按页拆分**：输出 `样本-1__page-1.png`、`样本-1__page-2.png`，每张配同主名的标注；浮点页使用 TIFF。编号从 1 开始，是本软件生成的页号，不是已确认的 AIDI 自动配组规则。
- 拆分不会裁剪、配准或改变坐标。各页标注来自**原样本的一份共享标注**；并非恢复了每页独立真值。`report.json` 的 `Images` / `SourcePages` 记录完整对应关系，原始文件路径仍保留。
- SDK 可能只保存第一张原图的路径，无法可靠恢复后续页的原始文件名；不能把生成编号当作真实原名。

## 当前图像兼容范围

以下为 Windows 10 x64 上对当前 1.0.2 的实际核验范围，不代表所有编码变体都已覆盖：

| 图像类型 | 当前状态 |
| --- | --- |
| PNG，8/16 位，灰度、RGB、RGBA | 已通过测试 |
| JPG/JPEG，8 位灰度或 RGB，包内仍为 JPEG | 已通过测试，直接保留包内编码 |
| 原名 JPG、包内已改存 PNG/TIFF | 同主名按实际编码无损导出 PNG/TIFF，保留原始路径记录 |
| BMP，8 位 RGB | 已通过测试 |
| BMP，灰度调色板、部分 32 位/透明度编码 | 兼容不完整，可能报像素格式不符；不能视为全面支持 BMP |
| TIFF，8/16 位灰度、RGB、RGBA | 已通过单页及部分多页测试 |
| TIFF，32 位浮点灰度 | 已通过单页、双页测试 |
| TIFF，32 位浮点 RGB/RGBA | 当前不完整支持 |
| 多页 TIFF / `.aqimg`，两页灰度、两页彩色、四页灰度 | 已通过相应测试，保持页顺序 |
| 原名 PNG/JPG/BMP、包内含多张图像页 | 默认同主名无损回退为多页 TIFF；也可按页拆分 PNG / 浮点 TIFF |

这里的 RGB 三通道与“双图/多图”不是同一个概念：RGB 是一页内的颜色分量，双图通常是两页独立图像。软件不声称生成的 `__page-N` 文件符合某个 AIDI 界面的自动配组规则。当前并非完整支持 SDK 的所有图像组合，上表中的 BMP、浮点彩色 TIFF 等限制仍然存在。

## 必要说明

- 支持参考 SDK 的 **VFPack v1**。缺图、数据损坏、未知版本或无法无损恢复的图像格式会明确报告，不会静默转成空标注或显示全部成功。
- “原始”指包内保存的图像像素。若打包前已有压缩或预处理，不能恢复当时已丢失的信息、原文件字节或全部相机元数据。
- AQLABEL 保留多边形孔洞。LabelMe 的普通多边形没有原生孔洞字段，因此带孔区域会拆成共享 `group_id` 的多边形片段，原始内外轮廓仍保存在扩展信息中；片段数可能多于原始区域数。
- 受支持的多页图像完整保存在一个 TIFF / `.aqimg` 文件中；LabelMe 对多页 TIFF 的显示能力取决于其版本，通常只显示第一页，标准 LabelMe 不保证可打开 `.aqimg`。生成 JSON 不等于 LabelMe 已支持相应图像容器。
- 取消时保留已完成的配对样本，未完成样本不留下半成品。再次转换请选择另一个空目录。
- 软件离线工作，不上传图像或标注。程序尚未做商业代码签名，Windows 可能提示未知发布者。

## 命令行（可选）

便携目录同时提供 `FramePort.Cli.exe`：

```bat
FramePort.Cli.exe convert "D:\中文数据\1.vfpack" "D:\转换结果" both preserve
FramePort.Cli.exe convert "D:\中文数据\双图.vfpack" "D:\拆分结果" both split
FramePort.Cli.exe dataset "D:\数据集（含source和label）" "D:\LabelMe输出"
```

公开接口：

```csharp
var service = new ConversionService();
var result = await service.ConvertDatasetAsync(
    new DatasetConversionOptions(inputDirectory, outputDirectory), progress, cancellationToken);

var pages = AqFormatReader.ReadImages(File.ReadAllBytes("sample.aqimg")); // 按顺序返回各页编码字节
var label = AqFormatReader.ReadLabel(File.ReadAllBytes("sample.aqlabel")); // 尺寸、类别、区域等
```

目录转换返回与 VFPack 转换相同的结果报告模型，解析接口位于 `TransVfpack.Core`。
输入也可以是目录（递归查找）。格式参数为 `aqlabel`、`labelme` 或 `both`；末尾 `preserve`（默认）完整保存，`split` 按页拆分。成功返回 0，存在错误返回 1，取消返回 3。
