# 项目协作说明

## 范围与约定
- 本项目为 Windows 桌面 VFPack 数据转换工具，读取 `.vfpack`，输出原始图像与 AQLABEL / LabelMe 标注。
- 参考 SDK：`D:/yang.xie/workspace/aidi-sdk-root/v6-update-det/aidi-sdk`。跨仓库读取前先遵从该仓库的 `AGENTS.md`；参考 SDK 和用户测试数据保持只读。
- 支持中文路径，保留原始图像文件名，图像和标注按同名主文件名配对；不允许静默丢弃记录或覆盖同名数据。
- 正式源码、必要测试与文档纳入版本管理准备；不自动初始化 Git、提交或推送。
- 临时实验放 `.agent-artifacts/`；依赖环境、构建缓存和发布包放 `local-only/`，两者均需 Git 忽略。
- 交付便携版和 Windows 向导安装版，各自提供独立的一键打包脚本；安装版默认路径为 `D:\software`，创建快捷方式。

## 架构与格式约束
- .NET 9 / WPF，无第三方 NuGet 依赖。`src/TransVfpack.Core` 负责容器、cereal、标注和图像；`App` 为桌面 UI；`Cli` 为命令行；`Installer` 为用户级离线安装向导。
- 核心入口 `ConversionService.ConvertAsync`。`Converter.cs` 先索引包内样本及全部图像/标注条目，检查孤立数据和同主名碰撞，再逐样本暂存输出并成对提交；不允许输出到非空目录。
- 支持 `pack_version=1`、cereal `ImageInfo` v1/v2、`Label`/`LabelRegion` v1。每个 entry 为独立 PortableBinary archive；首字节指示端序、size tag 为 uint64、每个类型首次写 uint32 版本（Tags 首次为0），必须消费至 EOF。遇到未知版本明确报错。
- 列路径为 `labels/<URL-safe Base64(MD5(UTF8(column)))>/<sample-id>`，保留 `=`；MD5 仅用于兼容官方列路径命名，不用于安全认证。
- AQLABEL 按参考 SDK `visionflow/compatible/aqlabel.proto` 写二进制 protobuf，外/内环反序，以匹配官方 reader 的 reverse；angle 从 SDK 弧度转为 AQLABEL 反向角度。truth→regions，特殊掩码→masks/hardcases。`tagged_polygons` 是训练/测试视图元数据，不是缺陷。缺失列通过 `Present=false` 与空列区分。
- LabelMe 原生 polygon 不支持孔洞：带孔多边形按顶点 Y 分层拆成同组梯形，保留几何面积与原始轮廓扩展数据，不能把内环当第二个前景区域；不要使用带孔无关的像素化近似冒充无损矢量。
- WIC 解码/编码，保留位深和页数，重编码后再次解码逐像素比较。不支持的格式明确失败，不能用 PNG 字节改名 TIFF；JPEG 输入若包内不是 JPEG，不做有损再压缩。
- 多包使用 `pack-NNN` 子目录，多工具标注使用 `tool-NN` 子目录，同主名（忽略大小写和扩展名）样本使用 `sample-ID` 隔离，保留原 basename；report.json 为完整对应关系。
- 安装器先校验内置 SHA256 索引再原子放置，默认 `D:\software\FramePort`（无 D 盘退回 LocalAppData）；HKCU 安装、桌面/开始菜单快捷方式。拒绝覆盖安装；卸载仅删清单与内置索引匹配且内容未修改的程序文件，保留用户数据及正在运行的 Uninstall.exe，不递归删除用户目录。

## 构建与维护
- 构建机：.NET SDK 9（本机验证 9.0.308），Windows x64。运行交付包不需要 SDK、Python 或用户机器额外环境。
- 构建/测试：`dotnet build src/TransVfpack.App -c Release`；`dotnet run --project tests/TransVfpack.Tests -c Release -- <全新临时目录>`。回归为无测试框架依赖的可执行测试，非 `dotnet test`。
- 两类一键脚本：根目录 `build-portable.cmd`、`build-installer.cmd`，调用对应 `scripts/Build-*.ps1`；可以直接 `powershell -NoProfile -File scripts/Build-Portable.ps1` / `Build-Installer.ps1`。不修改 PowerShell 执行策略。
- 脚本固定 runtime 9.0.11，严格离线 restore（仅 local-only 下空源），先复用构建机现有 NuGet 缓存到 `local-only/nuget/packages`；需 `microsoft.netcore.app.runtime.win-x64`、`microsoft.windowsdesktop.app.runtime.win-x64`、`microsoft.aspnetcore.app.runtime.win-x64`、`microsoft.net.illink.tasks` 的9.0.11缓存，缺少则提示而不联网。WPF restore 也会索要 ASP.NET runtime 包。首次换构建机须预备 SDK 与这些缓存；此要求不适用于成品使用者。
- 所有 bin/obj、NuGet缓存、staging、发布包均在 `local-only`。便携版完整目录、ZIP与安装EXE位于 `local-only/release`。构建脚本会替换同版本已生成的发布目录/包，不操作用户转换数据。
- App 支持传入 vfpack 路径预填输入列表；`--smoke-test <全新PNG路径>` 渲染实际窗口后退出。安装器支持同名冒烟参数，仅截图，不安装。
- 可选 SDK 互操作回归：`python -I scripts/verify_sdk_interop.py <用户测试vfpack> <双格式转换输出>`；仅验证指定的16样本3072×3072 Gray16分割数据，需要构建机已有官方 visionflow、OpenCV、NumPy，不属于交付依赖。

## 验证与文档
- 用户测试数据位于 `D:/yang.xie/data/tmp`，只读访问，转换结果写到项目临时目录，不改动输入。
- 2026-12-23，Windows 10 x64：核心/App/Cli/Installer 编译通过；9项正式回归通过；用户 `1.vfpack` 的16样本全部转换，39个NG区域和3个内环由官方 SDK 逐坐标验证；16位TIFF与包内PNG经独立OpenCV逐像素一致。
- 自包含便携版与安装EXE均生成，便携版CLI真实转换、App与Installer实际窗口截图通过。桌面UI自动化调用开始转换完成16/16；系统屏幕抓图因桌面句柄限制失败，另用App RenderTargetBitmap冒烟截图正常。文件对话框/拖放未完成端到端自动化验收，不将其列为已验证。
- 未执行真实安装/卸载（避免未经确认写HKCU与桌面快捷方式），未在全新电脑验证，不宣称这些步骤已完成。安装器需后续经用户授权做真实安装/卸载验收。
- 区分静态阅读、单元测试、真实数据转换、图形界面运行与打包验证，不把未执行的步骤描述为已通过。
- README 面向最终用户；构建、架构和维护说明统一放本文件，按已核实的实现更新。
