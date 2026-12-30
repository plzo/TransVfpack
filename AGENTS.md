# 项目协作说明

## 范围与约定
- 本项目为Windows桌面数据转换工具：VFPack→图像+AQLABEL/LabelMe，以及source/label目录中AQIMG/AQLABEL或普通图片/JSON→LabelMe。
- 参考 SDK：`D:/yang.xie/workspace/aidi-sdk-root/v6-update-det/aidi-sdk`。跨仓库读取前先遵从该仓库的 `AGENTS.md`；参考 SDK 和用户测试数据保持只读。
- 支持中文路径，保留原始图像文件名，图像和标注按同名主文件名配对；不允许静默丢弃记录或覆盖同名数据。
- 正式源码、必要测试与文档纳入版本管理准备；不自动初始化 Git、提交或推送。
- 临时实验放 `.agent-artifacts/`；依赖环境、构建缓存和发布包放 `local-only/`，两者均需 Git 忽略。
- 交付便携版与Windows安装版，各自独立一键打包脚本。新安装默认`D:\yang.xie\software\FramePort`；1.0.2检测到已有用户级登记安装时直接显示原路径和“在原目录更新”，跳过位置选择（兼容1.0.0/1.0.1安装目录）。升级前关闭软件，执行仍由用户确认，不自动改本机登记。

## 架构与格式约束
- .NET 9 / WPF，无第三方 NuGet 依赖。`src/TransVfpack.Core` 负责容器、cereal、标注和图像；`App` 为桌面 UI；`Cli` 为命令行；`Installer` 为用户级离线安装向导。
- 核心入口 `ConversionService.ConvertAsync`。`Converter.cs` 先索引包内样本及全部图像/标注条目，检查孤立数据和同主名碰撞，再逐样本暂存输出并成对提交；不允许输出到非空目录。
- 支持 `pack_version=1`、cereal `ImageInfo` v1/v2、`Label`/`LabelRegion` v1。每个 entry 为独立 PortableBinary archive；首字节指示端序、size tag 为 uint64、每个类型首次写 uint32 版本（Tags 首次为0），必须消费至 EOF。遇到未知版本明确报错。
- 列路径为 `labels/<URL-safe Base64(MD5(UTF8(column)))>/<sample-id>`，保留 `=`；MD5 仅用于兼容官方列路径命名，不用于安全认证。
- AQLABEL 按参考 SDK `visionflow/compatible/aqlabel.proto` 写二进制 protobuf，外/内环反序，以匹配官方 reader 的 reverse；angle 从 SDK 弧度转为 AQLABEL 反向角度。truth→regions，特殊掩码→masks/hardcases。`tagged_polygons` 是训练/测试视图元数据，不是缺陷。缺失列通过 `Present=false` 与空列区分。
- LabelMe 原生 polygon 不支持孔洞：带孔多边形按顶点 Y 分层拆成同组梯形，保留几何面积与原始轮廓扩展数据，不能把内环当第二个前景区域；不要使用带孔无关的像素化近似冒充无损矢量。
- WIC 解码/编码，保留位深和页数，重编码后再次解码逐像素比较。不支持的格式明确失败，不能用PNG字节伪装JPEG/TIFF。单页原名为JPG/JPEG/JPE/JFIF时，扫描阶段仅读取8字节编码魔数；包内PNG则同主名输出.png，包内BMP/TIFF则无损.tif，真正JPEG保留原扩展名和字节。不重新有损压缩，原路径和格式回退通知写入报告，最终名规划仍先于碰撞检查。
- 多包使用 `pack-NNN` 子目录，多工具标注使用 `tool-NN` 子目录。`ImageOutputPlanner`先规划最终图名再按主名（忽略大小写和扩展名）检查碰撞，包括TIFF回退和生成的拆页名，相关样本统一使用`sample-ID`隔离；不能只对原名查重。
- 多页默认`Preserve`：原扩展名为tif/tiff/aqimg保留，否则同主名回退.tif并报告；显式`Split`输出`原主名__page-N.png`（F32灰度页.tif），1起始源页号，不作为AIDI官方配组规范。UI勾选“多图按页拆分”，CLI末参`preserve|split`。每个拆页图配同名标注，内容是样本共享坐标标注副本，绝不声称独立页真值或恢复了未知页原名。
- `ConvertedSample.Images`记录全部输出的`Path/SourcePages/Sha256`，`Pages`是输入源页数，旧`ImagePath/Sha256`仅首输出兼容字段；标签`vfpack.pageContext`说明页号及源页数。拆分多个图仍按一个样本统计，所有页/标签一起暂存、一起提交，任一失败回滚该样本全部已写文件。
- WIC TIFF编码器会把Gray32Float自动量化为Gray16；`ImageExporter`对F32灰度重编码使用基线无压缩TIFF写入器，保留IEEE浮点位模式，再独立重读比像素。不能用WIC编码生成“浮点输入”测试后误判源数据已丢精度。
- 安装器先校验内置SHA256索引再放置；首次安装仅新目录。升级仅允许当前HKCU登记目录+有效旧manifest，按旧hash检查待替换旧文件，先备份所有目标再替换、失败回滚本次已写文件，不删除用户数据和旧多余文件；登记失败明确报告“文件已升级但登记未完成”，不伪称回滚。新manifest保存Uninstaller hash；1.0.0缺此项时仅在已登记有效安装内快照备份兼容。卸载只删当前内置索引/清单匹配且未修改的程序文件，保留用户数据和正在运行的Uninstall.exe。

- 目录接口`ConversionService.ConvertDatasetAsync(DatasetConversionOptions, progress, token)`接受同时含`source`/`label`的根目录，输出固定LabelMe；CLI `dataset <input> <output>`，UI新增source+label模式。标准图像保留原字节，AQIMG逐页解析并生成无损PNG/F32灰度TIFF，单页不加后缀，多页`__page-N`。
- `AqFormatReader.ReadImages(byte[])` / `ReadLabel(byte[])`为公开独立解析接口，返回有序页编码及`AqLabelData`；按官方protobuf读取，不引入SDK运行依赖，拒绝截断/非法varint/无效尺寸，不静默跳损坏区域。AQLABEL反转各环匹配SDK绕向；真值、特殊区域、分类flags和定位关键点分别处理，完整原字节保存在JSON扩展，未知扩展不冒充已转换几何。已有LabelMe链接可用则原字节复制，否则只修正imagePath；AQIMG拆分时解除旧嵌入图并保留原JSON到扩展。
- 目录配对按相对路径+主名；标注工具子目录可用唯一后缀匹配。竞争标注、缺图/缺标注、source同主名、多页生成名冲突均明确报错，不能自动覆盖或猜取其一。递归保留目录；拒绝重解析点和输入/输出互相包含。按样本一起暂存提交，失败无孤立输出；全部文件扫描错误写报告。

## 构建与维护
- 构建机：.NET SDK 9（本机验证 9.0.308），Windows x64。运行交付包不需要 SDK、Python 或用户机器额外环境。
- 构建/测试：`dotnet build src/TransVfpack.App -c Release`；`dotnet run --project tests/TransVfpack.Tests -c Release -- <全新临时目录>`。回归为无测试框架依赖的可执行测试，非 `dotnet test`。
- 两类一键脚本：根目录 `build-portable.cmd`、`build-installer.cmd`，调用对应 `scripts/Build-*.ps1`；可以直接 `powershell -NoProfile -File scripts/Build-Portable.ps1` / `Build-Installer.ps1`。不修改 PowerShell 执行策略。
- 脚本固定 runtime 9.0.11，严格离线 restore（仅 local-only 下空源），先复用构建机现有 NuGet 缓存到 `local-only/nuget/packages`；需 `microsoft.netcore.app.runtime.win-x64`、`microsoft.windowsdesktop.app.runtime.win-x64`、`microsoft.aspnetcore.app.runtime.win-x64`、`microsoft.net.illink.tasks` 的9.0.11缓存，缺少则提示而不联网。WPF restore 也会索要 ASP.NET runtime 包。首次换构建机须预备 SDK 与这些缓存；此要求不适用于成品使用者。
- 所有 bin/obj、NuGet缓存、staging、发布包均在`local-only`。脚本从`Directory.Build.props`读取统一x.y.z版本，便携目录/ZIP与安装EXE位于`local-only/release`；会替换同版本已生成发布产物，不操作用户转换数据。当前版本1.1.0。
- App 支持传入 vfpack 路径预填输入列表；`--smoke-test <全新PNG路径>` 渲染实际窗口后退出。安装器支持同名冒烟参数，仅截图，不安装。
- 可选 SDK 互操作回归：`python -I scripts/verify_sdk_interop.py <用户测试vfpack> <双格式转换输出>`；仅验证指定的16样本3072×3072 Gray16分割数据，需要构建机已有官方 visionflow、OpenCV、NumPy，不属于交付依赖。
- 图像格式审计：`python -I scripts/verify_image_formats.py <全新临时目录> <FramePort.Cli.exe绝对或相对路径>`，通过构建机现有官方SDK生成合成vfpack并审计实际指定EXE，不改用户数据。需visionflow、NumPy；结果分为SDK生成失败、转换未支持、成功且逐页字节验证、像素/关联验证失败。只要存在未支持样本返回1、已转换样本独立验证失败返回2，不能把非零退出掩盖为全兼容。

## 图像兼容边界与双图规则
- 2026-12-29 Windows 10 x64、SDK 0.12.1合成格式审计：1.0.0为25/36通过，1.0.1为28/36，1.0.2补齐单页JPG记录/PNG编码无损回退后29/36通过；通过样本经官方SDK逐页验证颜色分量/位深/像素一致。余7个未转换中1个是SDK BMP编码丢alpha而声明4通道/实际3通道的主动不一致输入，其余6个是兼容缺口，不宣称全SDK格式均支持。
- 已覆盖：PNG U8/U16的1/3/4颜色分量、原编码JPEG U8灰度/RGB、BMP U8 RGB、TIFF U8/U16灰度/RGB/RGBA、TIFF F32灰度、两页灰度/两页彩色/四页灰度TIFF、两页Gray8/Gray16/彩色AQIMG。不是仅TIFF，也不是所有SDK格式均已支持。
- 明确缺口：灰度调色板BMP(Indexed8)、部分32位BMP(Bgr32/Bgra32差异)、PNG→灰度/透明度BMP的像素格式归一、TIFF F32彩色（RGB LogLuv解码与RGBA格式）。单页JPG记录/包内PNG现按真实编码无损回退，多页原名PNG/JPG/BMP无损TIFF回退或显式拆分。仅按WPF PixelFormat全等会误拒绝部分等价编码，今后修改须以语义像素回归。
- SDK参考版本`fddc3d217`：`visionflow/image/image.cpp::dump`只允许每页1/3/4颜色分量，支持U8/U16/F32，多页或F32存TIFF、单页U16存PNG；“双通道”两图通常是pages=2，不是单页CV_2C。`visionflow/helpers/input_helper.cpp:189-219`按显式路径列表读取，RawImageInfo只记`image_files[0]`，不能保证恢复后续图像的原始文件名。
- AIDI Vision参考仓库`D:/yang.xie/workspace/aidi_vision_v2-root/aidi_vision_v2`、版本`f06af3be`，只读核验：`libaidi_vision/core/aidi_image.cpp:400-444,477-498`没有编号自动配组，`from_files`保持传入列表顺序；`.aqimg`按protobuf repeated bytes顺序装多visual，其他文件只一次imread，不能保证旧版训练端读全TIFF多页。`train/task_info.cpp:191-215`按数字task key对应source/<key>.<format>与label/<key>.aqlabel。未证实任何GUI的`_0/_1`或`_1/_2`导入规则，不能凭猜测硬编码为官方规范。
- AQIMG原名完整导出可保留所有页，但标准LabelMe不保证打开AQIMG，多页TIFF通常只显示第一页；需要查看各页时使用显式Split及其每图JSON。生成`__page-N`只为本工具页对应关系，未承诺旧AIDI GUI自动组图兼容。
- `scripts/verify_multi_page_interop.py <输入vfpack> <双格式输出>`用官方SDK只读逐样本检查全页像素、页序、报告映射、SHA256、图名/标签同名、LabelMe相对链接和AQLABEL几何（含特殊区域）。支持任意样本数/工具，不根据生成的随机区域ID比较。可选`--report <新路径>`拒绝覆盖；依赖只在验证机，不进交付包。

## 验证与文档
- 用户测试数据位于 `D:/yang.xie/data/tmp`，只读访问，转换结果写到项目临时目录，不改动输入。
- 2026-12-29 Windows 10 x64：正式回归扩展为16项通过，包含JPG原名双页回退、拆分PNG像素/同名标签、生成名碰撞隔离、部分提交回滚后继续、16位三页和F32双页无损；原16样本/39区域/3孔的官方SDK回归仍通过。用户tmp2双图包为11样本，每样本2张512×512 BGR U8，旧版0/11失败；修复后Preserve/Split均11/11成功，22源页逐像素和共享标注核验通过。真实UI两种模式通过自动化按钮执行；截图渲染检查未发现新增选项溢出。未因此宣称其他AIDI GUI自动组图已通过。
- 1.0.2正式回归18项通过，新增单页JPG记录/PNG存储字节不变、标签链接及同主名隔离；行李箱Detection包64/64由最终便携发布版转换并通过官方SDK全图像素/标签核验。安装包已构建并实际启动，读取当前1.0.1登记后展示原目录更新界面；未点击更新、不写本机登记。原双图数据目录若被用户整理移走，复测应明确输入不可用，不将文件不存在记为转换退化。
- 1.1.0正式回归27项通过，新增混合AQIMG/AQLABEL/PNG/JSON、完整复制、坏标注回滚、缺失/竞争配对、生成名碰撞、子目录工具配对、输入输出边界、取消、分类/定位/孔洞等。真实735张PNG+AQLABEL目录转换735/735成功且所有PNG原字节相等；真实混合10样本（双页AQIMG、8个现有AQLABEL、一个已有JSON）输出11张图，独立SDK核验几何/孔洞/页像素和已有文件复制。最终便携CLI混合回归及桌面目录模式实际操作通过，两类包生成。未将全部735个标注的独立几何比对说成已完成，SDK独立几何核验覆盖混合样本。
- 1.0.1双图完整/拆分模式及旧单图回归均通过；安装器编译与窗口冒烟不等于真实升级执行。未执行真实安装/升级/卸载、锁文件回滚或全新电脑验收；需后续用户确认后执行，不宣称已通过。
- 区分静态阅读、单元测试、真实数据转换、图形界面运行与打包验证，不把未执行的步骤描述为已通过。
- README 面向最终用户；构建、架构和维护说明统一放本文件，按已核实的实现更新。
