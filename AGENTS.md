# AGENTS.md — 给接手的 AI / 开发者

这是一份**交接文档**：读完这一页就能安全地改代码、跑测试、重新打包发布。人类向的介绍看 [README.md](README.md)。

> 1.1.0 起改为**便携 exe 形态**：驱动嵌进 exe、首次运行自装、`--uninstall` 自清；旧的 `install.cmd / uninstall.cmd / ray.cmd` 已从仓库删除。

---

## 1. 这个项目在解决什么

目标：Windows 上跑长任务时**只关屏幕、不休眠**。

难点在于这台机器（联想/机械革命笔记本，NVIDIA RTX 5070 Ti Laptop + AMD 610M，Windows 11 `10.0.26300`）是 **S0 现代待机（Modern Standby）** 机型：

> **任何「让 Windows 认为屏幕关了」的操作，都会立刻触发连接待机**（风扇停、任务冻结、内核事件 `Kernel-Power 506 原因: SC_MONITORPOWER` / `Input Keyboard` 唤醒 507）。

已经**实测无效**的手段（不要重复尝试，浪费时间）：

| 手段 | 结果 |
| --- | --- |
| `SetThreadExecutionState(ES_CONTINUOUS \| ES_SYSTEM_REQUIRED)` | 只防睡眠，关屏仍进待机 |
| 加 `ES_DISPLAY_REQUIRED` | 仍进待机（实测进程被冻结 >120s） |
| Away Mode（`ES_AWAYMODE_REQUIRED`） | 无效 |
| `PowerCreateRequest` + System/ExecutionRequired | 无效 |
| 隐藏电源项 `UNATTENDSLEEP` 设 0 | 无效（默认 120s，改了仍睡） |
| 注册表 `PlatformAoAcOverride=0` | 有效但**需重启**才生效，当前机器不能随便重启 |
| 合盖（LIDACTION=0） | 硬件/EC 仍走 S0，用户实测会睡 |
| DDC/CI（`SetVCPFeature` 0xD6） | 显示器不支持，`GetVCPFeatureAndVCPFeatureReply` 无响应 |
| WMI 亮度 `WmiSetBrightness` 设 0 →  | 值能改，但面板背光不变（假值） |
| `SetDisplayConfig(0,NULL,0,NULL,SDC_APPLY)` | `rc=87`，系统不允许没有任何活动显示输出 |
| 复用 UU 远程的 `GameViewer Virtual Display Adapter` | 建屏由 UU 用户态软件私有接口触发，`SetupDiCreateDeviceInfo` 一律 `0xE0000205` |

**最终方案**：装一块虚拟显示器（VDD），把桌面切到它上面，物理内屏失去信号 → 面板自己断电（背光真灭）；Windows 认为屏幕一切正常，因此不进待机。

---

## 2. 代码结构

| 文件 | 内容 |
| --- | --- |
| `src/RayScreen.cs`（约 1410 行） | 主程序；`#if CLI` 分出图形版/命令行版两个入口 |
| `src/Vdd.cs`（约 450 行） | 虚拟显示驱动：内嵌资源、`pnputil`、SetupAPI 建根设备、卸载、状态描述 |
| `src/app.manifest` | `requireAdministrator` + `dpiAware` |
| `vdd/VirtualDisplayDriver/` | 驱动源文件，编译时以 `/resource:` 嵌入两个 exe（**不随发布包分发**） |
| `tests/` | 探针源码与历史测试日志（不参与编译） |

`RayScreen.cs` 里的类型：

| 类型 | 作用 |
| --- | --- |
| `Native` | P/Invoke 汇总（`SetThreadExecutionState`、`SendMessage`、`CommandLineToArgvW`、钩子等） |
| `Power` | 保活：`KeepAwake()` / `Release()` / `Reassert()`；记录 `DisplayRequiredActive` 等状态 |
| `Brightness` | WMI 亮度（`root\WMI` `WmiMonitorBrightness`），保留作旧方案回退 |
| `Blanker` | 回退方案：全黑置顶窗口盖屏（没有 VDD 时用） |
| `VScreen` | **核心**：`SwitchOff(out err)` 只保留名字含 `VDD` 的活动显示路径；`Restore()` 按保存的配置还原；`RecoverInternal()` 点亮第一块非 VDD 屏 |
| `WakeHook` | `WH_KEYBOARD_LL` + `WH_MOUSE_LL` 全局钩子，任意键/鼠标键触发 `OnWake` |
| `MainForm` | 界面（自绘圆角按钮、状态卡、计时） |
| `Cli` | 命令行入口：`RunMain` 解析参数、`RunCommand` 包裹任务、`TaskHost` 计划任务代理（旧形态遗留，可不用） |
| `Vdd`（`src/Vdd.cs`） | `Installed` / `Describe()` / `Install(out msg)` / `Uninstall(out msg)` |

关键行为：

- `Program.Main(string[] args)`：先处理 `--install-vdd` / `--uninstall`（MessageBox 报结果，不加载界面）；然后若 `!Vdd.Installed` 弹一次「是否安装虚拟显示器」；最后进 `MainForm`。
- `MainForm.Start()`：先试 `VScreen.SwitchOff()`，成功则 `vScreenMode = true` 并挂 `WakeHook`；失败回退 `Blanker`。
- `Stop()` / `WakeScreen()` / `FormClosing`：`VScreen.Restore()` + `WakeHook.Stop()`。
- 切到虚拟屏后界面不可见，所以**点亮只能靠按键**（钩子），同时 `FormClosing` 兜底恢复。
- CLI：`RunMain` 把 `--` 之后的原始参数拼回一条命令交给 `cmd.exe /d /s /c`；`--screen-off` 且未装 VDD 时先自动 `Vdd.Install`，失败回退黑屏遮罩。
- `Vdd.Install`：`Assembly.GetManifestResourceStream` 解出 4 个文件 → `pnputil /add-driver ... /install` → 从输出正则找 `oemNN.inf` 记到 `%ProgramData%\RayScreen\vdd-package.txt` → SetupAPI 建 `ROOT\MTTVDD\0000` 并绑 `Root\MttVDD` → 复制 `vdd_settings.xml` 到 `C:\VirtualDisplayDriver\` → 等设备出现（≤15s）。
- `Vdd.Uninstall`：`pnputil /remove-device`（含 `ROOT\MTTVDD\` 子设备）→ `pnputil /delete-driver <oemNN.inf> /uninstall /force` → 删 `C:\VirtualDisplayDriver`、`C:\ProgramData\RayScreen`。

---

## 3. 构建

```bat
build.cmd
```

- 只用系统自带 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（C# 5 语法：**不能**用字符串插值、`?.`、`nameof`、局部函数等）。
- 两个目标都带入 4 个资源：
  `/resource:vdd\VirtualDisplayDriver\MttVDD.dll,RayScreen.MttVDD.dll`（inf / cat / vdd_settings.xml 同理，`vdd_settings.xml` 的资源名是 `RayScreen.vdd_settings.xml`）。
- GUI：`/target:winexe /win32icon:assets\app.ico /win32manifest:src\app.manifest`；CLI：`/define:CLI /target:exe`。
- 编译产物被正在运行的实例占用会报 `CS0016`：先 `Get-Process RayScreen* | Stop-Process -Force`。
- CLI 构建会出现 `warning CS0649: WakeHook.OnWake` 未赋值，正常（CLI 不挂钩子）。
- **exe 必须管理员运行**（切显示拓扑的硬限制，靠 manifest 提权）。`bin\` 里两个 exe 各约 300 KB（含驱动资源）。

---

## 4. 测试（不改代码也能验证）

```bat
:: 自检：电源请求 + 显示输出 + 虚拟屏状态
bin\RayScreen-cli.exe --selftest

:: 驱动状态：内嵌资源大小、注册表设备、配置文件
bin\RayScreen-cli.exe --vdd-info

:: 包裹一条任务（会切虚拟屏，结束后恢复；需管理员）
bin\RayScreen-cli.exe --screen-off -- cmd /c "ping -n 6 127.0.0.1 >nul"

:: 抢救：把内屏点亮
bin\RayScreen-cli.exe --screen-on
```

> 非管理员终端想验证帮助/自检逻辑：不带 `/win32manifest` 重编一个临时 CLI（`/define:CLI /target:exe` 到 `bin\rtest.exe`），就不会被 UAC 拦住；**别**用它测 `--screen-off`（切屏会失败，只能走回退）。

验证「是否真的切过去了」**必须在另一个进程里观测**（切屏进程自己枚举是滞后的）：

```powershell
[void][System.Reflection.Assembly]::LoadWithPartialName('System.Windows.Forms')
[System.Windows.Forms.Screen]::AllScreens | % { $_.DeviceName + ' ' + $_.Bounds.Width + 'x' + $_.Bounds.Height }
```

> 切换生效时应看到 `\\.\DISPLAY31 800x600`（或 `DISPLAY20`，编号不固定）；测试进程自己看永远是 `DISPLAY1`。

验证「有没有进待机」：

```powershell
Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-Kernel-Power'; Id=506} -MaxEvents 5 |
  Select-Object TimeCreated
```

切换过程中**不应该**出现新的 506 事件。

---

## 5. 分发 / 安装 / 卸载机制（1.1.0 起）

- 发布物 = `RayScreen.exe` + `RayScreen-cli.exe` 两个文件，复制到任何目录即可运行，**没有安装器**。
- 驱动四个文件嵌在 exe 里；`--install-vdd`（或 GUI 首次运行提示、或 `--screen-off` 首次自动）把它们解到临时目录并 `pnputil /add-driver`，再用内嵌 SetupAPI 建 `ROOT\MTTVDD\0000`。
- 驱动包名记录在 `C:\ProgramData\RayScreen\vdd-package.txt`（形如 `oem42.inf`），卸载靠它精准删除，不碰别的 `oemNN.inf`。
- `RayScreen.exe --uninstall` / `RayScreen-cli.exe --uninstall`：删设备、驱动包、`C:\VirtualDisplayDriver`、`C:\ProgramData\RayScreen`；**exe 本身要手动删**（程序不能删正在运行的自己）。
- 已装过 1.0.0 安装版的机器：先跑它的 `uninstall.cmd`（或手动清计划任务/快捷方式），再用新 exe；两者共用同一个 VDD 设备与驱动包，不会重复装。
- 本机（开发机）已装好：`ROOT\MTTVDD\0000`（`Virtual Display Driver`），显示器 `Generic Monitor (VDD by MTT)`。

---

## 6. Windows 上的坑（踩过的，别再踩）

1. **`.ps1` 必须 UTF-8 with BOM + CRLF**。PS 5.1 会把无 BOM 的 UTF-8 当 ANSI 读，含中文时报「字符串缺少终止符」「意外标记 }」。
2. **`.cmd` 必须 CRLF**，LF 会把批处理切碎（报 `'elayedexpansion' is not recognized`）。
3. **MSYS bash 里给 exe 传带双引号的参数会被转义坏**（`\"`）→ 测试时把命令写进 `.cmd` 文件再执行；直接调 `csc.exe` 时用 `-` 前缀参数（`-nologo`），别用 `/`（MSYS 会当路径转换）。
4. `Start-Process -Verb RunAs -ArgumentList 'C:\path with space\...'` 会**按空格拆参数** → 改用「写一个 `.cmd` 包装，再提权运行这个 `.cmd`」。
5. cmd 重定向到带空格的路径**必须加引号**，否则目标被截成 `C:\DSH`。
6. `New-ScheduledTaskAction -Argument ''` 会参数校验失败 → 无参数时不要传 `-Argument`。
7. 读别的进程正在写的日志会共享冲突 → 用 `[IO.File]::Open($p,'Open','Read','ReadWrite')`。
8. `powercfg` 中文输出要先 `chcp 65001`；隐藏项要用 `powercfg /qh`。
9. `DSH` 环境里 `Start-Process` 会弹「打开文件 - 安全警告」（无代码签名），自动化脚本一律用 `[Diagnostics.Process]::Start` + `UseShellExecute=$false`。
10. 本机当前 shell 非管理员：`--selftest` / `--vdd-info` / `--help` 能跑，`--screen-off`、`--install-vdd`、`--uninstall` 必须提权终端，**不要**为了测试真的卸载本机驱动。

---

## 7. 发布

```bash
# 推送
git push origin main

# 打新包（两个 exe + README + LICENSE）
python - <<'PY'
import zipfile, os
z = zipfile.ZipFile('dist/RayScreen-1.1.0.zip', 'w', zipfile.ZIP_DEFLATED)
for f in ['RayScreen.exe', 'RayScreen-cli.exe']:
    z.write(os.path.join('bin', f), f)
for f in ['README.md', 'LICENSE']:
    z.write(f, f)
z.close()
PY

TOKEN="$(cat /d/KEY/TOKEN/GITHUB/token.me)"
curl -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/zip" \
  --data-binary @dist/RayScreen-1.1.0.zip \
  "https://uploads.github.com/repos/shiwushuifeng/RayScreen/releases/<release_id>/assets?name=RayScreen-1.1.0.zip"
```

仓库：https://github.com/shiwushuifeng/RayScreen （`main`；1.0.0 的 Release 为 release id `456623805`）

> 凭据在 `D:\KEY`，其 `docs/AI.md` 规定：**不得读取明文、不得输出 token**，只能 `$(cat TOKEN/GITHUB/token.me)` 形式喂给命令。

---

## 8. 已知限制 / 可以继续做的

- 便携形态每次启动要一次 UAC（不再有最高权限计划任务兜底）。
- 虚拟屏默认 `800x600@30Hz`（`C:\VirtualDisplayDriver\vdd_settings.xml` 可改，支持到 4K30）。
- 没有「开机自动进入守护」。
- 守护期间按键盘会点亮屏幕（设计如此：点亮 + 守护继续，不会停止守护）。
- 电池供电合盖仍是「睡眠」（`LIDACTION` 直流=1），与本工具无关。
- 若将来这台机器能重启一次，可以把 `PlatformAoAcOverride=0` 真正生效，那时也可以考虑回到「系统关屏 + 只灭背光」的原生方案（代码里保留了 `Power.MonitorOff()` 与看门狗分支）。
- TVD（`--task-host`）代码仍在 CLI 里，但不再有安装器创建计划任务，属于遗留路径。
