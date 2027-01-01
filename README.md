# 声迹 · VocalTrace (Windows)

本地离线运行的 Windows 人声分离、歌唱音高识别、吉他和弦/节奏分析与实时测音练习助手（基于 .NET Framework 4.8 WinForms，零 Python 依赖）。

> An offline Windows desktop assistant for vocal separation, neural pitch tracking, guitar chord/rhythm transcription, synced lyric alignment, reference score overlay, and ultra-low-latency live pitch monitoring.
>
> 📱 安卓端请见配套仓库：[Era-ser/VocalTrace-Android](https://github.com/Era-ser/VocalTrace-Android)

## 界面预览

![声迹 VocalTrace 主界面](docs/images/preview.png)

![吉他扫弦与拍点预览](docs/images/strums.png)

## 核心功能

- **UVR-MDX-NET 人声分离 + DirectML GPU 加速**：内置 `Kim_Vocal_2.onnx`，纯 C# 实现 STFT/ISTFT 与双缓冲动态批处理；支持通过 `engine/dml/` 自动启用 DirectML GPU 加速（RTX 4060 下 4 分钟歌曲分离约 **8.0 s**），并无缝回退 CPU 推理。
- **RMVPE + SwiftF0 + YIN 混合音高识别**：在 MIR-1K 盲测（9 位未见歌手）上，0 dB 混音 OA 达 **93.12%**、-3 dB 强伴奏混音 OA 达 **91.07%**；缺失模型时自动按 `RMVPE + SwiftF0 → SwiftF0 → CREPE-Tiny → YIN` 逐级回退。
- **实时测音（麦克风 + 电脑内录）与音阶参考线**：
  - 纯 YIN 极低延迟实时追踪麦克风人声。
  - 基于 **WASAPI Loopback** 采集系统声音。电脑内录和双路跟唱默认开启「内录快速人声分离」，按频段抑制伴奏并提取主唱谐波，再用 YIN 测音。可随时切换回原始混音。
  - 实时 `-50¢ .. +50¢` 音分调音条与音阶参考线（自然大调 / 自然小调 / 大调五声 / 小调五声 / 十二半音 × 12 调）。
- **吉他和弦、拍点、扫弦与 Capo**：分离伴奏轨上识别 72 种常用和弦、BPM 拍点与上下扫弦方向/力度；支持 Capo 智能推荐、变调联动以及双轨（人声 + 钢弦吉他扫弦）MIDI 与文字和弦谱导出。
- **歌词逐字对齐（声学 + SenseVoice AI）**：支持增强 LRC、ASS 卡拉 OK、MusicXML 歌词、普通 `.lrc` 与纯文本/日文假名拍注音；内置本地 SenseVoiceSmall（中/日/英/粤语）CTC 强制对齐与自动听写。
- **标准对照谱叠加与谱面修订**：读取音频标签一键跳转主流谱站搜谱；支持导入 MIDI / MusicXML (`.mxl`) / `.lab` / ChordPro / 两行和弦谱，高亮和弦差异并统计命中率；右键支持改和弦、升/降八度、删误检音符与歌词微调并持久化缓存。
- **高分辨率无损音频与流畅播放**：支持 MP3、FLAC（含 24/32-bit 96/192 kHz Hi-Res）、APE、OGG（Vorbis / Ogg FLAC）、WAV、M4A；支持播放列表后台预分析队列、AB 循环、变速变调，以及 **DWM VSync + PLL 时钟 + 2-Tile 缓存** 流畅滚动渲染。

## 快速开始

### 方式一：下载便携完整包（推荐）

从 [GitHub Releases](https://github.com/Era-ser/VocalTrace/releases) 下载 `VocalTrace-v<version>-win-x64.zip`，解压后直接双击 `VocalTrace.exe` 即可离线使用（已包含核心引擎与模型）。

### 方式二：从源码编译

环境要求：Windows 10/11 x64、.NET Framework 4.8（系统自带 `csc.exe`）、PowerShell 5.1。

```powershell
# 1. 拉取并校验编译依赖（NAudio.dll、NVorbis.dll）
powershell -ExecutionPolicy Bypass -File tools\setup_deps.ps1

# （可选）拉取 DirectML GPU 加速库到 engine\dml\
powershell -ExecutionPolicy Bypass -File tools\setup_deps.ps1 -IncludeDirectML

# 2. 编译主程序
.\build.cmd

# 3. 运行测试（需按 engine\README.md 与 models\README.md 备齐运行时与模型）
.\test.cmd
# 或仅运行分析测试
.\test.cmd --analysis
# 仅测试实时测音和双路显示，无需下载模型
.\test.cmd --live
```

> 说明：本仓库不提交超过 GitHub 限制的大体积模型权重（如 `sense-voice/model.int8.onnx` 为 228 MB）及第三方原生 DLL/EXE。详细清单与 SHA-256 见 [models/README.md](models/README.md) 与 [engine/README.md](engine/README.md)。

## 打包便携发布包（GitHub Releases）

本地备齐 `VocalTrace.exe`、依赖 DLL、`engine/` 与 `models/` 后，可预览或生成上传至 Releases 的完整 zip 包：

```powershell
# 预览将打包的文件与总大小
powershell -ExecutionPolicy Bypass -File tools\pack_release.ps1 -DryRun

# 生成 dist\VocalTrace-v2.3.0-win-x64.zip
powershell -ExecutionPolicy Bypass -File tools\pack_release.ps1 -Version 2.3.0
```

## 目录结构

```text
VocalTrace/
├─ src/               # WinForms UI、MDX-Net/RMVPE/SwiftF0/SenseVoice 推理、音频分析与 MIDI 导出
├─ tests/             # 单元测试、精度回归、界面冒烟测试及合成音频样例
├─ tools/             # setup_deps.ps1、pack_release.ps1、export_crepe.py、check_guitarset.py
├─ docs/              # USAGE.md、BENCHMARKS.md 及界面截图 (docs/images/)
├─ licenses/          # 第三方开源组件许可原文
├─ engine/            # 原生运行库清单 README.md（二进制不入库）
├─ models/            # ONNX 模型清单 README.md（权重不入库）
├─ build.cmd          # x64 Release 编译脚本
├─ test.cmd           # 全量编译与测试脚本
└─ LICENSE            # MIT License
```

## 更多文档

- [使用说明（docs/USAGE.md）](docs/USAGE.md)
- [精度评测与性能基准（docs/BENCHMARKS.md）](docs/BENCHMARKS.md)
- [模型清单与校验（models/README.md）](models/README.md)
- [原生引擎与 DirectML 清单（engine/README.md）](engine/README.md)

## 开源许可与致谢

本项目源码采用 [MIT License](LICENSE)。所涉及的第三方组件及模型遵循各自许可（原文见 `licenses/`）：

| 组件 / 模型 | 许可 |
| --- | --- |
| [NAudio](https://github.com/naudio/NAudio) (`1.10.0`) | [Ms-PL](licenses/NAudio-LICENSE.txt) |
| [NVorbis](https://github.com/NVorbis/NVorbis) (`0.10.5`) | [MIT](licenses/NVorbis-LICENSE.txt) |
| [Xiph FLAC](https://xiph.org/flac/) | [BSD-3-Clause](licenses/FLAC-LICENSE.txt) |
| [Monkey's Audio](https://www.monkeysaudio.com/) (`13.60`) | [BSD-3-Clause](licenses/MonkeysAudio-LICENSE.txt) |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) / [DirectML](https://github.com/microsoft/DirectML) | [MIT](licenses/ONNXRuntime-LICENSE.txt) / [MIT](licenses/DirectML-LICENSE.txt) |
| [UVR / MDX-Net (`Kim_Vocal_2`)](https://github.com/Anjok07/ultimatevocalremovergui) | [MIT](licenses/MDXNet-LICENSE.txt) |
| [RMVPE](https://github.com/Dream-High/RMVPE) | [MIT](licenses/RMVPE-LICENSE.txt) |
| [SwiftF0](https://github.com/lars76/swift-f0) | [MIT](licenses/SwiftF0-LICENSE.txt) |
| [CREPE](https://github.com/marl/crepe) / [torchcrepe](https://github.com/maxrmorrison/torchcrepe)（回退） | [MIT](licenses/CREPE-LICENSE.txt) / [MIT](licenses/torchcrepe-LICENSE.txt) |
| [Spleeter](https://github.com/deezer/spleeter) / [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx)（回退） | [MIT](licenses/Spleeter-LICENSE.txt) / [Apache-2.0](licenses/sherpa-onnx-LICENSE.txt) |
| [SenseVoiceSmall](https://github.com/FunAudioLLM/SenseVoice)（歌词对齐/听写） | [FunASR / ModelScope License](licenses/SenseVoice-LICENSE.txt) |
