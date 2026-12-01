# 构建、运行与打包

主要目标是 Windows 11 x64。v0.1.0 以免安装 ZIP 预发布；自动构建成功与 Release 发布不代表已通过干净机器或微信实机验收。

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
dotnet run --project tests/WeChatFileDock.Native.Tests/WeChatFileDock.Native.Tests.csproj -c Release
dotnet build src/WeChatFileDock.App/WeChatFileDock.App.csproj -c Release -p:Platform=x64
```

核心测试与 Native 生命周期测试均为控制台验收程序，任何断言失败以非零状态退出；不使用 `dotnet test` 发现用例。核心测试创建独立临时来源与归档，不操作真实微信目录。Native 测试要求 Windows；无交互 shell 时仍验证回调与释放，但明确跳过图标呈现。`scripts/test.ps1` 在 Windows 上依次执行两套测试。

可以从应用项目输出目录运行 `WeChatFileDock.exe`，或直接使用下述发布目录中的 EXE。以普通 Windows 用户权限运行；不要用管理员权限解决拖放兼容性问题。

## 可选：交互桌面隔离烟测

应用已构建和核心数据测试通过，并不等于 GUI 启动或微信交互已经通过。当前执行环境是非交互 Session 0；早期 WinUI 启动曾出现尚未完全定位的原生 failfast，最终入口对此环境明确 SKIP。完整记录见 [TESTING](TESTING.md)。

在普通用户交互式 Windows 11 桌面，可从仓库或发布包目录运行：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/smoke.ps1 `
  -ExePath "<发布目录>\WeChatFileDock.exe"
```

也可直接向 EXE 传入 `--smoke-test --data-dir <新的独立目录>`。不要使用真实应用数据或微信文件目录。烟测创建模拟附件和副本、初始化视图并核对 StorageItems，结果和日志留在指定目录；不发送微信消息。退出码 `0=PASS`、`1=FAIL`、`2=SKIP`。脚本遇到其他原生异常退出也按失败处理。PASS 仍不代表视觉效果、跨进程拖放或干净机器验收通过。

## 下载预发布版

[v0.1.0 Release](https://github.com/JackieYangon/wechat-file-dock/releases/tag/v0.1.0) 提供：

- `WeChatFileDock-v0.1.0-win-x64.zip`：完整自包含程序目录，解压后运行其中的 `WeChatFileDock.exe`。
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

每次使用独立时间戳目录，保留已有构建。脚本检查 EXE、.NET 原生运行时、WinUI 和 SQLite 原生依赖，并调用 `verify-runtime.ps1` 解析普通/延迟 PE 导入以排查缺失的外部 VC++ 运行库，再复制 README、LICENSE、docs 和无需 SDK 的 smoke/verify-runtime 工具脚本，创建 ZIP 与 `.sha256`。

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

## CI

`.github/workflows/windows.yml` 在 Windows runner 上执行核心测试、应用构建和自包含发布，然后上传 ZIP 与 SHA256。它可以手动触发，也会响应主分支推送和 pull request。

CI artifact 是该提交的构建产物，不自动等同于面向用户发布的 Release。工作流不自动提交、打 tag 或发布。未执行过的云端 CI 不能标为通过。

## 故障定位

- **SDK 不匹配：** 先检查 `dotnet --info` 与 `global.json`，安装固定 SDK 或兼容补丁。
- **NuGet 失败：** 检查网络、代理和 `nuget.org` 访问。首次构建需要下载依赖。
- **XAML 构建失败：** 保留首个编译器错误；确认运行 Windows x64，未用 ARM64/x86 覆盖项目平台。
- **解压后不能运行：** 确认完整解压，记录系统版本及缺少的 DLL；不要仅复制 EXE。
- **拖放无响应：** 确认双方权限级别一致，先试资源管理器和复制文件/粘贴，再记录微信版本。

## 官方依据

- [Windows 桌面背景材质](https://learn.microsoft.com/en-us/windows/apps/develop/ui/system-backdrops)
- [DataPackage.SetStorageItems](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.datatransfer.datapackage.setstorageitems)
- [Shell_NotifyIconW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyiconw)
- [FileSystemWatcher](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher)
- [Windows App SDK 自包含部署](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)