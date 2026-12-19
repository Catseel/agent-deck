# Agent Producer 桌面窗口

使用项目根目录的 `Build.cmd` 生成单文件 `AgentProducer.exe`。完整操作说明见 [项目文档](../../README.md)。

`DesktopApp.cs` 负责本机单实例、独立配置目录和 WebView2 组件加载。`DesktopWindow.cs` 在应用内提供虚拟源、界面资源、模型与任务接口以及配置导出窗口。

编译需要 WebView2 SDK 1.0.2365.46 的 `Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll` 及 Windows x64 的 `WebView2Loader.dll`。构建脚本检查每个文件的微软签名、版本及加载器架构。建议使用同一版本的 SDK 缓存。
