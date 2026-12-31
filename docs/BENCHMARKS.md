# VocalTrace 音高、和弦、节拍与扫弦验证

运行 `test.cmd` 可复测合成音频、项目自带的 MP3 和正式程序界面。真实吉他外部样本的复测方法见下文。模型在本机运行，无需 Python 或联网。开发工具和外部样本不参与日常分析。

## 解析速度加速（DirectML GPU + 动态批处理 + 并行分析）

### 加速方案

1. **隔离部署 DirectML GPU 运行库**（`engine/dml/`）：保留原 CPU 版 `engine/onnxruntime.dll`（1.28.2，14,203,904 B，供 `sherpa-onnx`、`RMVPE`、`SwiftF0`、`CREPE` 与 `SenseVoice` 使用）完全不动；在 `engine/dml/` 单独存放官方 `Microsoft.ML.OnnxRuntime.DirectML` `1.24.4` 与 `Microsoft.AI.DirectML` `1.15.4`（MIT 许可）。
2. **`MdxSeparator` DirectML 推理与双缓冲流水线**（[MdxSeparator.cs](../src/MdxSeparator.cs)）：
   - 显式预加载 `engine/dml/DirectML.dll`（`LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32`），确保延迟加载绑定到自带版本而非系统目录。
   - 使用经 `onnxruntime_c_api.h` 校验的 `OrtApi` 槽位（`SetSessionExecutionMode = 13` / `ORT_SEQUENTIAL = 0`、`DisableMemPattern = 17`）挂载 `OrtSessionOptionsAppendExecutionProvider_DML(options, 0)`；任何初始化或运行异常自动按 `batch=1` 重试并最终无缝回退 CPU 版 `engine/onnxruntime.dll`。
   - 启用动态批处理 `DefaultGpuBatch = 2`（尾批补零维持固定形状，避免 DirectML 重编译），并用双缓冲流水线在 GPU 推理第 `b` 批期间由 CPU 并行执行 `ISTFT+叠加(b-1)` 与 `镜像填充+STFT(b+1)`。
   - CPU 回退与 STFT/ISTFT 并行度调优为前台最多 `6` 线程、`BelowNormal` 后台最多 `3` 线程；进度文案在 GPU 模式下显示 `MDX-Net (GPU)`。
3. **分离后音高/和弦/节奏并行分析**（[Analysis.cs](../src/Analysis.cs)）：核实 `Chords.cs` 与 `Rhythm.cs` 仅含只读查找表后，在 `CompleteMaps` 中并发执行 `PitchTracker` 与 `ChordTracker → RhythmTracker`（联动 `CancellationTokenSource`、线程安全单调进度 `0.72 * pitch + 0.28 * acc`、`GetAwaiter().GetResult()` 与 `ExceptionDispatchInfo` 保留原始异常语义，且维持缓存单轨修复契约）。

### RTX 4060 基准测试（NVIDIA GeForce RTX 4060, 8188 MiB）

#### GPU 与 CPU 分离音质一致性（5 首 MIR-1K 不同歌手 `mix0`）

| 指标 | GPU (DirectML) | CPU | 差异 |
| --- | ---: | ---: | ---: |
| 均值 Vocal SDR | **15.866 dB** | 15.866 dB | **`max|dSDR| = 0.0000 dB`** |
| 均值 Vocal SI-SDR | **15.787 dB** | 15.787 dB | `0.000 dB` |
| 最大样本振幅差 | — | — | `≤ 3.05e-5` |

#### 240 s（4 分钟）MDX-Net GPU 批大小对比

| 批大小 | 耗时 | RTF | 进程工作集 | 备注 |
| --- | ---: | ---: | ---: | --- |
| `batch=1` | 15.56 s | 0.065x | 422 MB | 单批串行效率较低 |
| **`batch=2`（默认）** | **8.01 s** | **0.033x** | **676 MB** | **最优吞吐，无显存溢出** |
| `batch=4` | 33.51 s | 0.140x | 776 MB | 显存溢出回退，明显变慢 |

#### 端到端与分离耗时对比

| 测试样本 | MDX 分离（CPU → GPU） | 提速 | 端到端总耗时（GPU） | 说明 |
| --- | ---: | ---: | ---: | --- |
| `10.9 s` MP3（`tests/audio_example.mp3`） | 7.86 s → **1.29 s** | **6.10x** | **3.07 s**（`AnalysisTests` 实测 **3.0 s**） | 原 CPU 端到端 7.1 s |
| `43.7 s` WAV（4× 样例重复） | 32.33 s → **2.31 s** | **14.02x** | **5.80 s**（`0.133x RTF`） | 跨 3 分段有声音高一致性 **98.9%** |
| `240 s` 合成 4 分钟 WAV | — → **8.01 s** | — | **38.03 s** | 解码+MDX GPU **8.86 s** + 并行后处理 **29.16 s** |

### 回归测试

- 沙盒内 `AnalysisTests.exe tests\audio_example.mp3 --long`：全部通过（64 s，`10.933 s` 样例端到端 `3.7 s`，`43.73 s` 一致性 `98.9%`）。
- 沙盒外 RTX 4060 GPU `AnalysisTests.exe tests\audio_example.mp3 --long`：全部通过（37 s，`10.933 s` 样例端到端 `3.0 s`，`43.73 s` 一致性 `98.9%`，`1900×760` 渲染 `2.42 ms/帧`、`Gen0=0`）。
- 沙盒外 `StudioTests.exe tests\audio_example.mp3`：4/4 全部通过。

### 新增 DirectML 运行库与许可

| 文件 | 版本 | 字节数 | SHA-256 | 许可 |
| --- | --- | ---: | --- | --- |
| `engine/dml/onnxruntime.dll` | 1.24.4 DirectML | 17,328,152 | `E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40` | MIT（[ONNXRuntime-LICENSE.txt](../licenses/ONNXRuntime-LICENSE.txt)） |
| `engine/dml/DirectML.dll` | 1.15.4（CRC32 `92489bc5`） | 18,527,776 | `9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1` | MIT（[DirectML-LICENSE.txt](../licenses/DirectML-LICENSE.txt)） |
| `engine/onnxruntime.dll`（原 CPU，未改动） | 1.28.2 CPU | 14,203,904 | `9AB1E925C610B42410B1EBACC61306436282522221BF3B3C6EA5950D000D44BE` | MIT（[ONNXRuntime-LICENSE.txt](../licenses/ONNXRuntime-LICENSE.txt)） |

## 播放滚动流畅度优化（DWM VSync + PLL 时钟 + 2-Tile 缓存）

### 根因定位

1. **驱动定时器与显示器刷新拍频**：原版使用 `WM_TIMER(15)`（实测平均 15.58 ms / 64.2 Hz，最小 3.52 ms，P95 23.32 ms，最大 30.46 ms）与 60.0 Hz 显示器（`DwmFlush()` 实测 16.66 ms，P95 17.32 ms，最大 17.48 ms）异步拍频，导致偶发跳帧与撕裂感。
2. **音频硬件位置量化抖动**：`WaveOutEvent.GetPosition()` 按缓冲块（约 25 ms）跳变，原版简单钳位在高频刷新下易产生速度锯齿或停滞。
3. **GDI+ 每帧重复重绘高开销图元**：4 分钟满层歌曲在 QHD 最大化（`2480×1050`）下单帧耗时达 **13.30 ms**（最大 **18.93 ms**，超出 60 FPS 的 16.67 ms 预算），分配 **52.5 KB/帧**：其中 `DrawRhythm` 的 `DashStyle.Dot` 占 5.71 ms，`backdrop` 透明 `SourceOver` 拷贝占 1.22 ms，参考谱 `DashStyle.Dash` 占 1.10 ms，外加每帧 `MeasureString`、和弦比对二分查找与折线重绘。
4. **后台分析抢占 CPU**：播放列表预分析及 `MdxSeparator` 并行 FFT 未限制线程优先级与并行度。

### 优化方案与实测对比

- **DWM VSync 帧同步**（[Studio.cs](../src/Studio.cs)）：播放且窗口未最小化时由独立后台线程调用 `dwmapi.dll!DwmFlush()` 锁定垂直同步并在同一帧内合并麦克风输入与滚动重绘；暂停/最小化时休眠零 CPU 占用；DWM 不可用或无显示器时自动回退 16 ms 睡眠避免空转。
- **锁相环（PLL）播放时钟**（[Transport.cs](../src/Transport.cs)）：抽离 `PlaybackClock`，以 QPC 高精度时钟平稳推演播放位置，仅在硬件字节推进时微调速率（±12% 以内），消除 25 ms 量化锯齿与暂停回跳。单测覆盖 60/144 Hz × 0.75x/1.0x/1.25x：**0 冻帧、0 回退、抖动 <15%、漂移 <20 ms**。
- **不透明子矩形 2-Tile 滚动缓存与零开销图元**（[Timeline.cs](../src/Timeline.cs)）：
  - `PitchChart` 与 `SeekBar` 启用 `ControlStyles.Opaque` 并消除冗余 `OnPaintBackground`；`backdrop` 仅拷贝四周 4 条边框区域（跳过中间 plot 重复拷贝）；静态节拍/扫弦/音符条/对照谱旋律/原唱曲线烘焙到 2 槽不透明 `Format32bppPArgb` 瓦片并用 `SourceCopy` 按可见子矩形直接拷贝。
  - 将 `pBeat`、`pRefNote`、`pMelisma` 替换为半透明实线，`pLoopDash` 改用宽间距 `DashPattern {6, 4}`；实时跟唱折线启用共线抽稀与复用 `polyPool`（120 帧 `Gen0 = 0`）；按 DPI 缓存 `MeasureString`、和弦标签、时间刻度与参考和弦差异标志。
  - `SeekBar` 预缓存已播/未播双波形位图并按像素分割 `SourceCopy` 拷贝。
- **后台 CPU 隔离**（[Studio.cs](../src/Studio.cs)、[MdxSeparator.cs](../src/MdxSeparator.cs)）：后台预分析改用 `ThreadPriority.BelowNormal`，`MdxSeparator` 并行度限制为 `Math.Max(1, Math.Min(4, ProcessorCount / 2))`。

| 分辨率（4 分钟全层满载） | 优化前平均 / 最大 | 优化后平均 / P50 / 最大 | 提速 | 120 帧 Gen0 |
| --- | ---: | ---: | ---: | ---: |
| `1120×420`（默认窗口） | 5.51 / 7.69 ms | **1.83 / 1.55 / 4.54 ms** | **3.0x** | **0** |
| `1900×760`（1080p） | 9.54 / 13.37 ms | **2.76 / 2.53 / 4.43 ms** | **3.5x** | **0** |
| `2480×1050`（2K 最大化） | 13.30 / 18.93 ms | **4.33 / 3.97 / 7.07 ms** | **3.1x** | **0** |

## 本次重大升级：MDX-Net 分离 + RMVPE / SwiftF0 / YIN 融合

### 问题定位

对比 旧版 v2.0 基线（BEFORE 2.0）与优化前版本（CURRENT）在真实演唱混音上的表现：
- 在密集混音 `-3 dB SNR`（`mixm3`，伴奏响于人声）下，CURRENT 的整体准确率 OA 为 **78.44%**（DEV）/ **79.37%**（全量 76 段），低于 80% 且较 BEFORE 2.0（78.72% / 79.54%）略退步，原始音高命中率 RPA 更降至 **72.75%**（DEV）/ **74.55%**（全量）。
- 根因有三：
  1. **人声分离残留较多**：旧版 Spleeter 2-stems 在 0 dB / -3 dB 下的 Vocal SDR 仅 8.7–10.0 dB / 5.9–6.9 dB，伴奏能量与吉他/合成器泛音大量漏入人声轨。
  2. **旧版 CREPE-Tiny 能力受限**：单帧 0.49M 参数模型在 `Fuse` 中被 `best > 0.35` 与 `best > 0.14` 等条件挡住，且不参与 `vocalProb` 发声判定。
  3. **`vocalProb` 门限过脆**：强依赖人声/伴奏能量比与严格居中声像门限，弱唱/气声/宽立体声混响人声易漏检，同时部分高能量居中乐器仍会误触发。

### 升级方案

1. **人声分离升级为 UVR-MDX-NET (`models/Kim_Vocal_2.onnx`)**：在 [MdxSeparator.cs](../src/MdxSeparator.cs) 中以纯 C# 实现混合基数 `N = 7680`（`15 × 512`）双实数 STFT/ISTFT 与 `OrtApi v18` CPU 推理（`n_fft=7680, hop=1024, dim_f=3072, dim_t=256`，双端对称镜像填充与余弦交叉淡入淡出）。若模型缺失则自动回退 Spleeter。
2. **神经网络音高与发声检测升级为 `RMVPE + SwiftF0` 集成**：
   - 主模型 [RmvpeSession.cs](../src/RmvpeSession.cs)（`models/rmvpe_int8_static.onnx`）：8.0 s 核心 + 1.6 s 双侧上下文重叠分块，输出 360 格音高显著度并解码双峰（Peak #1 / Peak #2），精确复现 `librosa.filters.mel(..., htk=True, norm='slaney')`（与纯 NumPy 参考平均误差 `1.43e-6`、P99 `2.56e-5`、最大 `3.19e-4`）。
   - 互补模型 [SwiftF0Session.cs](../src/SwiftF0Session.cs)（`models/swift-f0.onnx`，仅 135 KB / 0.003x RTF）：在相同预处理音频（55 Hz 二阶 Butterworth 高通 + 可选伴奏串音 Hann 窗最小二乘减除，不改动播放音频）上运行并插值到 10 ms 网格，按 `0.70 × RMVPE + 0.30 × SwiftF0` 融合置信度；当 `RMVPE` 在无共振峰合成谐波/极端噪声上输出为空且 `SwiftF0 ≥ 0.70` 时互补补位。
   - [NeuralPitch.cs](../src/NeuralPitch.cs) 按 `RMVPE + SwiftF0 → SwiftF0 → CREPE-Tiny → 纯 YIN` 逐级回退。
3. **发声概率与 Viterbi 融合重构**（[Pitch.cs](../src/Pitch.cs)）：移除旧版阻止神经候选参与的硬门限，将神经置信度作为一等发声证据与 `sepScore`、柔化 `centerScore`（保护宽立体声/混响人声）、`zcrScore` 联合计算 `vocalProb`；在 Viterbi 中放宽相对周期惩罚（`-1.2` 替代 `-3.0`），兼顾真实大跳与抗八度跳变。
4. **缓存与界面**：[Analysis.cs](../src/Analysis.cs) 升级 `CacheVersion = "v3"`、`PitchCache = "pitch_v7.bin"`（兼容读取 v1/v2 `PitchMap`），[Studio.cs](../src/Studio.cs) 状态栏自动显示实际激活引擎（`RMVPE + SwiftF0 + YIN`）。

### 真实演唱基准测试（MIR-1K，76 段 / 19 位歌手）

采用 [MIR-1K](https://sites.google.com/site/unvoicedsoundseparation/mir-1k)（`Left=伴奏, Right=人声`，44.1 kHz 立体声重采样），严格按歌手零重叠切分为：
- **DEV（40 段，10 位歌手，仅用于参数选择）**：`abjones, amy, Ani, annar, ariel, bobon, bug, davidson, fdps, geniusturtle`
- **HELD-OUT 盲测（36 段，9 位完全未见歌手）**：`heycat, jmzen, Kenshin, khair, leon, stool, tammy, titon, yifen`

评测遵循 `mir_eval` 标准口径：整体准确率 OA（±50 音分 + 正确静音）、原始音高准确率 RPA（±50 音分）、八度错误率 OctErr、发声准确率 VA、无声误报率 VFA、分离人声 Vocal SDR / SI-SDR 及端到端实时率 RTF。

#### HELD-OUT 盲测结果（36 段，9 位未见歌手，13,403 帧）

| 场景 | 版本 | OA | RPA (±50¢) | OctErr | VA | VFA | Vocal SDR / SI-SDR | RTF |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `solo` 干声 | BEFORE 2.0 | 97.00% | 98.90% | 0.00% | 97.31% | 7.51% | — | 0.02x |
| `solo` 干声 | CURRENT | 96.08% | 98.89% | 0.03% | 96.50% | 10.60% | — | 0.09x |
| **`solo` 干声** | **NEW** | **96.27%** | **98.22%** | **0.00%** | **96.68%** | **8.36%** | — | **0.14x** |
| `mix0` (0 dB) | BEFORE 2.0 | 87.04% | 87.27% | 0.43% | 90.88% | 13.50% | 9.98 / 9.54 dB | 0.13x |
| `mix0` (0 dB) | CURRENT | 87.32% | 87.10% | 0.33% | 90.73% | 12.14% | 9.98 / 9.54 dB | 0.21x |
| **`mix0` (0 dB)** | **NEW** | **93.12%** | **93.08%** | **0.02%** | **95.17%** | **6.78%** | **14.74 / 14.62 dB** | **0.93x** |
| `mixm3` (-3 dB) | BEFORE 2.0 | 80.55% | 77.22% | 0.69% | 85.62% | 11.54% | — | 0.13x |
| `mixm3` (-3 dB) | CURRENT | 80.53% | 76.73% | 0.76% | 85.10% | 10.45% | 6.94 / 6.49 dB | 0.19x |
| **`mixm3` (-3 dB)** | **NEW** | **91.07%** | **90.10%** | **0.12%** | **93.87%** | **6.62%** | **10.29 / 12.58 dB** | **0.94x** |

#### DEV（40 段，16,481 帧）与 FULL（76 段，29,884 帧）汇总

| 切分 | 场景 | BEFORE 2.0 (OA / RPA / VFA) | CURRENT (OA / RPA / VFA) | **NEW (OA / RPA / OctErr / VA / VFA)** |
| --- | --- | ---: | ---: | ---: |
| DEV (40) | `solo` | 94.92% / 96.84% / 9.23% | 94.55% / 97.45% / 11.70% | **95.38% / 96.66% / 0.69% / 96.63% / 7.53%** |
| DEV (40) | `mix0` (0 dB) | 85.56% / 84.02% / 10.97% | 85.87% / 84.14% / 10.20% | **93.52% / 93.68% / 0.54% / 95.50% / 6.84%** |
| DEV (40) | `mixm3` (-3 dB) | 78.72% / 73.51% / 9.51% | 78.44% / 72.75% / 8.72% | **92.30% / 91.89% / 0.36% / 94.60% / 6.76%** |
| FULL (76) | `solo` | —（n=72） | —（n=72） | **95.78% / 97.37% / 0.38% / 96.65% / 7.90%** |
| FULL (76) | `mix0` (0 dB) | 86.22% / 85.49% / 12.09% | 86.52% / 85.48% / 11.06% | **93.34% / 93.41% / 0.31% / 95.35% / 6.81%** |
| FULL (76) | `mixm3` (-3 dB) | 79.54% / 75.19% / 10.40% | 79.37% / 74.55% / 9.48% | **91.75% / 91.08% / 0.25% / 94.27% / 6.70%** |

> 说明：MDX-Net 在 40 段 DEV 上将 `mix0` Vocal SDR 由 8.73 dB 提升至 **13.46 dB**（+4.73 dB，SI-SDR +5.37 dB），将 `mixm3` SI-SDR 由 4.76 dB 提升至 **11.64 dB**（+6.88 dB）。HELD-OUT `mix0` 端到端分离+音高分析实测 **0.93x RTF**；长曲因分块重叠率更低，速度通常更快（如 `tests/audio_example.mp3` 10.933 s 实测 7.1 s，**0.65x RTF**）。

### 新增模型来源、许可与 SHA-256

所有新增模型均采用 MIT 许可，使用自带 `engine/onnxruntime.dll` 在 CPU 本机推理：

| 文件 (`models/`) | 用途 | 字节数 | SHA-256 | 许可文件 (`licenses/`) |
| --- | --- | ---: | --- | --- |
| `Kim_Vocal_2.onnx` | UVR-MDX-NET 人声/伴奏分离 | 66,759,214 | `CE74EF3B6A6024CE44211A07BE9CF8BC6D87728CC852A68AB34EB8E58CDE9C8B` | `MDXNet-LICENSE.txt` |
| `rmvpe_int8_static.onnx` | RMVPE 静态 INT8 歌唱音高显著度 | 98,579,751 | `C0279E7FF13A255A1442FA0234913AE9B4ED70FB71C7ADEB7D16EAE7225D5FDB` | `RMVPE-LICENSE.txt` |
| `swift-f0.onnx` | SwiftF0 轻量级谐波 F0 与置信度 | 135,090 | `6385E8C2EBC3872E82C9FF5946228DE44CD3BE77A750EA53698B7DBFE94B0A22` | `SwiftF0-LICENSE.txt` |

## 历史记录：初代 CREPE Tiny 神经网络融合（保留作回退）

导入歌曲或干声时，当未部署 RMVPE / SwiftF0 时会自动回退 CREPE Tiny（`models/crepe-tiny.onnx`）。CREPE Tiny 以 16 kHz 单声道读取 1024 点居中窗口，每 10 毫秒估计一次音高。每批最多 64 帧，对 360 个输出中最高峰附近的 9 个频率格做加权平均。YIN 以 12 kHz 独立提取周期候选。两路结果在同一时刻融合，再由 Viterbi 解码整条轨迹。

同一份带噪合成测试包含 30 个半秒的多谐波音，噪声分三档，逐档加大。每个音检查中间 38 帧，误差小于 50 音分才算命中。仅 YIN 时为 707/1140（62.0%），旧版 CREPE 融合为 1103/1140（96.8%），**新版 `RMVPE + SwiftF0 + YIN` 融合达到 1140/1140（100.0%）**。另有 80 帧纯噪声均未识别成人声。强调第四、第五次泛音的滑音起音测试命中 169/169。抗电吉他串音测试 0 误拾，呼吸感人声 + 55 Hz 低频噪声覆盖率 100.0%，`MdxSeparator` 带限 STFT/ISTFT 往返误差 `< 1e-4`。

### 模型来源与复现

- [CREPE](https://github.com/marl/crepe) 和 [torchcrepe](https://github.com/maxrmorrison/torchcrepe/tree/19e2ec3d494c0797a5ff2a11408ec5838fba6681) 使用 MIT 许可，原文在 `licenses/CREPE-LICENSE.txt` 和 `licenses/torchcrepe-LICENSE.txt`。
- 从上述固定版本取得 `torchcrepe/assets/tiny.pth`，在项目根目录运行 `python tools/export_crepe.py tiny.pth models/crepe-tiny.onnx` 即可复现。脚本只用 Python 3.7+ 标准库，先核对 SHA-256，再读取张量。仅重新转换模型需要此步骤。
- 输入文件 SHA-256 为 `d4993eea36ed1a0ad9ac549c740dae5265b049ce72004f00c2f59e01c0be8432`。
- 随程序提供的 ONNX 文件为 1,951,801 字节，SHA-256 为 `197c3615038022b99430995e191ba539afd5361f013d2f4d3590348f443c4666`。使用已有的 `engine/onnxruntime.dll` 进行 CPU 推理。

## 节拍与扫弦

伴奏在 12 kHz 下按 5 毫秒步长分析。通过多频段能量上升、重复间隔、低音重音和细分节奏的一致性估计拍速，再跟踪局部拍点。独立分析和弦内不同频率的起音顺序，与同时起音的拟合结果比较，估计扫弦时刻、方向、力度和跨度。实际检出的扫弦保留原始时间，不吸附到拍点上。

- 72、97、120、167、192 BPM 的五组鼓点共 85 拍，全部在 25 毫秒内命中。90 BPM 低音搭配重反拍和弦的 24 拍均在 60 毫秒内命中。鼓点、持续和弦加鼓、单音加鼓、噪声与同步齐奏的负例均未误报扫弦。
- `tests/strum-demo.wav` 是 8.6 秒的合成示例。原始速度 120 BPM，含 16 拍和 24 次不完全对齐拍点的扫弦。自动识别 C、G、Am、F 后测得 120.1 BPM。22 次扫弦起音误差小于 25 毫秒，未多报，检出的 22 次方向均正确，其中 21 次跨度误差小于 20 毫秒。运行 `AnalysisTests.exe --make-demo` 可重新生成示例。
- 导出测试回读了 MIDI 速度、拍点标记、变调、逐弦触发顺序、力度、时间、音符关闭和休止。未检出扫弦时的段首补扫可以开关。MIDI 使用一个全曲速度，原曲拍点作为标记保留，不推断拍号、每根弦的闷音或衰减。

### 真人吉他录音

使用 Qingyang Xi 等人的 [GuitarSet](https://guitarset.weebly.com/)（ISMIR 2018，CC BY 4.0），取自 [jhartquist/guitarset](https://huggingface.co/datasets/jhartquist/guitarset) 的 `audio_mono_mic`。对单支麦克风吉他录音直接识别和弦和节奏，未提供人工和弦。拍点与 `beats_s` 按时间顺序一对一配对，容差 70 毫秒。前四段用于调试，后四段来自另一位演奏者，单独检查跨演奏者表现。

| 样本 | 标注 BPM | 估计 BPM | 匹配拍点 / 标注 | 已匹配拍点误差中位数 | 检出扫弦 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 00_Rock1-130-A_comp | 130 | 130.2 | 46/48 | 6.3 ms | 11 |
| 00_Rock1-90-C#_comp | 90 | 90 | 48/48 | 16.7 ms | 17 |
| 00_Rock2-142-D_comp | 142 | 142 | 64/64 | 25.3 ms | 17 |
| 00_SS1-100-C#_comp | 100 | 100 | 48/48 | 15.0 ms | 0 |
| 01_BN1-129-Eb_comp | 129 | 129 | 48/48 | 11.4 ms | 7 |
| 01_Funk1-114-Ab_comp | 114 | 114 | 48/48 | 10.9 ms | 13 |
| 01_Jazz1-130-D_comp | 130 | 130.1 | 48/48 | 17.1 ms | 5 |
| 01_Rock1-130-A_comp | 130 | 130 | 48/48 | 10.2 ms | 7 |

两组分别匹配 206/208 拍和 192/192 拍，没有额外拍点。真实样本没有直接标注拨片方向。77 次检出中，76 次在前 25 毫秒到后 85 毫秒范围内有至少两根弦起音。以至少三根弦、起音跨度至少 12 毫秒、弦序与起音时间相关系数绝对值至少 0.75 为条件，可间接核对 51 次方向，其中 44 次相符（两组分别为 30/36 和 14/15）。这种核对无法衡量漏检，不能当作真实扫弦方向准确率。

可从上述数据集取 train 分割的第 36、38、40、48、60、72、84、96 行（从 0 计数），按曲目标识核对。将每段 WAV 和含 `track_id`、`tempo_bpm`、`beats_s`、`notes` 的同名 JSON 放在一起，编译测试后运行 `python tools/check_guitarset.py 录音1.wav 录音2.wav`。项目未打包这些外部录音。

## 原有音高回归

使用同一组合成波形对比原版源码与新版。每 10 毫秒检查一帧，误差小于 50 音分记为命中，漏检也计为错误。音阶覆盖 C2 到 D6 共 51 个音，每个音取中间 300 毫秒。后两项使用连续的 250 毫秒短音，每个音取中间 17 帧。

| 合成场景 | 原版命中帧数 | 新版命中帧数 |
| --- | ---: | ---: |
| 常规谐波 | 1320 / 1530 | 1530 / 1530 |
| 高次谐波丰富 | 1050 / 1530 | 1530 / 1530 |
| 基频弱、偶次谐波强 | 510 / 1530 | 1530 / 1530 |
| 高低音量交替，带噪声 | 660 / 1530 | 1530 / 1530 |
| 连续八度跳进 | 442 / 884 | 884 / 884 |
| 已知伴奏轨，按 25% 振幅混入人声轨 | 406 / 884 | 884 / 884 |

另测了滑音起音、尾音跳变、颤音、呼吸噪声、低频干扰和电吉他串音。6 个弱基频单帧样本在 15 音分内命中的数量由 1 个增加到 6 个。麦克风回调使用模拟 PCM 数据，测试没有采集用户声音，无法据此判断真实声卡的延迟。

## 吉他和弦

根音和和弦类型均正确才算命中。前三组来自程序的 72 种指法，每段 0.8 秒，各弦随机偏差在 ±4 音分内。最后一组用独立编写的音符组合加噪声，包含同根换七和弦及挂四和弦。

| 合成场景 | 原版 | 新版 |
| --- | ---: | ---: |
| 标准调音，取每段中点 | 71 / 72 | 72 / 72 |
| 整体高 43 音分，取每段中点 | 27 / 72 | 72 / 72 |
| 整体低 36 音分，取每段中点 | 71 / 72 | 72 / 72 |
| 独立加噪和弦进行，取每段第 0.6 秒 | 4 / 12 | 12 / 12 |

额外检查了同一低音上的真实七音和第七次泛音，6 对均区分正确。在 4 分钟后的合成换弦测试中，C、G 和静音的切换均落在预期的 100 毫秒网格内。

## 变调与实际文件验证

- 44.1 kHz 采样率下升 6 个半音，12 kHz 正弦信号的输出与输入有效值之比从 0.787 变为 1.000。18 kHz 信号上移后超出可表示的频率范围，混叠残留从 −4.1 dB 降到 −80.1 dB。此项只衡量重采样，未测量主观听感。
- 项目自带的 `tests/audio_example.mp3` 共 10.933 秒。已验证人声、伴奏和原曲长度一致，17 个旋律音符的 MIDI 音高和起止时间读回一致。检测到 8 段和弦、109.8 BPM、18 个拍点、1 次扫弦，新版端到端耗时 **7.1 s**（0.65x RTF）。将样例重复四次（43.73 s）后重新分离，跨三个推理分段，有声音高检查点中 **99.1%**（此前 97.5%）与单次分析结果相差不到 60 音分。该指标衡量分段一致性。
- 静音窗口测试覆盖变调夹、补偿菜单、定位、切轨、暂停、单曲循环、结束点位于曲尾的 AB 循环和取消导入。旧版缓存升级、截断缓存修复、FLAC、APE 和单声道 MP3 测试通过。

## 如何看待结果

这些合成用例用于复现和防止已知错误。样例 MP3 缺少人工标注，无法给出真实歌曲准确率。多人同时唱、吉他转位、强混响、复杂节奏与现有 72 种和弦之外的和声仍可能误判。

优先建议收集带人工标注的真实片段，单独保留一批只用来验收。人声同时统计音高命中、漏检、无声误报和八度错误。和弦按正确覆盖的时长统计，并单独记录换弦时间误差。随后可增加按段改和弦、校正八度及保存修订的功能，方便用户修正练习谱。
