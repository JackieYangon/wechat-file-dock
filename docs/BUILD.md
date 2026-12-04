# 构建、运行与打包

主要目标是 Windows 11 x64。v0.1.3 以免安装 ZIP 预发布，已通过普通用户交互桌面会话的隔离自动自检。材质目视、向微信和资源管理器实际拖放、无开发 SDK 的干净机器运行仍未验证。

## 固定工具链

| 项目 | 固定值 |
| --- | --- |
| .NET SDK | `10.0.404`，`global.json` 允许同 feature band 的最新补丁 |
| Core / 测试 | `net10.0` |
| WinUI 应用目标 | `net10.0-windows10.0.22621.0` |
| 声明最低系统 | Windows 11 build 22000 x64 |
| Microsoft.WindowsAppSDK | `1.8.260921001`，稳定 1.8 分支 |
| Microsoft.Windows.SDK.BuildTools | `10.0.26100.9457` |
| Microsoft.Data.Sqlite | `10.0.15` |
| SQLitePCLRaw.bundle_e_sqlite3 | `3.0.5` |
| SQLite 原生运行库 | `3.54.1`，显式锁定 Windows WAL 共享内存修复版本 |

具体依赖与锁文件以仓库项目文件为准。这里固定可配合构建的版本，不声称它们是所有软件包的最新版本。

需要 Windows x64、上述 .NET SDK、可访问 NuGet 的恢复环境。WinUI XAML 编译器与 Windows 工具链由 NuGet 构建依赖提供；如使用 Visual Studio，可安装支持 .NET 10 的版本及 Windows 应用开发工作负载。运行发布包不应需要开发 SDK。

使用 Visual Studio 时，打开仓库根目录的 [WeChatFileDock.slnx](../WeChatFileDock.slnx)，选择 x64 配置；固定 SDK 和依赖仍由上述项目配置决定。

## 日常命令

在仓库根目录执行：

```powershell
dotnet --info
powershell -ExecutionPolicy Bypass -File scripts/test.ps1
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
```

等价的直接命令：

```powershell
dotnet run --project tests/WeChatFileDock.Core.Tests/WeChatFileDock.Core.Tests.csproj -c Release
dotnet run --project tests/WeChatFileDock.Services.Tests/WeChatFileDock.Services.Tests.csproj -c Release
dotnet run --project tests/WeChatFileDock.Native.Tests/WeChatFileDock.Native.Tests.csproj -c Release
dotnet build src/WeChatFileDock.App/WeChatFileDock.App.csproj -c Release -p:Platform=x64
```

Core、Services 与 Native 测试均为控制台验收程序，任何断言失败以非零状态退出；不使用 `dotnet test` 发现用例。Core 测试创建独立临时来源与归档，不操作真实微信目录。Services 测试以子进程 `--data-dir` 隔离真实配置和 SQLite，验证保存失败、引擎启动失败、暂停状态回滚及首次配置重试，并通过实际文件监听确认监控恢复。Services 与 Native 测试要求 Windows；Native 在无交互 shell 时仍验证回调与释放，但明确跳过图标呈现。`scripts/test.ps1` 在 Windows 上依次运行这些验收程序。

可以从应用项目输出目录运行 `WeChatFileDock.exe`，或直接使用下述发布目录中的 EXE。以普通 Windows 用户权限运行；不要用管理员权限解决拖放兼容性问题。

## 可选：交互桌面隔离烟测

v0.1.3 已在普通用户的交互式 Windows 11 桌面（Session 1）通过隔离自动自检，覆盖 WinUI 和三类窗口创建、归档文件在源文件删除后仍存在、StorageItems 数据包、列表加载与选择保护、隐藏窗口后的自动归档、最小化恢复、重复启动激活已有实例，以及运行库从应用目录加载。非交互 Session 0 仍明确返回 SKIP，不能计为 GUI 通过。完整记录见 [TESTING](TESTING.md)。

在普通用户交互式 Windows 11 桌面，可从仓库或发布包目录运行：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/smoke.ps1 `
  -ExePath "<发布目录>\WeChatFileDock.exe"
```

也可直接向 EXE 传入 `--smoke-test --data-dir <新的独立目录>`。不要使用真实应用数据或微信文件目录。烟测创建模拟附件和副本，执行上述自动检查，并只读记录发现的候选目录数量；结果和日志留在指定目录，不发送微信消息。退出码 `0=PASS`、`1=FAIL`、`2=SKIP`。脚本遇到其他原生异常退出也按失败处理。PASS 不代表材质已经过目视检查，也不代表向微信或资源管理器实际拖放、无开发 SDK 的干净机器运行已通过。

## 下载预发布版

[v0.1.3 Release](https://github.com/JackieYangon/wechat-file-dock/releases/tag/v0.1.3) 提供：

- `WeChatFileDock-v0.1.3-win-x64.zip`：完整自包含程序目录，解压后运行其中的 `WeChatFileDock.exe`。
- `SHA256SUMS.txt`：发布资产的 SHA256 清单。用 `Get-FileHash -Algorithm SHA256 <ZIP路径>` 核对结果。

该版本不提供安装器。ZIP 中的 EXE 是应用入口，必须与同目录依赖一起保留。默认配置和归档在 `%LOCALAPPDATA%\WeChatFileDock`；退出后删除解压目录不会删除这些数据。

## x64 免安装 ZIP

```powershell
powershell -ExecutionPolicy Bypass -File scripts/package.ps1
```

脚本执行相当于：

```powershell
dotnet publish src/WeChatFileDock.App/WeChatFileDock.App.csproj `
  -c Release -r win-x64 --self-contained true -p:Platform=x64 `
  -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false `
  -p:PublishTrimmed=false -o artifacts/<本次构建目录>
```

每次使用独立时间戳目录，保留已有构建。脚本检查 EXE、.NET 原生运行时、WinUI、SQLite 原生依赖及包含编译后 XAML 的 `WeChatFileDock.pri`；缺失资源索引时停止打包。它还调用 `verify-runtime.ps1` 解析普通/延迟 PE 导入以排查缺失的外部 VC++ 运行库，再复制 README、LICENSE、docs 和无需 SDK 的 smoke/verify-runtime 工具脚本，创建 ZIP 与 `.sha256`。构建或检查失败时只清理本次新建的不完整输出；清理失败会打印警告，不触碰先前的构建。

- `SelfContained=true` 包含 .NET 运行时。
- `WindowsAppSDKSelfContained=true` 包含 Windows App SDK Framework 本地依赖。
- `WindowsPackageType=None` 为非 MSIX 部署；使用应用本地 WinRT 激活配置。
- 不使用单文件发布，不裁剪 WinUI 程序；EXE 与同目录依赖必须一起分发。
- 选定 Windows App SDK 的原生模块使用 Hybrid CRT；已对实际发布文件扫描，未发现外部 MSVCP/VCRUNTIME/CONCRT/VCOMP 导入。系统 UCRT 由目标 Windows 提供。依据是 [Microsoft 的 Hybrid CRT 说明](https://github.com/microsoft/WindowsAppSDK/blob/main/docs/Coding-Guidelines/HybridCRT.md)。
- 自包含配置与静态依赖检查仍不能证明所有干净系统都能启动。请按 [TESTING](TESTING.md) 在没有开发 SDK 的干净 Windows 中验证。

校验 ZIP：

```powershell
Get-FileHash -Algorithm SHA256 artifacts/WeChatFileDock-win-x64-<构建标识>.zip
```

解压后运行 `WeChatFileDock.exe`。默认配置、索引、日志和归档位于当前用户 LocalAppData，程序不会把设置写入安装目录。

## 正式 Release 与更新清单

正式 Release 除免安装 ZIP 和 `SHA256SUMS.txt` 外，还须附带 `update.json`。先为最终 ZIP 生成清单，`StableVersions` 仅包含已发布的正式版与本次版本（排除草稿、预发布），例如：

```powershell
./scripts/create-update-manifest.ps1 `
  -ZipPath artifacts/WeChatFileDock-v0.1.8-win-x64.zip -Tag v0.1.8 `
  -StableVersions v0.1.5,v0.1.6,v0.1.7,v0.1.8 -OutputPath artifacts/update.json
```

脚本从最终 ZIP 计算大小和 SHA256，拒绝覆盖已有清单。将三个文件上传到草稿 Release，核对服务器资产大小和 SHA256 后再发布为 Latest。客户端读取固定的 `releases/latest/download/update.json`，避免匿名 REST API 额度耗尽；未附清单的旧版本才使用 API 兼容方式。版本历史决定自动提醒的间隔，不能将预发布计入正式历史。

## CI

`.github/workflows/windows.yml` 在 Windows runner 上执行 `scripts/test.ps1`、应用构建和自包含发布，然后上传 ZIP 与 SHA256。它可以手动触发，也会响应主分支推送和 pull request。

CI artifact 是该提交的构建产物，不自动等同于面向用户发布的 Release。工作流不自动提交、打 tag 或发布。未执行过的云端 CI 不能标为通过。

## 故障定位

- **SDK 不匹配：** 先检查 `dotnet --info` 与 `global.json`，安装固定 SDK 或兼容补丁。
- **NuGet 失败：** 检查网络、代理和 `nuget.org` 访问。首次构建需要下载依赖。
- **XAML 构建失败：** 保留首个编译器错误；确认运行 Windows x64，未用 ARM64/x86 覆盖项目平台。
- **解压后不能运行：** 确认完整解压并保留 `WeChatFileDock.pri` 和依赖文件；不要仅复制 EXE。程序捕获到启动异常时会显示原生提示及日志路径，默认日志为 `%LOCALAPPDATA%\WeChatFileDock\Logs\app.log`。反馈时提供系统版本和日志中的错误摘要。
- **拖放无响应：** 确认双方权限级别一致，先试资源管理器和复制文件/粘贴，再记录微信版本。

## 官方依据

- [Windows 桌面背景材质](https://learn.microsoft.com/en-us/windows/apps/develop/ui/system-backdrops)
- [DataPackage.SetStorageItems](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.datapackage.setstorageitems)
- [Shell_NotifyIconW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyiconw)
- [FileSystemWatcher](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher)
- [Windows App SDK 自包含部署](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)
