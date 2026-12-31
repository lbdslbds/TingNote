# 听记 · TingNote

[![Windows](https://github.com/lbdslbds/TingNote/actions/workflows/windows.yml/badge.svg)](https://github.com/lbdslbds/TingNote/actions/workflows/windows.yml)　[下载 Windows x64 便携版](https://github.com/lbdslbds/TingNote/releases/latest/download/TingNote-win-x64.zip)

一边录音，一边看中英文字幕。使用 WinUI 3、.NET 11 Native AOT 和本地 X-ASR。便携版不含模型。

## 开始使用

在左下角的 **设置 → 应用主题** 中可选择跟随系统、浅色或深色。选择时可预览效果，点 **保存** 后下次启动继续使用。再次启动听记时会唤回当前窗口，顶栏中央显示「应用已在运行」，3 秒后自动消失。

1. 在 Windows 10 2004 或更新的 x64 系统上完整解压 ZIP，双击 `TingNote.exe`。请保留同目录的运行库和资源文件。
2. 已有模型时，点 **设置 → 选择本地模型目录**。选择 X-ASR 480 ms INT8 中英文标点版所在目录，需包含 `encoder.int8.onnx`、`decoder.onnx`、`joiner.int8.onnx` 和 `tokens.txt`。应用校验后直接读取原文件，设备所需的转换结果另存到缓存目录。没有模型时，可以在设置中手动下载约 134 MB，或导入[官方压缩包](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-x-asr-480ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05.tar.bz2)。
3. 在左下角选择麦克风，默认跟随系统。选择分组并点 **新建录音** 即可开始。录音中可以切换设备，耳机断开后可重新选择。没有模型也可以录，结束后再安装模型并点 **转写此录音**。
4. 中间显示实时文本、时间和事件分数。点 **暂停** 会释放麦克风并暂停计时，点 **继续** 会接着写入同一个文件。暂停时也可以切换设备或直接点 **结束录音**。
5. **设置** 可填写姓名与关注词，打开或测试 Windows 通知。提醒包括签到、点名、提问、作业和关注词。录音中的 **提醒** 页保留事件记录。重新转写仅在本机计算，成功后替换旧文字和事件并清空摘要。

录音时，底部显示滚动波形和时间刻度。红线表示当前录音位置，左侧竖条越高代表该时刻声音越强。暂停时波形和计时一起停止，继续录音时从同一位置接上。

## 输入降噪

在 **设置 → 输入降噪** 下载 [NVIDIA NemotronLabs RE-USE](https://huggingface.co/nvidia/NVIDIA-NemotronLabs-RE-USE/tree/31f82f2efad1095034492f236e8dac9239ba713b)（约 39 MB），或导入包含官方 `model.safetensors` 的目录。听记校验文件大小和 SHA-256，将权重安装到 `%LOCALAPPDATA%\TingNote\Models\NVIDIA-NemotronLabs-RE-USE`。便携包不含权重或编译缓存。无需安装 Python，音频在本机处理。

麦克风下方的 **输入降噪** 默认关闭，听记会记住你的选择。开始录音前、录音中或暂停时都能切换。不需要安装转写模型。开启后，保存的 WAV 和实时转写都使用降噪结果，关闭后新输入保留原声。切换不会截断当前句子或重启麦克风。已写入的部分保持不变，降噪段不另存原声。多人同时讲话时，模型可能削弱次要说话人。底部波形始终显示麦克风输入。

降噪独立按 **NPU → GPU → CPU** 选择设备。开关下方显示实际组合。OpenVINO 在首选设备上执行编解码和矩阵投影，Mamba 状态更新优先使用 OpenCL GPU，缺少 OpenCL 时由 CPU 处理。仅有非 Intel GPU 时，可由 OpenCL GPU 处理状态更新、CPU 执行其余网络。音频频谱转换由 CPU 完成。设备报错会重试当前片段，所有设备失败时保留原声并提示。

RE-USE 是双向模型。听记按 460 毫秒分块，前后重叠 60 毫秒并交叉淡化，字幕会增加分块和计算延迟。首次编译可能较慢，加载期间最多暂存前 2 秒，超出后先录原声。处理跟不上录音时，积压超过 4 秒或 64 个待处理块会改用原声写入积压部分并提示。暂停、换麦和结束时会处理不足一块的尾音。设备缓存位于 `Models\ReuseCache`。

## 事件提醒

在 **设置 → 课堂提醒** 下载 [Horizon Small v1.3](https://huggingface.co/Horizon-Labs/multilingual-zeroshot-small/tree/414e20d3dcea7913b217342cb7913bfde65a6537)（约 598 MB），或导入含 `onnx/model.onnx` 和 `tokenizer.json` 的本地目录。应用校验这两个文件后将它们安装到 `%LOCALAPPDATA%\TingNote\Models\Horizon-Small-v1.3`。便携包不带模型。缺少课堂模型时，转写和姓名、关注词匹配仍可工作。

**上下文** 默认 40 秒，可调 0–120 秒。0 只看当前句。程序按转写起始时间回看已定稿的句子，追加当前句，按原顺序逐行拼接。模型输入固定为 192 个词元，超长时保留最新文字和完整判断句。Horizon 以独立进程运行，按 NPU → GPU → CPU 顺序加载，发生设备故障时在下一设备重试同一段内容。首次编译可能需要几十秒，后续会复用磁盘缓存。录音栏分别显示转写和提醒设备。

每次分别判断签到、点名、请同学回答问题和布置作业。同一句能触发多类事件。分数来自模型对各判断句的支持度，具体问法和上下文会影响分数，尚未用课堂标注数据校准。中文提问取两种问法的均值，作业取两种说法中的较高分。**事件提醒阈值** 默认 75%。签到、点名和提问可在临时转写连续两次达到阈值时提前提醒。作业等整句定稿再判断。同一事件持续命中时不重复提醒。签到、点名、提问、作业分别有 40、30、12、30 秒冷却时间。姓名或关注词单独按原文匹配。

转写页显示已保存的模型候选分数（达到 50% 或提醒阈值）。橙色「转写待核」只表示语音识别把握程度。打开旧录音不会自动改写记录。可在 **提醒 → 根据转写重新识别提醒** 按当前上下文和阈值重新计算，确认后替换旧提醒和复核分数，保留音频、转写及摘要，取消或失败时保留原记录。此操作不补发系统通知，也不调用 DeepSeek。

## 本地加速和长录音

实时录音和重新转写都按 **NPU → GPU → CPU** 的顺序自动选择设备。听记只加载当前设备的模型。录音时显示的「NPU + CPU」或「GPU + CPU」表示编码器在对应的加速设备上运行，音频特征提取和解码由 CPU 完成。两者均不可用时使用独立的 CPU 识别引擎。

模型首次下载、导入或选用后，听记会在校验通过时开始后台编译。NPU 和 GPU 依次编译并自检，每个设备完成后立即释放模型。首次编译可能需要几分钟。已有磁盘缓存时，启动只检查缓存和首选设备，开始转写时才加载模型。

如果初始化或推理出错，听记会先退出当前设备的本地推理进程，再加载下一设备的模型，从最近一次定稿的位置重放未完成的语音。切换需要一些时间，录音会继续保存。左下角显示首选设备，转写栏显示实际使用的设备，鼠标悬停可查看切换原因。若 CPU 也出错，可以稍后重新转写。

字幕在同一行更新，下一句另起一行。转写队列和用于故障恢复的音频缓冲区都有固定上限，完整录音直接写入 WAV。已定稿的文字和提醒按条追加到同名 JSONL 文件，结束时合并到原来的 JSON 文件。进程意外退出后，再次打开应用可恢复已写入的完整条目。长录音的文字和提醒仍随内容增加。

转换后的编码器和 OpenVINO 编译缓存保存在 `%LOCALAPPDATA%\TingNote\NpuCache`，其中 GPU 编码器和 CPU 解码部分使用各自的子目录。转写结束时推理进程退出，磁盘缓存保留供下次使用。驱动或模型变化后可能需要重新编译。关闭应用后可删除缓存目录，下次启动时会重新生成。

## 整理和共享

- 分组筛选框旁边的 **＋** 可新建分组。打开 **管理分组** 可以点击色块换色，或标记要删除的分组。点保存前可撤销。删除分组后，录音和全部文字保留在 **未分组**。选择其他分组正在使用的颜色会交换两个分组的颜色。
- 右键点击已完成的录音，可以 **共享**、**重命名**、**移至分组**、**在文件夹中显示** 或 **删除**。共享打开 Windows 共享面板，只提供该条 WAV 文件。删除录音会在确认后永久删除音频、转写、提醒和摘要。
- 焦点在录音列表时，可按 `S` 共享、`F2` 重命名、`O` 定位文件、`Delete` 删除。也可以用 `Shift+F10` 打开菜单。
- 如果 Windows 共享面板未打开，可从 **更多操作 → 复制音频文件** 复制 WAV，然后在目标应用粘贴。此操作不会自动发送文件。

## DeepSeek 与隐私

- 默认在本机录音和识别。请只在允许录音的场合使用。下载模型及使用可选的外部服务需要联网。
- 在设置中填写 API 地址、模型名和密钥。预填地址为 `https://api.deepseek.com`，模型为 `deepseek-flash`。也接受带 `/v1` 或完整 `/chat/completions` 路径的兼容接口。远程地址必须使用 HTTPS。密钥通过 Windows DPAPI 按当前账户保护。
- 开启复核后，实时转写中未达到提醒阈值的模糊候选句才可能发送，单次最多 240 个字符。匹配关注词的句子仅在本地判定。5 秒超时，调用间隔至少 6 秒。模型返回的事件估分标有“AI”，使用同一提醒阈值。接口不可用时保留本地分数，复核不会延迟后续明确指令。
- 结束录音后在 **摘要** 确认发送，才会将该段完整转写交给配置的服务。长文本分段归纳后合并。服务可能收费，文字可能包含隐私，请确认服务地址与内容。音频不会发送给 DeepSeek。
- 便携指免安装。录音 WAV、转写及摘要 JSON 保存在 `%LOCALAPPDATA%\TingNote\Recordings`，这些内容是明文。模型位于同级 `Models`，配置位于 `settings.json`。升级时可以直接替换程序目录。删除程序目录不会删除本地数据。

## 云端构建

[GitHub Actions](https://github.com/lbdslbds/TingNote/actions) 在 Windows 上用 .NET 11 稳定版 SDK 以 Native AOT 编译测试工具和自包含的 win-x64 应用。云端只运行无模型测试，不下载模型、不使用真实密钥。打包脚本检查必需文件、拒绝携带模型或录音、生成 ZIP 和 SHA-256。

本机没有 Visual C++ 工具链时，也可用 `dotnet publish TingNote.csproj -c Release -r win-x64 -p:Platform=x64 -p:PublishAot=false -o artifacts/portable-local` 生成含 .NET 运行时的本地版，随后在 PowerShell 7 运行 `./scripts/Package.ps1 -LocalRuntime`。输出为 `TingNote-win-x64-local.zip`，同样排除权重。默认发布流程仍检查 Native AOT。

要在本机验证识别和 WAV 录音，下载同一次构建的 `TingNote-local-tests` 测试工具，解压后运行 `TingNote.Tests.exe --local "模型目录" "中文样例.wav" "英文样例.wav"`。输入为 16 kHz 单声道 16 位 PCM WAV。测试直接读取本地文件，不上传音频或模型。

可用 `TingNote.Tests.exe --check-npu "模型目录" "样例.wav"` 验证 NPU 实际出字，使用 `--check-gpu` 验证 GPU。切到其他设备时检查会失败。使用 `TingNote.Tests.exe --stress-npu "模型目录" "单句样例.wav" 125` 或 `--stress-gpu` 连续转写并打印内存统计。

在 NPU 和 GPU 都可用的电脑上，运行 `TingNote.Tests.exe --check-failover "模型目录" "单句样例.wav"`。使用长于 1 秒的单句样例，测试会连续输入三次，依次终止测试自己启动的 NPU、GPU 推理进程，并检查进程释放、设备切换顺序、定稿数量和时间戳。测试还会显示各设备的加载用时和测试程序与推理进程合计的专用内存。

详见 [构建流程](.github/workflows/windows.yml) 与 [第三方依赖](THIRD-PARTY-NOTICES.md)。

本机可用 `TingNote.Tests.exe --check-horizon "Horizon 目录" "录音.json"` 回放已存转写，或用 `TingNote.Tests.exe --check-horizon "Horizon 目录" "X-ASR 目录" "录音.wav"` 验证两个模型一起工作。测试仅在本机输出结果，不改动录音库。

用 `TingNote.Tests.exe --check-reuse "RE-USE 目录" NPU "样例.wav"` 验证降噪推理、处理耗时和加噪前后的信噪比，可将设备换成 `GPU` 或 `CPU`。用 `TingNote.Tests.exe --check-reuse-live "RE-USE 目录" "X-ASR 目录" "样例.wav"` 模拟录音中途关闭、再开启降噪，核对原声段、时长以及实时与回放转写。请使用几秒长的清晰人声。
