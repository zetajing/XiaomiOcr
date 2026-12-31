# Xiaomi OCR 本地工作台

独立的 Windows 桌面项目，使用 Xiaomi-OCR-0 的 GGUF 模型识别图片。与 Translation 项目没有代码或配置依赖。

## 功能

- 选择、拖入图片，或粘贴截图；支持打开程序时传入图片路径。
- 提取纯文本，或解析为 Markdown / OTSL 表格 / LaTeX 公式。
- 图片预览、可编辑结果、复制、导出 TXT / Markdown。
- 识别过程中逐段显示原文，完成后自动排版。取消或中断时保留本次识别前的编辑结果。
- 正文与公式混排预览，支持矩阵、上下标、求和、积分、公式编号；原文 / LaTeX 页签可编辑并实时刷新预览。
- 专门的公式识别模式，以及可关闭的精细识别、深色底转浅色处理。
- 启动与停止独立 llama-server 子进程；加载和识别支持取消、Esc。
- 新安装默认自动选择，已有配置保留原模式。启动时通过运行时的 `--list-devices` 探测设备。NVIDIA 优先 CUDA，其次 Vulkan，Intel 和 AMD 使用 Vulkan。没有可用 GPU 时回退 CPU。就绪状态和日志显示所选后端。
- 手动模式保留 CPU、GPU（CPU 处理图片）和 GPU（视觉加速）。手动选择时仅使用指定的 EXE，不自动切换。
  选用“GPU（视觉加速）”后，视觉编码和文字生成都可使用 GPU。模型、输入尺寸、提示词和输出上限保持不变。
  Vulkan 运行时分批提交计算，降低大图触发驱动超时的风险。若服务退出或大图处理失败，请停止模型，切回“GPU（CPU 处理图片）”后重新启动。
- 只通过 `127.0.0.1` 调用本机服务；无在线识别接口。

**不支持 NPU 推理。不包含 PDF、批量识别和截图选区功能。** 社区 GGUF 的 OCR 精度需要实际核验，不能直接沿用原版模型的评测成绩。

## 模型与运行时

必须同时准备两个配套文件：

1. `Xiaomi-OCR-0.Q6_K.gguf`（约 630 MB）
2. `Xiaomi-OCR-0.mmproj-bf16.gguf`（约 207 MB）

[模型下载](https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF/tree/main) · [原始模型说明](https://huggingface.co/xiaomi-research/Xiaomi-OCR-0)

在 PowerShell 中准备运行时和视觉文件（已有文件会校验 SHA-256）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Setup.ps1 -Backend auto -ModelsDirectory D:\models
```

脚本固定使用官方 llama.cpp `b12428`。`-Backend auto` 准备 Vulkan 和 CPU 包，检测到 NVIDIA 时额外准备 CUDA 13.5 和配套运行库。首次准备需要联网。主模型需自行提供。

Vulkan、CUDA、CPU 的 EXE 分别位于 `runtime`、`runtime\cuda`、`runtime\cpu`。从 Intel 电脑迁移到 NVIDIA 时，在项目目录运行上面的命令或单独使用 `-Backend cuda`，再运行发布脚本。请安装支持所选 CUDA 版本的显卡驱动。仅复制 Vulkan 运行时也可以使用 Vulkan。

自动模式同时探测所选 EXE 和上述目录。自动 GPU 模式使用视觉加速。启动失败时依次尝试其他设备，整个启动过程上限五分钟。识别中途失败不会重发图片，若驱动不稳定，可停止模型后手动选择“GPU（CPU 处理图片）”。

## 运行

开发环境：Windows x64、.NET 8 或更高版本 SDK。

```powershell
dotnet run --project .\XiaomiOcr.csproj
```

在设置中选择 `runtime\llama-server.exe`、OCR 主模型、视觉 mmproj。选择运行设备，点击“启动模型”，模型就绪后选择图片并“开始识别”。更改模型或设备前需先停止模型。

默认选择“文档解析 / 公式”，适合正文与数学混排。只识别公式截图时可选择“公式识别 / LaTeX”；普通文字选择“提取纯文本”。右侧“排版预览”显示公式，“原文 / LaTeX”保留模型输出；编辑原文会刷新预览。复制、导出使用原文，不会偷偷修改模型识别的运算符或上下标。未知语法会显示原文。

精细识别会放大小图、添加留白，并将输入尺寸对齐到 32 像素。深色底处理仅在图像主要为灰黑背景时反色，可关闭进行对比。原图预览不变，长边按 2048 像素限制，输出包含额外留白。放大不能恢复源图缺失的细节，密集公式尽量使用原始高分辨率图，避免对网页缩略图再次截图。WebP 依赖系统解码器；动画或多页图片只识别第一帧。

默认上下文 16384 token，输出上限 4096 token；达到输出上限时界面会提示。使用原版文字 / 文档任务提示词、增加符号位置约束的公式提示词、贪心生成并关闭 thinking。预览支持 Markdown 标题、段落、列表、引用、加粗、代码块和管道表格，以及 OTSL 表格的跨行、跨列合并和单元格内公式；异常表格或公式保留原文并提示。OTSL 每行须有 `<nl>`，不完整或不规则的合并结构不会被猜测补齐。首次加载和整页 CPU 推理可能较慢，加载及单次识别超时均为 5 分钟。

预览使用本地打包的 Marked 18.4.5、KaTeX 0.19.1 和 Microsoft Edge WebView2 Runtime，不访问在线渲染服务。仅将 Markdown 分词结果转换为受控 DOM；原始 HTML 和图片作为文字显示，链接只显示标签文字，避免加载外部内容或执行脚本。“原文 / LaTeX”及复制、导出继续保留识别原文。Marked 的许可证随资源保留。若电脑缺少 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)，原文识别仍可用。

识别请求发出后，如果取消、超时或连接中断，后端可能仍在推理。程序会提示“后端状态未确认”并禁用再次识别；请点击“停止模型”，再点击“启动模型”，成功启动后恢复识别。发送请求前取消（例如图片准备阶段）无需重启。退出窗口时程序会结束自己启动的服务进程，不会结束其他 llama-server 实例。应用拒绝占用已有本机端口。

界面运行日志每 200 毫秒批量刷新，待显示内容最多保留约 24000 字符，界面最多保留 40000 字符；日志过多时保留较新的内容并显示省略提示。

错误日志保存在 `%LOCALAPPDATA%\XiaomiOcr\Logs\application.log`，包含带时区的时间、操作名称及完整异常堆栈。当前文件约 1 MB 时轮换，保留 3 个备份（单条超大异常可能超过此大小）。用户取消记录为普通事件，超时与失败记录为错误；日志无法写入时使用诊断输出回退。日志不主动采集设置内容、图片或正常识别结果。

## 检查与发布

```powershell
dotnet build .\XiaomiOcr.csproj -c Release
dotnet run --project .\checks\XiaomiOcr.Checks.csproj -c Release
npm ci --prefix .\checks --ignore-scripts
node .\checks\Verify-Preview.cjs
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Publish.ps1
```

准备好项目根目录的 `runtime` 和模型后，用 Visual Studio 打开 `XiaomiOcr.sln`，选择 XiaomiOcr 为启动项目，按 F5 即可运行。编译只增量复制 `llama-server` 必需文件（保留 CUDA、CPU 子目录结构）和预览实际使用的 KaTeX 文件，模型文件仍使用原路径。

- 调试程序位于 `bin\Debug\net8.0-windows\XiaomiOcr.exe`。
- Release 编译输出位于 `bin\Release\net8.0-windows\`。
- 发布脚本输出到 `bin\Release\net8.0-windows\win-x64\publish\`。可将整个 publish 文件夹复制到其他 Windows x64 电脑，安装 .NET 8 Desktop Runtime 并重新选择模型。分发 llama.cpp 时应保留运行时附带的许可证。

设置保存在 `%LOCALAPPDATA%\XiaomiOcr\settings.json`，预览浏览器缓存位于同目录 `PreviewCache`。OCR 图片和结果不自动写盘；服务日志仅保留在当前窗口内，导出文件由用户指定位置保存。程序无自动模型下载或在线数据上传功能；Setup 脚本会访问 GitHub 和 Hugging Face。

## 兼容性

普通 llama.cpp 的 CPU/GPU 多模态支持，与 OpenVINO 后端的 NPU 支持是两条不同路径。Xiaomi-OCR-0 基于 Qwen3.5-0.8B；请使用支持该架构和视觉投影的新版 llama.cpp。主模型文件能被加载，并不能单独证明图片识别完整可用。

[llama.cpp 服务接口与参数](https://github.com/ggml-org/llama.cpp/tree/master/tools/server) · [OpenVINO 后端限制](https://github.com/ggml-org/llama.cpp/blob/master/docs/backend/OPENVINO.md)
