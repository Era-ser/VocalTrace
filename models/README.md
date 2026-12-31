# AI 模型目录清单 (`models/`)

因模型权重体积较大（其中 `sense-voice/model.int8.onnx` 为 **228.15 MB**，超过 GitHub 单文件 **100 MB** 硬限制），本仓库不直接提交 `.onnx` 权重与 `models/sense-voice/` 目录。

建议通过 GitHub Releases 下载便携完整包（包含全部核心模型），或按以下清单手动放置并核对 SHA-256。

## 核心模型（默认使用）

| 相对路径 | 用途 | 字节数 | SHA-256 | 来源 / 许可 |
| --- | --- | ---: | --- | --- |
| `models/Kim_Vocal_2.onnx` | UVR-MDX-NET 人声/伴奏分离 | 66,759,214 | `CE74EF3B6A6024CE44211A07BE9CF8BC6D87728CC852A68AB34EB8E58CDE9C8B` | UVR / MDX-Net（[MIT](../licenses/MDXNet-LICENSE.txt)） |
| `models/rmvpe_int8_static.onnx` | RMVPE 静态 INT8 歌唱音高显著度 | 98,579,751 | `C0279E7FF13A255A1442FA0234913AE9B4ED70FB71C7ADEB7D16EAE7225D5FDB` | RMVPE（[MIT](../licenses/RMVPE-LICENSE.txt)） |
| `models/swift-f0.onnx` | SwiftF0 轻量级谐波 F0 与置信度 | 135,090 | `6385E8C2EBC3872E82C9FF5946228DE44CD3BE77A750EA53698B7DBFE94B0A22` | lars76/swift-f0（[MIT](../licenses/SwiftF0-LICENSE.txt)） |
| `models/sense-voice/model.int8.onnx` | SenseVoiceSmall 多语种 CTC 歌词对齐/听写 | 239,233,841 | `C71F0CE00BEC95B07744E116345E33D8CBBE08CEF896382CF907BF4B51A2CD51` | FunAudioLLM/SenseVoice（[FunASR](../licenses/SenseVoice-LICENSE.txt)） |
| `models/sense-voice/tokens.txt` | SenseVoice 词表 | 315,894 | `F449EB28DC567533D7FA59BE34E2ABCA8784F771850C78A47FB731A31429A1DC` | 同上 |

> 说明：若需运行 `test.cmd` 中的 `TestSenseVoiceNeuralForcedAlignment()`，还需保留 `models/sense-voice/test_wavs/{zh,ja,en}.wav` 三个测试样本。

## 可选旧版回退模型

当核心模型缺失时，程序会按优先级自动回退到以下旧版模型；常规使用无需携带：

| 相对路径 | 用途 | 字节数 | SHA-256 | 来源 / 许可 |
| --- | --- | ---: | --- | --- |
| `models/crepe-tiny.onnx` | CREPE-Tiny 音高识别回退（可用 `tools/export_crepe.py` 离线复现） | 1,951,801 | `197C3615038022B99430995E191BA539AFD5361F013D2F4D3590348F443C4666` | CREPE / torchcrepe（[MIT](../licenses/CREPE-LICENSE.txt)） |
| `models/vocals.fp16.onnx` | Spleeter 人声分离回退 | 19,681,017 | `24CEF84AEDCD1FE87C0B743EF3370AD34DC1FABF6C9014D6128A75A538C7B668` | Spleeter / sherpa-onnx（[MIT](../licenses/Spleeter-LICENSE.txt)） |
| `models/accompaniment.fp16.onnx` | Spleeter 伴奏分离回退 | 19,681,024 | `D14CEA55793CC531A5875F5F4DA08207D1C5AB9292E8E0099A104EECB014FCC0` | Spleeter / sherpa-onnx（[MIT](../licenses/Spleeter-LICENSE.txt)） |

## 本地校验

在项目根目录执行：

```powershell
powershell -ExecutionPolicy Bypass -File tools\setup_deps.ps1 -Verify
```
