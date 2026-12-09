# RayScreen — 跑任务时只关屏幕，不休眠

一个 Windows 小工具：任务运行期间让**物理内屏彻底断电（背光真灭）**，同时让**整机保持全速运行**（风扇照转、不会进睡眠/连接待机）。任务结束或按任意键立即点亮，不改电源计划、不常驻后台。

![界面](screenshot.png)

> 接手的 AI / 开发者请先读 [AGENTS.md](AGENTS.md)：里面记录了架构、构建测试命令、踩过的坑和发布流程。

## 为什么不是「让 Windows 关屏」

这台机器是 **S0 现代待机（Modern Standby）** 机型。用常规办法关屏——`SC_MONITORPOWER` 广播、电源计划里的「关闭显示器」超时、合盖——Windows 会把「屏幕熄灭」当成「用户离开」，**立刻进入连接待机**：风扇停转、任务被冻结，内核电源事件日志里是一条 `Kernel-Power 506 原因: SC_MONITORPOWER`。

试过但无效：`SetThreadExecutionState(ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)`、Away Mode、`PowerRequest`（System/Execution）、把 `UNATTENDSLEEP` 设为 0、把 `PlatformAoAcOverride` 设为 0（需重启才生效）。

**有效做法**：不让 Windows 认为屏幕被关掉，而是**把桌面切到一块虚拟显示器**。物理内屏失去信号后由硬件自行断电（背光灭），Windows 则认为屏幕一直正常亮着，因此不会触发连接待机。

## 组成：两个 exe，免安装

| 文件 | 作用 |
| --- | --- |
| `RayScreen.exe` | 图形界面（双击运行，弹一次 UAC） |
| `RayScreen-cli.exe` | 命令行版，用来包裹长任务（管理员终端里运行） |

虚拟显示驱动的四个文件（`MttVDD.dll` / `MttVDD.inf` / `mttvdd.cat` / `vdd_settings.xml`，共约 270 KB）**已经嵌在两个 exe 里**。第一次运行（或第一次带 `--screen-off`）时，程序自己把驱动装进系统并创建 `ROOT\MTTVDD\0000` 虚拟显示器，不需要单独的执行文件、不需要安装器。把这两个 exe 复制到任何目录都能用。

虚拟显示驱动来自 [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)（MIT，已签名，安装时不要求测试签名模式），随 exe 分发，见 [THIRD-PARTY.md](THIRD-PARTY.md)。

## 使用（图形界面）

1. 双击 `RayScreen.exe`，点一次「是」（切换显示拓扑必须管理员）
2. **首次运行**会问是否安装虚拟显示器，选「是」；几秒钟完成，之后不再问
3. 勾选「开始后立即变黑屏（整机照常运行，按任意键点亮）」
4. 点「开始守护」→ 内屏立刻断电，桌面搬到虚拟屏，机器全速运行
5. 想亮屏：**按任意键**或点一下鼠标（也可以点「点亮屏幕」）
6. 任务结束点「停止守护」，或直接关窗口 —— 内屏立刻恢复

状态卡会显示「系统全速运行 · 内屏已断电（按任意键点亮）」，并计时本次守护时长。

> 注意：守护期间按键盘会点亮屏幕。如果你在同一个桌面里打字/用鼠标，屏幕会亮回来 —— 这是设计如此，不是失败。

如果虚拟显示器装不上（老系统 / 策略限制），程序会自动回退到「全黑置顶窗口盖屏」，照样不会休眠，只是背光不一定真灭。

## 使用（命令行，包长任务）

在管理员终端里：

```bat
RayScreen-cli.exe --screen-off -- cmd /c "pnpm build"
```

参数：

```
--screen-off     包裹命令期间关内屏（切到虚拟屏）
--screen-on      强制把内屏点亮（程序异常退出后抢救用）
--selftest       自检：电源请求、显示输出、虚拟屏是否可用
--vdd-info       查看内嵌驱动与虚拟显示器状态
--install-vdd    安装虚拟显示器（通常不需要手动跑）
--uninstall      移除驱动、设备与配置（exe 自己删）
-h / --help      帮助
```

返回码 = 被包裹命令的返回码。输出实时回显。

第一次带 `--screen-off` 运行时，如果还没装虚拟显示器，程序会自动安装（一次）。

### 卸载

```bat
RayScreen-cli.exe --uninstall
```

会删掉虚拟显示设备、驱动包（只删 `mttvdd` 那一个 `oemNN.inf`，不碰别的驱动）、`C:\VirtualDisplayDriver` 和 `C:\ProgramData\RayScreen`，然后提示你手动删掉 exe。也可以用图形版：`RayScreen.exe --uninstall`。

## 编译

```bat
build.cmd
```

只需要 Windows 自带的 .NET Framework 4.x 编译器（`csc.exe`），不需要 Visual Studio 或 .NET SDK。产物在 `bin\`。编译需要仓库里的 `vdd\VirtualDisplayDriver\` 目录（驱动以资源形式嵌进 exe）。

`src\app.manifest` 里声明了 `requireAdministrator`（切换显示拓扑必须提权）和 `dpiAware`（高分屏不模糊）。

## 原理

1. `Power.KeepAwake()`：`SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)` + `PowerCreateRequest`/`PowerSetRequest`（SystemRequired + ExecutionRequired），每 15 秒重申一次。
2. `VScreen.SwitchOff()`：`QueryDisplayConfig` 保存当前活动的显示路径和模式，然后 `SetDisplayConfig` 只保留名字含 `VDD` 的那条活动路径 → 桌面搬到虚拟屏，物理内屏没有信号。
3. `WakeHook`：`WH_KEYBOARD_LL` + `WH_MOUSE_LL` 全局钩子，任意按键或鼠标左/右键按下 → 立即 `VScreen.Restore()` 按原配置恢复内屏。
4. 停止/关闭窗口/异常退出前都会 `Restore()`，另有 `--screen-on` 兜底（直接重新点亮第一条非虚拟屏）。
5. 没装 VDD 时自动回退到旧的黑窗方案（不影响「不休眠」这一基本功能）。

## 已知限制

- 切换显示拓扑需要管理员权限，所以每次启动都会弹一次 UAC（便携形态不再用计划任务绕开）。
- 第一次安装虚拟显示器需要几秒，且只做一次；`--uninstall` 需要管理员。
- 切换到虚拟屏后，屏幕上是黑的，你的窗口其实在虚拟屏上 —— 所以用「按任意键点亮」而不是「点按钮」（按钮在黑屏上看不见）。
- 虚拟屏激活期间如果有远程软件（UU 远程/向日葵）接入，看到的是虚拟屏画面，属正常。
- 电池供电时的合盖动作仍是「睡眠」，与工具无关；需要的话用 `powercfg` 单独改。

## 目录

```
RayScreen
├─ bin/                 编译产物（GUI + CLI）
├─ src/RayScreen.cs     主源码（界面、电源、显示、命令行）
├─ src/Vdd.cs           虚拟显示驱动：内嵌、安装、卸载
├─ src/app.manifest     管理员 + DPI 清单
├─ src/make_icon.py     生成 app.ico（Pillow）
├─ vdd/                 驱动源文件（编译时嵌入 exe，不随包分发）
├─ tests/               探针与自动化测试源码
├─ build.cmd            一键编译
└─ screenshot.png       界面截图
```

## 协议

MIT License —— 随便用、随便改，保留版权声明即可，见 [LICENSE](LICENSE)。

`vdd/` 里的虚拟显示驱动来自 [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)（itsmikethetech，同样是 MIT，驱动已签名，安装时不要求测试签名模式），详见 [THIRD-PARTY.md](THIRD-PARTY.md)。
