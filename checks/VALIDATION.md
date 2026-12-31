# 本机验证记录

## 推理引擎参数复测

使用同一张中文正态分布截图、Q6_K 模型和文档模式。CPU 与 GPU 基线的输出本身有差异，各候选只和同设备的原配置比较。下面是本机筛选结果，单次数据不代表长期性能。

| 配置 | 生成速度（token/s） | 与同设备基线对照 |
| --- | --- | --- |
| CPU 默认 12 线程，两次 | 55.39、45.25 | 两次均为 2166 字符，字节一致 |
| CPU `-t 8 -tb 12` | 63.92 | 2168 字符，繁简字和换行有变化 |
| CPU `OMP_PROC_BIND=close`、`OMP_PLACES=cores` | 30.55 | 字节一致，速度下降 |
| GPU 视觉加速，ngram-simple 查找与草稿长度均为 5 | 61.34 | 2168 字符，字节一致，未超过此前原配置中位数 |

8 线程未通过原文一致性检查，其他候选也未显示加速收益，均未写入启动参数。原文差异不等于已证明准确率下降。

## 文字生成速度对照

沿用下方中文正态分布截图、GPU 视觉加速和 Q6_K 模型。每轮重启服务，使用文档模式、温度 0。只比较 llama-server 的生成阶段 `eval time`，排除图像编码、提示词处理及模型启动。每组各三次。

| 选词方式 | 原配置 token/s | 候选配置 token/s | 中位数变化 |
| --- | --- | --- | --- |
| 后端采样并仅保留最高分词元 | 65.62 / 63.34 / 65.07 | 62.89 / 60.65 / 65.70 | 65.07 → 62.89 |
| 原采样设备仅保留最高分词元 | 66.98 / 62.89 / 65.32 | 65.77 / 64.41 / 65.19 | 65.32 → 65.19 |

候选配置均追加 `--samplers top_k --top-k 1`，第一组另加 `--backend-sampling`。十二次模型输入及输出分别逐字节一致，每次生成 1157 个 token、2168 个字符，未截断。两个方案均未稳定提速，保留原配置。

复核时为两种配置各保存三组同名文件，按前缀加编号 1 至 3 命名。每组含送入模型的 PNG、原文 MD 和单次服务 LOG。下例使用本地测试文件，图片和日志不随仓库分发。

```powershell
./checks/Compare-Decode.ps1 artifacts/inference-ab/ctrlD artifacts/inference-ab/optD
./checks/Compare-Decode.ps1 artifacts/inference-ab/fastOld artifacts/inference-ab/fastNew
```

## GPU 视觉加速对照

Intel Core Ultra 5 336H、Intel Graphics、Vulkan b12428，使用相同的 Q6_K 主模型、BF16 视觉投影和文档解析提示词。每次重新启动服务，计时从发送请求到收到首段或完整原文，不含加载模型、图片准备和排版。

中文正态分布截图含正文、公式和表格。六次输入 PNG 完全相同（1568 × 1088），输出均为 2168 字符，未截断，逐字节相同。

| 视觉编码 | 首段耗时（秒） | 完成耗时（秒） | 完成中位数（秒） |
| --- | --- | --- | --- |
| CPU | 6.887 / 6.896 / 6.618 | 24.800 / 24.879 / 22.421 | 24.800 |
| GPU | 5.435 / 5.408 / 5.349 | 23.577 / 23.363 / 21.292 | 23.363 |

在 `checks/dense-equations.jpg` 上，直接启用 GPU 视觉曾触发 Vulkan 设备丢失。将每次提交限制为 32 个计算节点后，最终版本用时 40.718 秒，CPU 视觉对照为 45.161 秒。两次原文均为 4605 字符，逐字节一致。该项为单次对照。以上结果仅验证样图输出一致性，其他图片和驱动仍需单独验证。

## 公式识别与预览更新

模型对比输出保存在 `artifacts/compare/<图片名>/<模型名>/<时间>/`，不再覆盖检查目录中的样本。

- 新增公式模式与符号位置约束，默认文档解析；小图精细处理和自动浅色底可分别关闭。
- 从用户提供的界面截图提取公式区域，重采样至 457 × 212，作为近似复现输入；这不是原始截图文件，不能代替对原图的精度评估。
- Q6 与 BF16 对照：基础文字、公式、精细公式、精细文档模式均完成真实推理。两种权重都将卷积星号输出成上标，故未宣称 BF16 或放大解决了该符号的准确率问题，保留 Q6 为默认。BF16 文件留在 D:\models 供后续对照，SHA-256 d796fa2cd211ba39a40f37691fc0046aa49f59c7968ec844eb9e81f2ae476a52。
- 原项目 dense-equations.jpg 示例（1800 × 1303）通过 Q6 真实推理，文档模式约 41.1 秒，输出未截断。这是功能检查，不是逐符号精度评分。
- 从真实输出提取的 31 段公式全部通过离线 KaTeX 渲染检查，包含行内与独立公式、矩阵、粗体、黑板粗体和公式编号。
- 发现 Vulkan 视觉编码在大图上偶发 mtmd 失败并退出；改为 CPU 视觉编码、GPU 语言模型。相同密集页面在兼容模式下完整推理约 57.2 秒，未截断；服务异常退出也会通知窗口刷新状态。
- 最终桌面端到端检查通过：启动兼容模式、载入 dense-equations.jpg、点击识别，窗口显示 4605 字符 / 57.7 秒，并正确呈现正文中的行内公式和带编号的独立公式卡片。应用保持打开供继续使用。
- .NET 检查覆盖模式提示词、图片反色开关、精细输入尺寸、异常结果及取消。预览测试使用正式渲染器检查数学分隔符、原文符号和 31 段真实公式。

```powershell
dotnet run --project checks\XiaomiOcr.Checks.csproj -c Release
npm ci --prefix checks --ignore-scripts
node checks\Verify-Preview.cjs
dotnet run --project checks\XiaomiOcr.Checks.csproj -c Release -- --compare checks\formula-baseline.png
dotnet run --project checks\XiaomiOcr.Checks.csproj -c Release -- --compare checks\formula-baseline.png D:\models\Xiaomi-OCR-0.BF16.gguf
```

## 发布资源裁剪验证

2026-12-31，Windows 11 x64，Intel Graphics。

- Debug、Release 和正式发布输出均只包含 25 个 llama-server 运行文件（85.99 MiB）和 28 个 KaTeX 文件（634.6 KiB）；源目录和许可证未删除。
- 使用 Debug 输出中的精简运行时完成两次真实 OCR：自动选择 Vulkan0 和手动 CPU 均恢复预期金额与年份，结果一致。
- 发布脚本可清除目标目录中的占位残留文件；C# 回归测试与正式预览测试全部通过。
- 本机没有 CUDA 运行时；CUDA 文件名规则按 b12428 官方包清单配置，未在本机执行 CUDA 推理。

## 初版验证

2026-11-16，Windows 11 x64，Intel Core Ultra 5 336H / Intel Graphics。

- Release 构建：通过，无警告、无错误。
- 模拟 HTTP 协议检查：通过。覆盖 PNG Data URL、纯文本 / 文档提示词、关闭 thinking、Unicode 输出、输出截断、HTTP 错误、异常结果、空结果与取消。
- llama.cpp：官方 Windows Vulkan 运行时 b12428 / b4c0e00a4；`--list-devices` 返回 Vulkan0: Intel(R) Graphics。
- 模型：`D:\models\Xiaomi-OCR-0.Q6_K.gguf`，629744384 字节。
- 视觉文件：`D:\models\Xiaomi-OCR-0.mmproj-bf16.gguf`，207346624 字节；SHA-256 `634d6bc95781ebf4a3f06570a59859fa5082d488db540fd474bc6b4061aec90e`，匹配下载仓库 LFS 标识。
- 真实服务集成：通过应用自身的 ServerController / OcrClient，以 GPU 模式启动，健康检查就绪后发送 sample.png，检查金额与年份。
- 桌面界面检查：通过。实际操作启动模型、文件对话框选图、开始识别；窗口显示中英文结果与金额，耗时 2.5 秒。测试后程序保持打开，可直接更换图片使用。
- 测试图：1100 × 500，中英文文本。后端报告 prompt eval 4.552 秒，generation 0.849 秒，总计 5.401 秒（不含首次模型加载与 HTTP/UI 开销）。结果如下：

```text
小米 OCR 本地识别测试
Invoice No. 2026-001
Total: CNY 128.50
本机运行，无需上传图片。
```

这是单张清晰测试图的功能验证，不是文档集精度评测；不代表复杂表格、手写、密集文档效果。CPU 路径与 NPU 未进行真实模型识别性能验证。

复现真实服务检查：

```powershell
dotnet run --project checks\XiaomiOcr.Checks.csproj -c Release -- --live .\runtime\llama-server.exe D:\models\Xiaomi-OCR-0.Q6_K.gguf D:\models\Xiaomi-OCR-0.mmproj-bf16.gguf .\checks\sample.png gpu
```
