# 听记 · TingNote

[![Windows](https://github.com/lbdslbds/TingNote/actions/workflows/windows.yml/badge.svg)](https://github.com/lbdslbds/TingNote/actions/workflows/windows.yml)　[下载 Windows x64 便携版](https://github.com/lbdslbds/TingNote/releases/latest/download/TingNote-win-x64.zip)

一边录音，一边看中英文字幕。使用 WinUI 3、.NET 11 Native AOT 和本地 X-ASR。便携版不含模型。

## 开始使用

1. 在 Windows 10 2004 或更新的 x64 系统上完整解压 ZIP，双击 `TingNote.exe`。请保留同目录的运行库和资源文件。
2. 已有模型时，点 **设置 → 选择本地模型目录**。选择 X-ASR 480 ms INT8 中英文标点版所在目录，需包含 `encoder.int8.onnx`、`decoder.onnx`、`joiner.int8.onnx` 和 `tokens.txt`。应用校验后直接读取，不复制、不修改。没有模型时，可以在设置中手动下载约 134 MB，或导入[官方压缩包](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-x-asr-480ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05.tar.bz2)。
3. 在左下角选择麦克风，默认跟随系统。选择分组并点 **新建录音** 即可开始。录音中可以切换设备，耳机断开后可重新选择。没有模型也可以录，结束后再安装模型并点 **转写此录音**。
4. 中间显示实时文本、时间和低分提示。点 **暂停** 会释放麦克风并暂停计时，点 **继续** 会接着写入同一个文件。暂停时也可以切换设备或直接点 **结束录音**。
5. **设置** 可填写姓名与关注词，打开或测试 Windows 通知。提醒包括签到、点名、提问、作业和关注词。录音中的 **提醒** 页保留事件记录。重新转写仅在本机计算，成功后替换旧文字和事件并清空摘要。

## 整理和共享

- 分组筛选框旁边的 **＋** 可新建分组。打开 **管理分组** 可以点击色块换色，或标记要删除的分组。点保存前可撤销。删除分组后，录音和全部文字保留在 **未分组**。选择其他分组正在使用的颜色会交换两个分组的颜色。
- 右键点击已完成的录音，可以 **共享**、**重命名**、**移至分组**、**在文件夹中显示** 或 **删除**。共享打开 Windows 共享面板，只提供该条 WAV 文件。删除录音会在确认后永久删除音频、转写、提醒和摘要。
- 焦点在录音列表时，可按 `S` 共享、`F2` 重命名、`O` 定位文件、`Delete` 删除。也可以用 `Shift+F10` 打开菜单。
- 如果 Windows 共享面板未打开，可从 **更多操作 → 复制音频文件** 复制 WAV，然后在目标应用粘贴。此操作不会自动发送文件。

## DeepSeek 与隐私

- 默认在本机录音和识别。请只在允许录音的场合使用。下载模型及使用可选的外部服务需要联网。
- 在设置中填写 API 地址、模型名和密钥。预填地址为 `https://api.deepseek.com`，模型为 `deepseek-flash`。也接受带 `/v1` 或完整 `/chat/completions` 路径的兼容接口。远程地址必须使用 HTTPS。密钥通过 Windows DPAPI 按当前账户保护。
- 开启复核后，低分或含模糊事件线索的候选句才会发送，单次最多 240 个字符。匹配关注词的句子仅在本地判定。5 秒超时，调用间隔至少 6 秒。请求失败时保留明确的本地匹配。分数取解码词元概率的几何平均值，没有经过准确率校准。提醒可能误报或漏报。
- 结束录音后在 **摘要** 确认发送，才会将该段完整转写交给配置的服务。长文本分段归纳后合并。服务可能收费，文字可能包含隐私，请确认服务地址与内容。音频不会发送给 DeepSeek。
- 便携指免安装。录音 WAV、转写及摘要 JSON 保存在 `%LOCALAPPDATA%\TingNote\Recordings`，这些内容是明文。模型位于同级 `Models`，配置位于 `settings.json`。升级时可以直接替换程序目录。删除程序目录不会删除本地数据。

## 云端构建

[GitHub Actions](https://github.com/lbdslbds/TingNote/actions) 在 Windows 上用 .NET 11 稳定版 SDK 以 Native AOT 编译测试工具和自包含的 win-x64 应用。云端只运行无模型测试，不下载模型、不使用真实密钥。打包脚本检查必需文件、拒绝携带模型或录音、生成 ZIP 和 SHA-256。

要在本机验证识别和 WAV 录音，下载同一次构建的 `TingNote-local-tests` 测试工具，解压后运行 `TingNote.Tests.exe --local "模型目录" "中文样例.wav" "英文样例.wav"`。输入为 16 kHz 单声道 16 位 PCM WAV。测试直接读取本地文件，不上传音频或模型。

详见 [构建流程](.github/workflows/windows.yml) 与 [第三方依赖](THIRD-PARTY-NOTICES.md)。
