# 测试与验收

本文件区分自动化数据测试、构建和真实桌面验收。接口存在或程序编译成功，不代表已经向微信发送了消息。

## 当前验证记录

验证日期：2026-12-01。开发执行环境为 Windows x64，系统报告版本 `10.0.26300`，.NET SDK `10.0.404`。

| 项目 | 状态与证据 |
| --- | --- |
| Core 编译 | 已通过；具体最终用例结果见下方自动测试记录 |
| Native 服务编译 | 5 个服务文件使用选定依赖独立编译通过：0 警告、0 错误 |
| 归档自动测试 | 最终实际执行 28/28 通过，无编译警告；`dotnet run --project tests/WeChatFileDock.Core.Tests -c Release --no-restore` |
| 完整 WinUI 应用构建 | Release x64 已通过：0 警告、0 错误；命令 `dotnet build src/WeChatFileDock.App/WeChatFileDock.App.csproj -c Release -p:Platform=x64` |
| 自包含发布与 ZIP | 已实际执行自包含 publish、ZIP 生成、EXE/.NET/WinUI/SQLite 依赖核对及 SHA256 一致性检查；本地构建使用 `.sha256`，v0.1.0 Release 使用 `SHA256SUMS.txt` 清单 |
| 原生运行依赖 | 已实际扫描发布输出的 281 个 DLL/EXE、1374 项普通及延迟导入；无外部 MSVCP/VCRUNTIME/CONCRT/VCOMP 导入。每次打包均重新执行该检查 |
| Windows 云端 CI | 已通过：提交 `b078b5b` 的 Windows x64 测试、WinUI 构建、自包含打包和产物上传全部成功；[运行记录](https://github.com/JackieYangon/wechat-file-dock/actions/runs/46621101717) |
| WinUI GUI 启动烟测 | 未通过交互桌面验证。早期 Session 0 尝试发生 native failfast，最终入口改为非交互环境提前 SKIP（退出码 2）；详见下方说明 |
| 真实桌面 Acrylic、主题与透明度 | 未验证；当前工具进程在非交互式 Windows Session 0 |
| Native 托盘与文件包 | 最终 Native.Tests 实际 11 项断言通过：托盘回调/重试/释放 6 项，真实文件数据包 5 项；真实托盘图标明确跳过 |
| 原生 StorageItems 同进程往返 | 2 个中文/带空格真实文件通过 Copy 操作、StorageItems 格式、去重、多文件路径往返和原文件保留检查；未写入剪贴板、未拖入外部应用 |
| 托盘真实桌面行为 | 未验证；Session 0 无 Explorer shell，实际图标显示与点击待交互桌面验收 |
| 资源管理器跨进程拖放 / 粘贴 | 未验证 |
| 真实微信目录自动发现和接收文件 | 未验证；没有已验证的微信版本号 |
| 干净 Windows 解压运行 | 未验证；开发机的 SDK/运行时不能替代此项，v0.1.0 因此标为预发布 |

环境探测中 `Environment.UserInteractive=False`，`GetShellWindow` 与 `Shell_TrayWnd` 均为 0，真实 Explorer 位于另一交互会话。不能将当前环境的隐藏启动或 API 调用当作桌面目视验收。

早期 GUI 烟测在日志记录 `Process entered` 后、进入 `Application.Start` 回调前发生原生 failfast：`0xc000027b`，内部错误 `0x80070057`。该尝试处于 Session 0，具体根因尚未完全定位，不能推断交互桌面一定能够启动。最终入口检查 `Environment.UserInteractive`：非交互环境提前返回 2；`--smoke-test` 同时写出 `Status=SKIP`、`GuiVerified=false` 的 JSON。这是明确跳过，不是 GUI 启动通过。

## 自动化归档测试

```powershell
powershell -ExecutionPolicy Bypass -File scripts/test.ps1
```

或：

```powershell
dotnet run --project tests/WeChatFileDock.Core.Tests/WeChatFileDock.Core.Tests.csproj -c Release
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