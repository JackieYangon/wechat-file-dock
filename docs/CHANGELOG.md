# 更新记录

## v0.1.0 · 2026-12-01 · 预发布

- 提供 Windows 11 x64 免安装 ZIP，完整包含 .NET 与 Windows App SDK 运行依赖；解压后运行 `WeChatFileDock.exe`。
- 建立 .NET 10、WinUI 3、SQLite 的 Windows x64 应用结构。
- 实现独立复制归档、目录候选发现、监听与补扫、分类索引及故障恢复路径。
- 提供中性桌面 Acrylic 悬浮窗、托盘、真实文件拖放与剪贴板入口。
- 提供归档筛选、来源设置和本地诊断入口。
- 加入归档完整性测试、Windows 构建 CI、自包含 ZIP 打包脚本和中英文文档。
- 发布包附 `SHA256SUMS.txt` 校验清单；[查看 Release](https://github.com/JackieYangon/wechat-file-dock/releases/tag/v0.1.0)。

这是首个预发布版。28 项归档测试、11 项原生测试及 Windows CI 已通过；真实 Windows 桌面启动、磨砂效果、微信跨应用拖放和干净机器运行仍未完成验收。早期非交互 Session 0 GUI 启动异常的根因尚未完全定位；最终入口在非交互环境明确返回 SKIP。完整证据与限制见 [TESTING](TESTING.md)。