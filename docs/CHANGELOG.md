# 更新记录

## v0.1.1 · 待发布

- 修复便携 ZIP 遗漏 WinUI 应用 PRI 导致双击后退出的问题，打包时强制校验资源文件。
- 使用桌面 ThemeSettings 监听高对比度变化；可选材质失败时回退实色背景。
- 启动失败显示原生提示，日志保留 HResult、WinRT 详细错误及异常链。
- 修复列表早于数据库初始化读取，以及异步刷新清除新选择或显示过期筛选结果的问题。
- 异常来源候选不再中断其他目录检测；源文件恢复后清除过期失败记录，并保留仍可恢复的完整暂存副本。
- 修复托盘菜单的键盘定位，支持其他显示器上的负坐标；Session 1 原生注册、定位及释放检查通过。
- 31 项 Core 测试、13 项 Session 0 / 14 项 Session 1 Native 断言通过。Session 1 的发布目录和中文/空格路径 ZIP 解压自检通过；跨应用拖放、材质目视与干净机器仍待验证。
## v0.1.0 · 2026-12-01 · 预发布

- 提供 Windows 11 x64 免安装 ZIP，完整包含 .NET 与 Windows App SDK 运行依赖；解压后运行 `WeChatFileDock.exe`。
- 建立 .NET 10、WinUI 3、SQLite 的 Windows x64 应用结构。
- 实现独立复制归档、目录候选发现、监听与补扫、分类索引及故障恢复路径。
- 提供中性桌面 Acrylic 悬浮窗、托盘、真实文件拖放与剪贴板入口。
- 提供归档筛选、来源设置和本地诊断入口。
- 加入归档完整性测试、Windows 构建 CI、自包含 ZIP 打包脚本和中英文文档。
- 发布包附 `SHA256SUMS.txt` 校验清单；[查看 Release](https://github.com/JackieYangon/wechat-file-dock/releases/tag/v0.1.0)。

这是首个预发布版。28 项归档测试、11 项原生测试及 Windows CI 已通过；真实 Windows 桌面启动、磨砂效果、微信跨应用拖放和干净机器运行仍未完成验收。早期非交互 Session 0 GUI 启动异常的根因尚未完全定位；最终入口在非交互环境明确返回 SKIP。完整证据与限制见 [TESTING](TESTING.md)。