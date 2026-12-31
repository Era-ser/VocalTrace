# 声迹 · VocalTrace 使用说明

Windows 人声分离、音高识别、吉他伴奏分析与实时测音练习助手。

## 开始使用

1. 双击 `VocalTrace.exe` 启动。程序读取同目录的 `NAudio.dll`、`NVorbis.dll`、`engine\` 和 `models\` 文件夹。适用于 Windows 10/11 x64（.NET Framework 4.8），使用本机音频输出。全部模型在本机离线推理，运行时无需联网、Python 或独立显卡；若具备支持 DirectML 的显卡，人声分离会自动启用 GPU 加速。
2. 点击「导入歌曲」或一次拖入一首或多首本地 MP3、FLAC、APE、OGG、WAV、M4A 到窗口（原生支持 16/24/32-bit 与 96/192 kHz 高解析无损 FLAC、Monkey's Audio APE 及 Ogg Vorbis / Ogg FLAC；加密平台格式如 `.mflac`/`.mgg`/`.ncm`/`.kgm` 需先转换为标准未加密音频）。
   - 正在播放歌曲时继续拖入新歌不会打断当前播放，新歌会自动加入右侧「播放列表」并在后台排队预分析；播完当前曲目后可按顺序/列表循环自动切歌秒播。
   - 分析结果默认缓存在 `%LocalAppData%\VocalTrace\Cache`（每首约 4 分钟的歌曲因包含原曲/人声/伴奏三轨无损 WAV，约占 120–130 MB），可在播放列表底部查看总占用、一键打开目录或清理缓存。
   - 首次打开旧版缓存会复用已有音轨和兼容的和弦结果，自动更新人声音高、节拍和扫弦，无需手动清空缓存。
   - 人声分离默认使用 **UVR-MDX-NET**（`models/Kim_Vocal_2.onnx`）并通过 **DirectML GPU**（`engine/dml/`）动态批处理双缓冲加速；初始化失败或缺少 DirectML 文件时自动回退至 CPU 版 `engine/onnxruntime.dll`，缺少 `Kim_Vocal_2.onnx` 时自动回退至 Spleeter 双轨模型。
   - 歌名上方的引擎状态反映实际激活的音高跟踪组合（默认 **`RMVPE + SwiftF0 + YIN`**，缺失模型时按 **`RMVPE + SwiftF0 → SwiftF0 → CREPE-Tiny → YIN`** 逐级回退）。实时麦克风与电脑内录始终使用低延迟纯 YIN。
   - 如果文件本身是清唱或干声，可点击「导入干声」跳过分离。需要分析吉他伴奏时请用「导入歌曲」并选择带伴奏的录音。
3. 试听音轨支持在「原曲」「人声」「伴奏」（卡拉 OK 模式）之间无缝切换。
4. 播放滚动采用 **DWM VSync 垂直同步**、**PLL 锁相环时钟** 与 **2-Tile 不透明滚动缓存**，高分辨率（1080p/2K）全层满载仍可稳定低开销渲染。

## 实时测音（麦克风 / 电脑内录）与音阶参考线

点击顶部「实时测音 ▾」即可在不播放音频文件的情况下直接进行低延迟音高识别：

- **输入源：麦克风**：使用低延迟纯 YIN 算法采集麦克风人声并实时滚动绘制音高曲线、当前音名与频率。
- **输入源：电脑内录（系统声音）**：基于 **WASAPI Loopback** 实时捕获电脑正在播放的系统音频（网页、播放器等）进行音高追踪。
  - 可在菜单中指定具体的内录播放设备或麦克风设备。
  - 支持开启「**内录中置人声优先（抑制左右伴奏）**」，通过 Mid-Side 抑制左右声道立体声伴奏；纯乐器或单声道内录时可关闭。
- **音分调音条**：顶部实时显示 `-50¢ .. +50¢` 音分偏移指示条，辅助校准音准。
- **音阶参考线（「音阶 ▾」）**：支持 **关闭音阶参考线 / 自然大调 / 自然小调 / 大调五声 / 小调五声 / 十二半音** × **12 个调性主音**，在谱面上绘制音阶参考线，并可联动当前歌曲调性或首调简谱。

## 跟唱打分、循环练习与吉他伴奏

1. **麦克风跟唱**：播放歌曲时点击「麦克风跟唱」开启实时收音。绿色表示与参考音相差不超过 35 音分，珊瑚红表示偏高或偏低，蓝色表示当前位置没有参考音。只在麦克风与原唱都检测到音高时计分，漏唱不会扣分。
   - 建议戴耳机减少外放串音。程序会自动补偿分析窗口与滤波延迟；如果跟唱曲线仍整体落后，可从「音名 ▾」进入「跟唱额外延迟补偿」，从 25 ms 起逐档试调（最大 300 ms，默认 0 ms，仅本次启动有效）。
2. **AB 循环、变速与变调**：点击「AB: 设A点」或按快捷键 `A` / `B` / `C` 设置片段循环，配合底部「速度（0.6x–1.25x）」与「变调（-6 至 +6 半音）」反复练唱高音或难点段落。
3. **吉他和弦、拍点与扫弦（「吉他 ▾」）**：
   - 歌名上方显示估计的原曲速度（BPM）。浅蓝虚线是拍点，扫弦轨上的金色 `↓` 为下扫，蓝色 `↑` 为上扫，箭头越长估计力度越大。拍点和扫弦分别检测，保留切分和抢拍、拖拍。
   - 可将 `tests/strum-demo.wav` 拖入程序试用（合成的 120 BPM C-G-Am-F 扫弦示例）。扫弦轨和和弦轨可独立开关。
   - 从伴奏轨估算调音偏差与调性，结合低音和各音级能量识别大/小三和弦、属七、小七、大七与挂四（sus4）共 72 种常用和弦。
   - 支持「变调夹 (Capo 0–7)」指法自动换算与智能推荐，并与「变调 (+/- 半音)」实时联动。
   - 支持导出「吉他和弦伴奏谱 (.txt)」与「人声旋律 + 钢弦吉他伴奏双轨 MIDI (.mid)」。默认给未检出扫弦的和弦段补一次下扫，可在「吉他」菜单中关闭。
4. **歌词逐字匹配（「歌词 ▾」）**：
   - 原生支持逐字增强 LRC（`<mm:ss.xx>`）、ASS 卡拉 OK（`\k`）、MusicXML 内嵌 `<lyric>`，以及普通行级 `.lrc` 和无时间戳纯文本 / ChordPro 歌词（支持日文假名拍注音如 `突然(とつぜん)`）。
   - **声学快速对齐**：导入普通 `.lrc` 时，自动结合 `voice.wav` 起音包络与音符边界将每个字贴附到音高条上。
   - **AI 语音精准对齐（SenseVoice）**：使用本地 `models/sense-voice/model.int8.onnx` 多语种 CTC 模型（支持中/日/英/粤语），可对无时间戳纯文本执行强制逐字对齐，或直接「AI 自动听写歌词并匹配音高」。
   - 在旋律谱面上右键对应音节可微调文字与起止时间（±50 ms），自动写入缓存并支持导出增强 `.lrc` 与随 MIDI 写入 Lyric 事件。
5. **标准对照谱（「对照谱 ▾」）**：
   - 「在线搜原谱」自动读取音频内嵌标签（ID3v2 / FLAC Vorbis / APEv2）或清理文件名，一键打开 Songsterr、Ultimate Guitar、U-FRET、MuseScore、有谱么、J-Total Music 搜索原谱。
   - 支持导入或拖入标准 MIDI（`.mid`）、MusicXML（`.musicxml` / `.xml` / `.mxl`）、和弦时间标注（`.lab` / 导出的 `.txt`），或粘贴 ChordPro（`[Am]歌词`）与两行和弦谱。
   - 以紫色虚线音符与「对照和弦」轨叠加显示，高亮不一致和弦段，提供 ±50¢ 命中率、八度差、漏检率与和弦一致率统计。
   - 支持在和弦轨右键一键采用对照谱和弦、手动修改、切分或合并；在旋律区右键可对单个音符或 AB 区间执行升/降八度（±12 半音）与清除误检音符，修订结果自动持久化到缓存。
6. **显示与导出（「音名 ▾」 / 「导出 MIDI」）**：支持在标准音名（C4/D4）与首调简谱（`1=C` 至 `1=B`）间切换，开关左侧钢琴键条；导出的单轨/双轨 MIDI 均保留原曲时间并应用当前变调。

## 常用快捷键

- `Space`：播放 / 暂停
- `Left` / `Right`：后退 / 前进 1 秒
- `Ctrl+L`：打开 / 收起播放列表
- `Ctrl+Left` / `Ctrl+Right`（或 `PageUp` / `PageDown`）：上一首 / 下一首
- `A` / `B` / `C`：设置 A 点 / 设置 B 点 / 清除 AB 循环
- `Ctrl+O`：导入歌曲（支持一次多选加入播放列表）

## 源码结构

- `src/Analysis.cs`：MP3/FLAC/APE/OGG/WAV/M4A 解码（集成 Xiph FLAC、Monkey's Audio、NVorbis Ogg Vorbis、24/32-bit Hi-Res 归一化及平台加密格式校验）、并发分析调度与 SHA-256 本地缓存。
- `src/MdxSeparator.cs`：纯 C# 实现的 UVR-MDX-NET 双实数 STFT/ISTFT 与 DirectML GPU 动态批处理双缓冲推理（含自动 CPU 回退）。
- `src/Pitch.cs`、`src/NeuralPitch.cs`、`src/RmvpeSession.cs`、`src/SwiftF0Session.cs`、`src/CrepeSession.cs`：`RMVPE + SwiftF0 + YIN`（含 `CREPE-Tiny` 回退）候选融合、串音抑制、Viterbi 解码与音符分段。
- `src/Rhythm.cs`、`src/RhythmCache.cs`：多频段起音分析、拍点跟踪、和弦音起音顺序与扫弦方向估计。
- `src/Transport.cs`：立体声 WSOLA 变速、带限重采样变调、PLL 锁相环播放时钟与 AB 区间循环。
- `src/Microphone.cs`：麦克风跟唱评分、纯 YIN 实时测音、WASAPI Loopback 电脑内录（含抗混叠重采样与中置人声优先）以及音阶参考线定义。
- `src/Lyrics.cs`、`src/SenseVoiceSession.cs`、`src/LyricAligner.cs`：多种歌词格式解析与声学 / SenseVoice CTC 逐字强制对齐及自动听写。
- `src/Chords.cs`：双频段色度、Krumhansl-Schmuckler 调性识别、73 态 Viterbi 和弦解码、72 种吉他指法库、Capo 智能推荐与文本谱导出。
- `src/ReferenceScore.cs`、`src/ScoreDialogs.cs`：标签读取、谱站搜索链接、多格式对照谱解析、对比评测与修订弹窗。
- `src/Timeline.cs`、`src/Studio.cs`、`src/Playlist.cs`：WinForms 自绘滚动时间轴（DWM VSync + 2-Tile 缓存）、实时测音与音分调音条、音阶参考线、吉他指法浮窗、播放列表与右键修订菜单。
- `src/Midi.cs`：单轨人声旋律 MIDI 与双轨（人声 + 钢弦吉他扫弦伴奏）MIDI 导出。

## 重新编译与验证

在装有 .NET Framework 4.8 的 x64 Windows 上：

1. 若缺少编译依赖，运行 `powershell -ExecutionPolicy Bypass -File tools\setup_deps.ps1` 自动拉取并校验 `NAudio.dll`、`NVorbis.dll`。
2. 关闭主程序后运行 `build.cmd` 编译（编译成功才会替换 `VocalTrace.exe`）。
3. 运行 `test.cmd` 重建并执行全量分析测试与界面回归测试（运行 `test.cmd --analysis` 仅执行分析测试）。

详细评测数据与基准测试方法见 [BENCHMARKS.md](BENCHMARKS.md)。
