# 原生运行时与解码引擎清单 (`engine/`)

本仓库不提交第三方原生 DLL / EXE 二进制文件。请通过 GitHub Releases 获取便携完整包，或按以下清单放置并校验。

## 核心运行时（默认使用）

| 相对路径 | 版本 / 用途 | 字节数 | SHA-256 | 许可 |
| --- | --- | ---: | --- | --- |
| `engine/onnxruntime.dll` | ONNX Runtime 1.28.2 CPU（供 RMVPE / SwiftF0 / CREPE / SenseVoice 及分离 CPU 回退） | 14,203,904 | `9AB1E925C610B42410B1EBACC61306436282522221BF3B3C6EA5950D000D44BE` | [MIT](../licenses/ONNXRuntime-LICENSE.txt) |
| `engine/dml/onnxruntime.dll` | Microsoft.ML.OnnxRuntime.DirectML 1.24.4（隔离部署，供 MDX-Net GPU 加速） | 17,328,152 | `E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40` | [MIT](../licenses/ONNXRuntime-LICENSE.txt) |
| `engine/dml/DirectML.dll` | Microsoft.AI.DirectML 1.15.4（与上方 DirectML ORT 配套） | 18,527,776 | `9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1` | [MIT](../licenses/DirectML-LICENSE.txt) |
| `engine/flac.exe` | Xiph FLAC 解码 CLI（支持高解析 FLAC 与 Ogg FLAC） | 339,456 | `FF23D9CBC11D18C02F262C3EE455830EA13FBE8D9876249F0BDF101E3AD66709` | [BSD-3-Clause](../licenses/FLAC-LICENSE.txt) |
| `engine/libFLAC.dll` | Xiph FLAC 动态库（与 `flac.exe` 配套） | 522,240 | `F93499172875FC2C0DF80B57086F32E3F39E835283952EE2A59A3D4FFB097644` | [BSD-3-Clause](../licenses/FLAC-LICENSE.txt) |
| `engine/mac.exe` | Monkey's Audio 13.60（APE 无损解码） | 479,040 | `810A4BD2F2DDD511705EB49D45BE7D8B9D81863243069213F34D6D48CCAD01D8` | [BSD-3-Clause](../licenses/MonkeysAudio-LICENSE.txt) |

> DirectML GPU 加速库可通过 `powershell -ExecutionPolicy Bypass -File tools\setup_deps.ps1 -IncludeDirectML` 直接从 NuGet 拉取并校验；未部署 `engine/dml/` 时，MDX-Net 会自动回退到 CPU 版 `engine/onnxruntime.dll`。

## 可选旧版回退组件

仅在缺失 `models/Kim_Vocal_2.onnx` 并需要回退至 Spleeter 双轨分离时使用：

| 相对路径 | 用途 | 字节数 | SHA-256 | 许可 |
| --- | --- | ---: | --- | --- |
| `engine/sherpa-onnx-offline-source-separation.exe` | sherpa-onnx Spleeter 双轨分离回退 | 966,144 | `CA48C6231C13C49CD411901D0EFADF4A874E8DC397CA2788E5780362EF9B8629` | [Apache-2.0](../licenses/sherpa-onnx-LICENSE.txt) |
| `engine/onnxruntime_providers_shared.dll` | ONNX Runtime 共享 Provider 库 | 10,752 | `3EF52275F70976FD0AC83F6A4E516CAD045622851D5D4CE692F0926333CC8062` | [MIT](../licenses/ONNXRuntime-LICENSE.txt) |
