# Sound2Max PC — 小米 Sound 2 Max Windows 电脑无线音箱 / 虚拟声卡（AirPlay 2）

> Turn **Xiaomi Sound 2 Max** (`OH1M`, and compatible AirPlay 2 speakers) into a native **Windows AirPlay 2 wireless audio output / virtual sound card** — zero-dependency ~123 KB native C# (.NET 4.8) sender with lossless 48 kHz ALAC & AAC, low-latency buffer, and real-time telemetry.

把 **小米 Sound 2 Max（Xiaomi Sound 2 Max）**（型号 `OH1M`，兼容大多数 AirPlay 2 音箱）变成 **Windows 电脑原生无线声音输出设备**：在系统音量输出列表中直接选择 **`Xiaomi Sound 2 Max (AirPlay 2)`**，电脑音频即可通过局域网 **AirPlay 2** 实时无线推流至小米音箱，像本地有线音箱一样无缝播放。

核心客户端采用纯原生 C#（Windows 10/11 内置 **.NET Framework 4.8**，免装 SDK/Python），编译出的单文件 **`Sound2Max.exe` 仅 ~123 KB**，零第三方 DLL 依赖。

---

## 核心特性

- **原生系统输出设备**：搭配 WHQL 签名的 VB-CABLE 虚拟声卡驱动，安装脚本自动重命名播放端点为 `Xiaomi Sound 2 Max (AirPlay 2)` 并隐藏多余的 `CABLE In 16ch`，同时保留原有默认输出和默认麦克风。
- **4 档实时码率切换**（零重启、自动记忆）：
  - `192k` / `320k`：**48 kHz AAC-LC**（直接调用 Windows 内置 Media Foundation 编码器，弱网 / 2.4G 拥堵下极流畅）
  - `16-bit` *(默认)* / `24-bit`：**48 kHz 无损 ALAC**（逐比特 Verbatim ALAC 零重采样直通）
- **3 档低延迟播放缓冲**：支持 **`150ms` 极速 / `250ms` 低延迟 / `500ms` 稳态** 实时切换。
- **实时链路与电平监控**：柔和阻尼 L/R 立体声 RMS 电平表（带 Peak-Hold）+ 分贝读数 + 音箱当前 IP + 实时 **链路 RTT / 抖动 / 实际码率 / 丢包重传计数**（仅浮窗展开时渲染，收起零开销）。
- **零麦克风隐私图标 + 抗卡顿**：采用 **WASAPI Loopback + 播放期静音 Render 时钟保活**，彻底不占用任何录音/麦克风端点（不触发 Windows 11 麦克风图标），同时保持精确 10ms 采集节拍。
- **自适应系统外观**：实时跟随 Windows 深/浅色模式与系统强调色（`DWM AccentColor`），通透 WPF Acrylic 毛玻璃卡片；`自启` 按钮读写标准 `HKCU\...\Run` 注册表项。
- **高鲁棒性**：多物理网卡 mDNS (`_airplay._tcp.local`) 自动发现（自动跳过 Clash/Mihomo 等 TUN 虚拟网卡，支持 `oh1m.local` DNS 兜底）、休眠唤醒与切网自动恢复；静音 12 秒或切回本地输出时自动 `TEARDOWN` 释放音箱，多台电脑互不抢占。

---

## 快速开始（从源码零依赖编译）

Windows 10 / 11 自带 `.NET Framework 4.8` 编译器（`csc.exe`），无需安装 Visual Studio、.NET SDK 或 Python：

### 1. 编译原生主程序

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\native\build.ps1
```

几秒内会在仓库根目录生成约 **123 KB** 的 `Sound2Max.exe`。

### 2. 安装虚拟声卡驱动（首次使用）

1. 前往 [VB-Audio 官网](https://vb-audio.com/Cable/) 下载官方免费虚拟声卡驱动包 `VBCABLE_Driver_Pack*.zip`；
2. 解压到仓库目录的 `driver\vbcable\` 下（确保存在 `driver\vbcable\VBCABLE_Setup_x64.exe`）；
3. 以管理员权限运行安装脚本（自动装驱动、重命名端点、隐藏 `CABLE In 16ch`、保留原默认音频设备）：
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\install_driver.ps1
   ```

### 3. 启动与使用

- 双击 `Sound2Max.exe`（或 `start_tray.vbs`）启动系统托盘图标；
- 在 Windows 任务栏声音输出列表中选择 **`Xiaomi Sound 2 Max (AirPlay 2)`**；
- 左键或右键点击托盘图标弹出控制卡片：
  - 拖动胶囊滑块 / 滚轮调节音箱硬件音量，点击左端小喇叭一键静音；
  - 实时切换 **音频码率**（`192k` / `320k` / `16-bit` / `24-bit`）与 **播放缓冲**（`150ms` / `250ms` / `500ms`）；
  - 点击 **`自启`** 开关开机自启（高亮即开启），**`测试音`** 验证出声，**`断开`** 立即释放音箱。

---

## 命令行参数

默认通过 mDNS 自动发现同局域网下的 `Sound 2 Max`（或 `model=OH1M`）。如需连接其他 AirPlay 2 音箱或手动指定设备，可传参：

```powershell
.\Sound2Max.exe --name "Sound 2 Max"     # 按名称模糊匹配 mDNS 设备
.\Sound2Max.exe --host 192.168.1.50      # 指定兜底 IP
.\Sound2Max.exe --mac AA:BB:CC:DD:EE:FF  # 按设备 MAC 精准锁定
.\Sound2Max.exe --format 48k16           # 指定初始码率: aac192 | aac320 | 48k16 | 48k24 | 44k16
.\Sound2Max.exe --latency 250            # 指定初始播放缓冲 (100~2000 ms)
.\Sound2Max.exe --volume 60              # 指定初始音量 (0~100)
.\Sound2Max.exe --idle 12                # 静音自动释放秒数
.\Sound2Max.exe --test-chime             # 播放测试提示音并退出
.\Sound2Max.exe --list-devices           # 列出 WASAPI 音频端点
```

---

## 仓库结构

```text
sound2max-pc/
├── native/                 # 原生 C# (.NET Framework 4.8) 主程序源码（推荐）
│   ├── Crypto.cs           # RFC 8439 ChaCha20-Poly1305、HKDF-SHA512、SRP-6a 3072-bit、TLV8
│   ├── BPlist.cs           # Apple Binary Plist (bplist00) 编解码
│   ├── MfAacEncoder.cs     # Windows Media Foundation AAC-LC 编码器封装
│   ├── AirPlay2.cs         # HAP Transient Pairing、加密 RTSP、NTP 同步、丢包重传、无损 ALAC / AAC
│   ├── WasapiBridge.cs     # CoreAudio WASAPI Loopback + 静音保活 + 32-tap Blackman-Sinc 重采样
│   ├── TrayApp.cs          # WPF Acrylic 毛玻璃浮窗、实时遥测与系统托盘
│   └── build.ps1           # 免 SDK 一键编译脚本
├── installer/              # 跨机便携安装 / 无痛原地升级 / 卸载脚本模板
├── airplay2.py             # Python 原型版：AirPlay 2 推流引擎
├── bridge.py               # Python 原型版：虚拟声卡桥接
├── tray_ui.py              # Python 原型版：tkinter 托盘控制卡片
├── install_driver.ps1      # 本机驱动安装与端点命名脚本
├── uninstall_driver.ps1    # 本机一键卸载脚本
├── start_tray.vbs          # 无窗口启动托盘脚本
├── start_console.bat       # Python 原型版控制台启动脚本
└── sound2max.ico           # 多分辨率应用图标
```

---

## 致谢与许可

- 本仓库源代码采用 [MIT License](./LICENSE) 开源。
- 虚拟声卡驱动需用户自行从官网获取 **VB-CABLE**（[vb-audio.com/Cable](https://vb-audio.com/Cable/)），VB-CABLE 为 Vincent Burel 出品的免费捐赠软件（Donationware），本仓库不包含其二进制文件。

