# NAudio

NuGet 包引用（不复制源码）：`NAudio.Core 3.4.0` + 平台输出包 `NAudio.Wasapi` / `NAudio.WinMM` 3.4.0（Windows）与 `NAudio.Alsa` 3.4.0（Linux）。音频预览的输出端：Windows 用 WASAPI 共享模式渲染（不可用时回退 `WaveOutEvent`），Linux 用 ALSA（`AlsaOut`）。

- 项目：https://github.com/naudio/NAudio
- 许可证：MIT（3.x 起；2.x 为 MS-PL），全文见 https://licenses.nuget.org/MIT
- 来源：nuget.org（https://api.nuget.org/v3/index.json）
- 平台包：https://www.nuget.org/packages/NAudio.Wasapi 、https://www.nuget.org/packages/NAudio.WinMM 、https://www.nuget.org/packages/NAudio.Alsa
- Linux 运行要求：`NAudio.Alsa` 仅在运行期 P/Invoke 系统 `libasound.so.2`，不随本应用分发 libasound；目标系统需安装 `libasound2t64`（Ubuntu 24.04+）或 `libasound2`，并通过 ALSA 默认 PCM（通常由 PipeWire/PulseAudio 的 ALSA 插件接管）输出。
