# DF 口琴自动演奏器（DF Harmonica Bot）v2.0

把 MIDI 文件（或 MIDI 键盘）变成《三角洲行动》口琴的按键与鼠标操作，自动吹奏。
v2.0 已全面重构为 **`.NET 8 + Avalonia UI 11 (Skia) + CommunityToolkit.Mvvm + DryWetMidi 8`** 分层架构：修复 24 项核心与界面缺陷，新增内置口琴簧片 DSP 音源试听、实时指法键盘、迷你钢琴卷帘时间轴、异步无阻塞日志与全套自动化测试。

> **⚠️ 免责声明**
> 本项目是非官方的个人学习/自用工具，与游戏开发商、发行商没有任何关系，也不包含任何游戏素材。
> 它只做一件事：**模拟键盘与鼠标输入**（Windows `SendInput`）。不读写游戏进程内存、不注入代码、不修改游戏文件、不联网。
> 但在**在线对局**里使用自动输入可能违反游戏用户协议，**可能导致封号**，后果由使用者自负。请只在**练习场、自定义房间、单机/离线场景**使用。
> 同类工具已有因版权方投诉而下架的先例（见文末致谢），请自行评估风险。

---

## 一、游戏里的口琴怎么按（本工具的映射模型）

| 游戏内 | 按键 |
|---|---|
| 音位（自然音） | `Z X C V B N M` = 中音 **do re mi fa sol la si**；`,` = **高音 do** |
| 降八度 | **按住鼠标左键**（整排降一个八度） |
| 升八度 | **按住鼠标右键**（整排升一个八度） |
| 升半音（#） | **按住鼠标中键** |

* 可演奏范围：**低音 do ~ 高高音 #do**（38 个半音，全部半音齐备）。
* 修饰键是「按住生效」且可叠加：`右键 + 中键 + ,` = 高高音 #do。
* 单音乐器：一次只响一个音（后按的音顶掉前一个）；**长按 = 延音**，点按 = 短音。

> 来源与逐条对照见 **[docs/按键模型来源.md](docs/按键模型来源.md)**。
> 三个独立来源都写明「**左键 = 降调、右键 = 升调**」。如果你的客户端是反的，勾选界面上的「反转鼠标：左键=升八度、右键=降八度」即可。

---

## 二、v2.0 核心优化与主要改进

### 引擎与架构升级
* **GUI 引擎迁移**：告别旧版 `.NET Framework 4.7.2 + WPF + Caliburn.Micro + MaterialDesignThemes + Costura.Fody`，升级至 **`.NET 8 + Avalonia UI 11.3 (Skia)`** + **`{CompiledBinding}` 零反射绑定** + **`CommunityToolkit.Mvvm` 源码生成**，空闲 CPU 接近 0%，不抢游戏资源。
* **原生单文件发布**：采用 .NET 8 官方 `PublishSingleFile`，淘汰 Fody IL 织入。
* **分层可测架构**：拆分为 `Core`（跨平台乐理/排程/DSP/CLI）、`Platform.Windows`（原生 SendInput/FocusGuard/Hotkey/waveOut/MIDI）、`App`（Avalonia 双栏 Studio 界面）、`Tests`（xUnit + Avalonia Headless UI 测试）。
* **零分配核心优化**：38 半音候选表与修饰键按钮数组全静态预计算（O(1)）；指法 DP 使用紧凑一维数组与栈缓冲，彻底消除中间堆分配。

### 关键 Bug 修复
* **修复暂停/失焦/Seek 后修饰键丢失（跑八度/漏半音）**：恢复播放或拖动进度后自动对齐目标鼠标修饰键并等待 `LeadMs` 提前量。
* **修复修饰键切换同刻冲突**：`KeyUp → MouseUp → MouseDown → KeyDown` 4 种切换均严格满足物理 `GapMs`/`LeadMs` 间距；修复首音无前驱却被虚假推迟的问题。
* **修复播放时间轴累积漂移 & 定时器泄露**：改用单调锚点时钟 + 自适应休眠 + 最后 1.5ms `SpinWait`；`timeBeginPeriod(1)` / `timeEndPeriod(1)` 严格引用计数配对。
* **修复默认 `FoldOctaves=true` 时「自动移调」恒返回 0**：改为优先最小化折叠前超音域音数（保留 `--best-reference` 与黄金样本 100% 一致）。
* **修复实时 MIDI 安全性与连奏**：实时演奏严格受 `FocusGuard` 保护；完整支持 `NoteOn(vel=0)` 与 Last-Note-Priority 连奏栈。
* **修复试听残音与时间单位错乱**：内置低延迟 **口琴簧片 DSP 合成器（44.1kHz waveOut）** 作为默认试听后端；系统 MIDI 合成器后端重构为线程安全并仅补发真实活跃音 `NoteOff`；进度条单位与速度倍率完全对齐且支持 `>= 60` 分钟不回绕。
* **修复 Win32 前台检测与急停响应**：改用 `(HWND, PID)` 短 TTL 缓存 + `QueryFullProcessImageNameW`（永不缓存失败空串）；`ReleaseAll` 单次批量 `SendInput` 原子释放；F7 紧急停止在独立消息线程直连执行，零 UI 延迟。
* **修复界面与配置缺陷**：推荐音轨真正显示 `★`、过滤 Format 0 混合音轨的 Ch.9 鼓组、手改毫秒参数即时切换档位为「自定义」、`NaN`/`Infinity` 安全夹紧、原子保存 `settings.ini`、2MB 自动轮转异步日志、修复 Debug/Release 清单配置并升级 `PerMonitorV2` 高 DPI。

### 新功能
* **Skia 实时口琴键盘**：同步高亮 `Z..M ,` 音位键与鼠标三键，支持锁定修饰态与鼠标点击单音试吹。
* **Skia 迷你钢琴卷帘时间轴**：直观显示排程后的音符轮廓与播放指针，支持点击跳转。
* **双试听后端切换**：默认内置口琴簧片 DSP 音源（解决系统 GS 软波表无声/高延迟问题），可切换系统 MIDI 合成器。
* **可自定义全局热键**：独立展示每项热键注册状态，支持运行中修改重绑。
* **拖放与最近文件 / 深浅主题切换 / 导出试听 MIDI / 快捷速度按钮**。

---

## 三、快速开始

1. **以管理员身份**运行 Release 版（游戏以管理员运行时，Windows UIPI 会拦截非提升进程的模拟按键）：
   * Release 版内置 `app.manifest`（`requireAdministrator` + `PerMonitorV2`）。
   * Debug 版内置 `app.dev.manifest`（`asInvoker`），仅用于开发/自测。
2. 点「打开 MIDI…」或直接把 `.mid/.midi/.kar/.rmi` 拖进窗口。
3. 在「音轨」列表勾选要吹的轨：**★ 是自动推荐的主旋律轨**；默认勾选「过滤 Ch.9 鼓组」。
4. 建议先点 **「试听」** 用内置口琴音源听一遍实际会按出去的旋律（只出声，不发送按键）。
5. 点「播放」→ 切到游戏、开出口琴，自动吹奏。
6. 紧急停止：**F7**（零延迟停止并批量松开全部按键）。

---

## 四、命令行自测与黄金样本校验

```bash
dotnet run --project src/DFHarmonicaBot.App -c Release -- --keys
dotnet run --project src/DFHarmonicaBot.App -c Release -- --selftest
dotnet run --project src/DFHarmonicaBot.App -c Release -- --dryrun docs/示例-音阶与半音.mid
dotnet run --project src/DFHarmonicaBot.App -c Release -- --mapnotes <notes.csv> --csv result.csv --fold --best
dotnet run --project src/DFHarmonicaBot.App -c Release -- --previewfile docs/示例-音阶与半音.mid
# 以下仅 Windows：
DFHarmonicaBot.exe --loopback      # 真实 SendInput 注入并读回校验（请勿在游戏前台运行）
DFHarmonicaBot.exe --previewtest   # 系统 MIDI 合成器自测
```

与 Dr-hydra/Delta-Force-Harmonica 5 份黄金样本（512 输入音 / 423 可演奏音）逐音交叉验证：

```bash
python3 tools/verify-fixtures.py
```

---

## 五、从零编译与打包

环境要求：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（跨平台编译与测试无需安装额外 NuGet 还原脚本）。

```bash
# 编译
dotnet build DFHarmonicaBot.sln -c Release

# 运行全部单元测试 + Avalonia Headless UI 测试
dotnet test DFHarmonicaBot.sln -c Release

# 发布 Windows x64 单文件便携版（框架依赖，需 .NET 8 Desktop Runtime，体积更小）
dotnet publish src/DFHarmonicaBot.App/DFHarmonicaBot.App.csproj \
  -c Release -r win-x64 --no-self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64

# 如需免安装运行时的独立单文件版（内置压缩）：
dotnet publish src/DFHarmonicaBot.App/DFHarmonicaBot.App.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o publish/win-x64-sc
```

---

## 六、代码结构

```text
src/
  DFHarmonicaBot.Core/              跨平台核心层（net8.0，零 UI/Win32 依赖）
    Harmonica/                      键位表 O(1)、平铺 DP 优化器、无冲突排程器、演奏引擎
    Input/IInputBackend.cs          输入后端抽象
    Midi/                           宽容 MIDI 加载缓存、口琴簧片 DSP 合成器、试听接口
    Services/                       原子 SettingsStore、异步轮转 RollingLogger、平台接口
    Cli/SelfTestRunner.cs           --keys / --selftest / --dryrun / --mapnotes / --previewfile / --loopback
  DFHarmonicaBot.Platform.Windows/  Windows 原生后端（SendInput 批量注入、FocusGuard、Hotkey、waveOut、DryWetMidi）
  DFHarmonicaBot.App/               Avalonia UI 11 Studio 桌面应用与 CLI 入口
    Controls/                       Skia 实时口琴键盘、迷你钢琴卷帘时间轴
    Converters/                     NumericUpDown 数值转换器
    ViewModels/MainViewModel.cs     CommunityToolkit.Mvvm 主逻辑
    Views/MainWindow.axaml(.cs)     双栏三分页界面
tests/
  DFHarmonicaBot.Tests/             xUnit 单元测试 + Avalonia.Headless.XUnit UI 测试
tools/
  verify-fixtures.py                黄金样本逐音交叉验证脚本
.github/workflows/build.yml         CI（Linux 测试 + 黄金样本 + Windows 单文件构建）
```

---

## 七、致谢

* [ianespana/ShawzinBot](https://github.com/ianespana/ShawzinBot)（MIT）—— 最初版本（v1）的起点。
* [Dr-hydra/Delta-Force-Harmonica](https://github.com/Dr-hydra/Delta-Force-Harmonica) —— 口琴键位、指法动态规划代价模型、输入兼容档位、45ms 和弦窗口参考及黄金样本来源（运行时下载，未随本仓库分发；该仓库未声明开源许可证）。
* [ChickenD233/harmonica-auto-player](https://github.com/ChickenD233/harmonica-auto-player) —— 物理毫秒时序经验参考（已停止维护）。
