# 测试与验收

本文件区分自动化数据测试、构建和真实桌面验收。接口存在或程序编译成功，不代表已经向微信发送了消息。

## 当前验证记录

验证日期：2026-12-01。Windows 11 x64 系统报告版本 `10.0.26300`，.NET SDK `10.0.404`。虚拟机已安装并登录微信 `4.2.1.11`。以下是启动修复批次的实际结果，不能将窗口创建或托盘注册当作目视和跨应用交互验收。

| 项目 | 状态与证据 |
| --- | --- |
| 归档自动测试 | 43/43 通过；覆盖离线来源基线、补扫和警告、取消后继续监听、历史来源编号迁移，以及删除失败状态回滚、暂存删除不复活、锁定删除重试和失败任务路径忽略；新增 ASCII/非 ASCII 大小写共享副本删除、空间去重和共享暂存保护 |
| 设置服务回归 | 10/10 独立子进程场景通过：保存/启动失败回滚、暂停与来源警告、损坏配置备份、被占用配置保留、合法离线与 BOM 配置、首次配置，以及运行中移除重加来源后仍保留忽略并正常监听 |
| Native 自动测试 | Session 0 的 13 项断言及 Session 1 的 14 项断言通过；包括中文/空格、多文件 Copy/StorageItems、托盘注册/定位/释放、负坐标菜单锚点。非交互会话的图标显示检查明确 SKIP |
| WinUI 构建与 ZIP | Release x64 自包含发布成功；ZIP 527 条目，应用 PRI 与编译目录的 SHA256 相同，内嵌三个 XBF |
| 原生运行依赖 | 扫描 281 个 DLL/EXE、1374 项普通及延迟导入，无外部 MSVCP/VCRUNTIME/CONCRT/VCOMP 导入 |
| 真实交互会话启动 | 已通过；使用普通权限 InteractiveToken 在 Session 1 运行隔离自检，进程退出码为 0 |
| 完整 ZIP 解压运行 | 已通过开发虚拟机上的解压启动；含中文和空格的解压路径同样通过。不是无 SDK 的干净机器验收 |
| 视图与归档 | 悬浮窗、管理和设置视图成功创建；删除模拟来源后副本保留，文件列表加载归档 StorageFile，异步刷新保护验证通过 |
| 窗口生命周期自检 | Session 1 通过隐藏悬浮窗/关闭管理窗口后新文件自动归档、窗口不自行弹出、最小化恢复、重复进程退出并激活原窗口（包括数据目录末尾斜杠写法）；这是程序内操作的集成自检，未替代鼠标点击验收 |
| 实际运行模块来源 | CoreCLR、Microsoft.UI.Xaml 和 SQLite 原生模块均从本次应用目录加载 |
| 托盘 | Session 1 的 Shell_NotifyIcon 注册、图标位置查询和释放后消失检查通过；图标目视、真实点击菜单和 Explorer 重启恢复仍待验证 |
| 真实微信候选发现 | 该环境只读发现 3 个候选来源；不代表已验证当前账号身份、接收附件或其他微信版本 |
| 材质效果与跨应用拖放 | 未验证；桌面控制工具在启动时遇到 runner pipe-in 超时，不能执行鼠标操作或取得截图 |
| 干净 Windows 解压运行 | 未验证；仍需无开发 SDK 的独立机器验收 |

`--smoke-test` 的实际结果包括 `WinUiInitialized`、`ViewsCreated`、`ArchiveSurvivesSourceDeletion`、`StorageItemsRoundTrip`、`LibraryRowsLoaded`、`RefreshGuardVerified`、`HiddenWindowMonitoring`、`MinimizedWindowRestored`、`DuplicateInstanceActivated`、`LocalRuntimeModulesVerified`、`TrayRegistered` 和 `Interactive` 为 true；`VisualOrCrossProcessDragTested` 明确为 false。测试只删除独立测试来源中的合成文件，没有修改微信数据或发送消息。

v0.1.1 发布包另被独立夹具确认存在大小写关联缺陷：`Shared.txt` / `shared.txt` 指向同一个 Windows 文件时，删除只忽略其中一个引用，另一个引用会在补扫时重建副本。v0.1.2 新增的三个回归在修复前得到 40/43，修复后 43/43；同时覆盖 `Ä` / `ä` 的非 ASCII 大小写、锁定删除回滚和共享暂存引用。测试先确认实际只有一个物理文件，再检查删除后不复活和源哈希不变。

已重现并修复两个启动问题：

- v0.1.0 ZIP 遗漏 `WeChatFileDock.pri`。从独立解压副本临时移除该文件，重现 `DockWindow.InitializeComponent()` 的 `XamlParseException`，受限错误为 `Cannot locate resource from 'ms-appx:///Views/DockWindow.xaml'.`；恢复 PRI 后正常。发布流程现已强制包含并检查该资源。
- 原 `AccessibilitySettings.HighContrastChanged` 依赖 UWP CoreWindow，在此桌面会话抛出 `0x80070490`。改用桌面 `ThemeSettings`，并允许可选材质能力失败时回退可读的实色背景。

早期 Session 0 尝试的 native failfast 与上述交互会话错误分别记录。非交互入口继续返回退出码 2 和 `Status=SKIP`；跳过不算通过。GitHub CI 结果应按具体提交查看 [Actions](https://github.com/JackieYangon/wechat-file-dock/actions)。

## 自动化归档测试

```powershell
powershell -ExecutionPolicy Bypass -File scripts/test.ps1
```

或：

```powershell
dotnet run --project tests/WeChatFileDock.Core.Tests/WeChatFileDock.Core.Tests.csproj -c Release
dotnet run --project tests/WeChatFileDock.Services.Tests/WeChatFileDock.Services.Tests.csproj -c Release
dotnet run --project tests/WeChatFileDock.Native.Tests/WeChatFileDock.Native.Tests.csproj -c Release
```

测试使用独立临时目录，不把真实微信数据当作测试输入。控制台进程遇到断言失败返回非零退出码；用例范围与实际结果以测试程序和执行输出为准。

重点覆盖：

- 独立副本在源文件清理后仍存在、内容相同。
- 重复归档、重复扫描、重启后去重，以及同名不同内容保留。
- 写入中、被占用、临时下载完成改名后的完整复制。
- Prepared/Pending 提交窗口中断后的恢复和临时文件清理。
- 用户删除副本后的忽略，以及显式重新导入。
- 来源/归档嵌套与链接路径拒绝。
- 分类、未知缓存、目录候选发现、多来源选择。
- 首次不导入旧文件与之后应用离线期间新增文件的补扫。
- 共享实体副本删除时忽略所有引用，删除被锁定时恢复可见状态。
- 更换归档根后仍恢复旧根 Pending、缺失副本统计与来源嵌套边界。
- 初始扫描取消但监听保持，以及不导入旧文件时取消基线不会误导入。
- 目标不可写的 I/O 失败不会破坏既有归档。此用例用文件阻挡目标目录模拟错误；真实归档写入磁盘满仍待验收。

中断恢复用例在独立子进程构造“复制中临时文件”“已写 Pending”“已改名待提交”三个阶段，然后调用 `Environment.Exit(71)` 跳过正常释放，再验证重启恢复。它检验恢复算法，不是在真实 ArchiveEngine 复制循环中随机终止进程，不能替代真实强制结束、磁盘断连或断电实验。实机测试应使用下列独立测试目录。

## 交互桌面的隔离烟测

在普通用户的交互式 Windows 11 桌面中，使用最终发布的 EXE：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/smoke.ps1 `
  -ExePath "<完整发布目录>\WeChatFileDock.exe"
```

脚本创建新的独立临时目录，保留结果和日志；不能复用已有数据目录。默认最多等待 60 秒，可用 `-TimeoutSeconds` 调整。也可以在交互终端直接运行：

```powershell
$smokeData = Join-Path $env:TEMP ('WeChatFileDock-smoke-' + [Guid]::NewGuid().ToString('N'))
$smoke = Start-Process -FilePath "<完整发布目录>\WeChatFileDock.exe" `
  -ArgumentList @('--smoke-test', '--data-dir', ('"' + $smokeData + '"')) `
  -PassThru -Wait -WindowStyle Hidden
$smoke.ExitCode
Get-Content -LiteralPath (Join-Path $smokeData 'smoke-result.json')
```

该入口会在指定数据目录内创建模拟来源、归档及中文文件，初始化应用视图，检查归档在删除模拟源后仍在，并验证真实 `StorageItems` 数据包。它不使用真实微信来源，不选择聊天联系人，不自动发送文件。

| 退出码 | 含义 |
| --- | --- |
| `0` | 自动化初始化、归档与 StorageItems 检查通过；结合 `smoke-result.json` 查看具体结果 |
| `1` | 失败，查看 `Logs/app.log`、`smoke-error.txt` 或错误输出 |
| `2` | SKIP，没有可用的交互 Windows 桌面；没有验证 GUI 启动 |

原生 failfast 可能产生其他非零进程退出码，脚本将其作为 FAIL，不当成跳过。即使返回 0，也没有验证磨砂视觉、多屏体验、Explorer 拖放、剪贴板粘贴或微信接收文件；这些项目仍需下列手动验收。

## 准备独立桌面验收环境

1. 使用普通用户权限，在 Windows 11 x64 交互式桌面解压完整 ZIP。
2. 在仓库的 `artifacts/manual-<唯一标识>` 或个人临时目录建立 `Source`、`Archive`、`AppData` 和 `DropTarget` 四个普通目录；不要使用真实微信目录。
3. 用 `WeChatFileDock.exe --data-dir "<AppData绝对路径>"` 启动，手动添加 `Source`，归档选 `Archive`，开启已有文件导入。
4. 准备无敏感内容的中文名、带空格文件，正常图片和可播放的视频。记录文件大小、源 SHA256 和预期格式。
5. 每个用例记录 Windows build、缩放比例、显示器数量、程序提交号；涉及微信时额外记录微信完整版本及目标行为。

不要删除或清理用户真实微信文件。只有明确位于本次 `Source` 测试目录的样本才可用于模拟源文件清理。

## 桌面与数据验收矩阵

| 场景 | 操作 | 通过条件 |
| --- | --- | --- |
| 新增附件 | 向测试 Source 放入文档、图片、视频 | 自动出现已归档记录；打开的是 Archive 内副本，哈希一致 |
| 持续写入 | 分段写入大文件，写入间隔短于稳定窗口 | 写入中不能显示已归档；关闭写句柄后最终完整归档 |
| 占用和改名 | 独占锁定样本，释放后把 `.tmp` 改为正式名称 | 不复制临时内容，释放与改名后完成 |
| 去重 | 重复触发保存、扫描及退出重启 | 未变化内容不持续生成副本；同名不同内容分别保留 |
| 源清理 | 只删除独立 Source 中已归档的样本 | Archive 副本仍可查找、打开、复制、拖出 |
| 中断复制 | 复制大测试文件时强制结束本次测试进程，再启动 | 无半文件被标已归档；恢复或重试，临时文件与状态一致 |
| 提交窗口中断 | 在 Pending 写入与最终索引提交之间终止测试进程 | 已生成正式副本或完整临时副本可核验恢复，无覆盖或无限重复 |
| 删除及忽略 | 从应用删除样本，保留 Source 原件并重扫 | 副本不立即回来；明确重新导入后可恢复 |
| 目录迁移/重建 | 重命名测试 Source，重建原路径或重新选择 | 清晰报告不可用并可恢复；旧副本始终可浏览 |
| 磁盘不足/权限 | 在专用测试卷限制空间或拒绝测试 Archive 写入 | 失败不破坏原件/已存副本，其他任务继续；恢复条件后可重试 |
| 隐藏与关闭 | 隐藏悬浮窗、关闭管理窗口后新增样本 | 托盘存在且后台继续归档，不抢前台应用焦点 |
| 暂停与恢复 | 暂停后放入样本，再恢复 | 暂停时已有副本可用；恢复后补齐，活动提交安全完成 |
| 系统托盘 | 左键、右键各菜单；在测试桌面重启 Explorer | 显示/隐藏正确，菜单动作有效，Explorer 重启后图标恢复 |
| 重复启动 | 连续启动应用两次 | 激活已有实例，不出现多个归档进程 |
| 真桌面材质 | 在窗口背后移动其他彩色窗口，调背景透明度 | 背后内容经过磨砂，前景文字/缩略图不变淡；非静态背景假效果 |
| 系统材质回退 | 切换主题、关闭系统透明、启用高对比度、切换焦点 | 背景可读、控件可操作，没有文字消失 |
| DPI与显示器 | 100%/150%/200%缩放，跨屏移动后断开外屏并重启 | 尺寸合理，窗口回到可见工作区，可调整大小和拖动 |
| 拖放保护 | 拖动所选文件期间让新文件归档 | 不突然隐藏或刷新丢失选中项；标题栏移动与文件拖出区分 |
| 资源管理器拖放 | 中文名、空格、多选拖到 DropTarget | 目标收到真实文件，内容哈希一致，Archive 原副本保留 |
| 剪贴板 | 多选 `Ctrl+C` 后在 Explorer 粘贴；另测复制路径 | 复制文件得到文件，复制路径得到文字，二者不混淆 |
| 微信拖放 | 用非敏感样本拖入实际微信聊天输入区 | 微信显示待发送文件；由用户自行确认发送，记录具体版本 |
| 微信粘贴 | 复制文件后在实际微信聊天输入区粘贴 | 出现待发送文件，Archive 副本保留；由用户确认发送 |
| 目录自动发现 | 使用真实微信版本的默认/自定义位置与多账号目录 | 显示正确候选和依据，不误称当前登录账号；手动兜底可用 |
| 大量文件 | 独立 Source 放入较多样本并扫描，试取消和筛选 | 界面保持响应，进度可见，可取消发现，分页/虚拟化有效 |
| 损坏/未知媒体 | 放入加密 `.dat`、缩略图目录和已知普通媒体 | 未知不冒充原图，不仅通过改 `.jpg` 就声称支持 |

操作系统可能限制不同权限级别应用之间的拖放。验收双方都使用普通用户权限；不要为了让拖放“通过”而要求管理员运行。

## 干净机器验收

在干净 Windows 11 x64 虚拟机或 Windows Sandbox 中进行：

1. 确认没有 .NET SDK、Visual Studio 和预先手动安装的 Windows App SDK。
2. 仅复制 ZIP 与其校验清单（Release 的 `SHA256SUMS.txt` 或本地构建的 `.sha256`），核对哈希并完整解压。
3. 离线运行 EXE，确认启动、首次引导和托盘；若报缺少原生 DLL，记录并修正部署后重测。
4. 使用测试来源验证复制归档、SQLite 持久化、重启、默认应用打开和资源管理器拖放。
5. 完全退出，重新启动，确认设置、位置与已有文件仍可用。

通过后记录 Windows 版本、ZIP SHA256、具体日期及结果。普通 build/publish、列出运行时 DLL 或开发机启动成功都不能替代这一步。

## 可选：真实复制进程中断与内存采样

此诊断独立于 `scripts/test.ps1` 和 CI。默认生成 256 MiB 的合成文件，允许 64–512 MiB；运行前要求可用空间足够容纳两份样本并额外保留 1 GiB。需要 .NET SDK，不读取微信目录、不改 ACL、不创建或挂载测试卷。

```powershell
powershell -ExecutionPolicy Bypass -File scripts/stress-copy.ps1
# 如未命中复制窗口，可以用更大的独立样本重跑：
powershell -ExecutionPolicy Bypass -File scripts/stress-copy.ps1 -SizeMiB 512
```

控制进程观察真实 `ArchiveEngine` 生成的 `.partial` 文件，在其长度大于零且小于源文件时，仅强制结束自己启动并持有句柄的子进程。退出后再次检查残留仍不完整；新进程执行恢复、清理孤儿暂存并完整重试，再检查源文件与副本 SHA256、一条已归档记录以及无暂存残留。退出码 `0` 是通过，`1` 是失败，`2` 是 `NOT_HIT`（未命中复制窗口，不算通过）。

每次结果写入独立的 `artifacts/recovery-<标识>/result.json`；失败时另存子进程错误和小型合成数据库证据，不保留大样本。仅删除该次创建且所有权标记匹配的 fixture。恢复复制的内存由控制进程采样，记录私有内存、工作集和系统记录的峰值工作集，不把生成样本的进程计入测量。

2026-12-01 的首次隔离诊断使用 256 MiB 样本：实际复制到 1 MiB 时强制结束，重启恢复后源/副本 SHA256 一致、仅一条归档记录、无 `.partial` 残留。完整恢复复制采样 95 次，私有内存峰值约 13.58 MiB，系统记录的峰值工作集约 40.31 MiB。这是一次特定机器和样本的测量，不代表所有大文件、磁盘满、ACL 拒绝、设备断连或断电场景已验收；本诊断也不覆盖提交事务各阶段的随机终止。

整理为仓库内诊断后，新进程首次打开数据库并恢复的回归也通过：256 MiB 样本在 2 MiB 时终止，恢复进程退出 0；106 次采样得到私有内存峰值约 17.77 MiB、工作集峰值约 45.53 MiB。开发诊断时另有两次“控制进程在强杀后立即初始化数据库”的尝试报 `SQLITE_IOERR_TRUNCATE`（扩展码 1546），原因尚未确定，失败结果保留。当前脚本验证新进程实际重启路径，不将改变测试流程称为修复了该错误。

后续固定程序集的独立时序对照中，三次在强杀退出后 9–10 ms 首次打开、一次延迟至 222 ms、一次延迟至 549 ms，均首次成功，无重试。这未能稳定重现前述错误，也不足以确定资源释放延迟是原因；没有据此更改生产数据库重试逻辑。

加入删除/恢复互斥后的发布候选再次通过真实中断测试：256 MiB 文件在 1 MiB 时终止，新进程 2.341 秒完成恢复，源/副本哈希一致、无残留暂存，样本清理完成。102 次采样的私有内存峰值约 17.32 MiB、工作集约 44.14 MiB。该记录不消除上述偶发 SQLite 错误的未确定性。

## 报告格式

```text
提交 / ZIP SHA256：
Windows 版本 / build / 架构：
微信版本（如涉及）：
DPI / 显示器：
样本（无敏感内容）：
步骤：
预期：
实际：
日志摘要：
是否确认目标收到真实文件：
是否确认源文件与归档副本未被意外修改：
```

未填写证据的项目保持“未验证”，不从实现意图推断通过。
