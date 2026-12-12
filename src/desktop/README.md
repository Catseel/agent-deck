# Agent Deck 桌面版

解压 `AgentDeckDesktop-win-x64.zip`，双击 `AgentDeckDesktop.exe`。应用有独立的任务栏图标和窗口，界面由 Microsoft Edge WebView2 在窗口内显示，无需打开浏览器或输入本地网址。再次双击 EXE 会唤回窗口。原有 `AgentDeck.exe` 浏览器版可同时保留和运行。

## 首次使用

1. 在 Windows x64 上准备 .NET Framework 4.8 和 [Microsoft Edge WebView2 运行时](https://developer.microsoft.com/microsoft-edge/webview2/)。如缺少运行时，请安装 Evergreen x64 版本。EXE 已包含界面与 SDK 组件，未做代码签名。
2. 实际执行开发任务需要 Git for Windows、支持 App Server 的 Codex CLI、已登录的 Codex 账号和已完成配置的 Windows 沙箱。启动后查看左下角连接状态。
3. 如果当前 Windows 账号用过浏览器版，首次打开桌面版会读取已有的团队和默认项目。到「配置与迁移 → 默认项目」确认路径，或点「导入目录」选择本机 Git 仓库根目录并验证保存。之后在「协作总览 → 新建任务」填写任务即可。启动时需要能访问仓库的 origin/main。
4. 成员默认使用 Codex。要用外部模型，在「模型中心」配置 Claude、DeepSeek、GLM、Kimi 或 Gemini，再到「Agent 管理」为成员选择服务商和模型。仅对允许向相应服务商提供代码和工具结果的项目启用。测试连接和运行任务会消耗对应账号额度。
5. 最小化窗口可让任务继续执行。空闲时关闭窗口会退出。执行中退出会停止任务，在确认框选择「否」会最小化并继续运行。

## 首次准备项目环境

1. 打开「配置与迁移」。可先在「配置 AI」设定初始化成员的模型、服务商、规则和 Token 预算。它独立于日常团队，默认使用 Codex。外部服务商需先在「模型中心」配置。
2. 导入可信仓库时点「保存并初始化」。只想保存路径可选「验证并保存」。已经导入过的项目，点「项目环境 → 初始化项目环境」即可。既有就绪记录会在再次导入时复用。
3. 初始化会获取 origin/main，创建临时工作树，将依赖清单路径及限定长度的项目、测试入口摘要交给一个只读 AI 分析。使用所选服务商的一轮额度，面板显示进度、用量、版本和初始化记录。AI 给出结构化计划，程序核对还原项目后运行固定的准备步骤。不要在规则里填写密钥。使用外部模型会把相关摘要发给该服务。
4. 准备程序用当前 Windows 账户执行，独立目录用于隔离工作文件。它能访问网络和本机缓存，.NET 项目还原可能执行构建逻辑。仅对已审查的可信仓库启用。程序不会更改系统 PATH。开发成员仍通过 Codex 的工作区可写沙箱执行。
5. 看到「已就绪」就可新建任务。每次获取最新 main 后，程序会核对依赖清单指纹、工具版本和包缓存。普通源码变更会复用环境，环境检查步骤使用本地校验，不再消耗该步骤的模型额度。各工作树会从本地缓存离线生成自己的前端依赖，耗时取决于磁盘和包数量，并占用独立磁盘空间。后端按需从 NuGet 缓存生成各自的 obj 和 bin。版本就绪不代表测试通过，也不会自动切换到某个 PR。
6. 缓存缺失时点「修复依赖 · 不调用 AI」。它会按已验证的计划重新准备，可能联网补齐依赖。依赖清单、锁文件或测试入口变化时需要重新分析。未启用初始化的项目继续使用原来的逐任务只读检查。

### 支持范围

- 支持 Windows x64、.NET 10 SDK 和 NuGet，以及仓库根目录或 frontend 下使用 pnpm-lock.yaml 的单个前端。package.json 需用 packageManager 固定 pnpm 版本。优先使用匹配的本地 SDK 与 pnpm。没有时尝试从微软获取带 SHA-512 校验的 .NET 10 SDK，并通过 npm 获取固定版本的 pnpm。需要自行准备符合项目要求的 Node.js 和 npm。不会安装系统服务、数据库、Playwright 浏览器或自定义构建环境。
- 前端锁文件安装使用 frozen-lockfile、ignore-scripts 和 ignore-pnpmfile。任务阶段使用 offline 和 copy 模式。需要安装脚本、本地补丁、工作区包或私有源的项目可能需要额外准备。仓库应忽略 node_modules 和构建产物。NuGet 全部命中本地缓存时，仅为任务进程设置本地还原源。新增依赖后应重新初始化。
- SDK 工具目录为 `%LOCALAPPDATA%\AgentDeckTools`。已有 Node.js、NuGet、pnpm 缓存优先复用。各版本单独保留项目初始化记录，目录为各自数据目录下的 `env`。跨电脑只迁移团队配置，目标电脑需要重新导入并初始化。用户自己的终端不会因此全局获得这些工具。
- 为避免 Windows 沙箱阻断 MSBuild 进程间通信，已初始化的项目进程关闭 MSBuild 的项目间并行还原、共享编译与节点复用。开发 Agent 之间仍按配置并行。
- 首次下载 SDK 时须能访问微软的版本清单与 SDK 下载站。可把受信任的 x64 .NET 10 SDK 完整目录预先放在 `%LOCALAPPDATA%\AgentDeckTools\dotnet-10`，其中应直接包含 dotnet.exe 及 sdk 文件夹。

## 版本与迁移

- 桌面版数据位于 `%LOCALAPPDATA%\AgentDeckDesktop`，浏览器版位于 `%LOCALAPPDATA%\AgentDeck`。首次只复制已有的 `team.json` 和 `project.json`。此后两版分别保存设置。外部服务连接、密钥、历史记录和运行中的任务各自独立。两版使用同一台电脑的 Codex CLI 登录状态。
- 换电脑时，从「配置与迁移」导出团队 JSON。复制便携包和团队 JSON 到新电脑，安装上述运行环境，登录 Codex，导入团队，重新选择项目目录并按需配置外部服务。
- 桌面界面在进程内加载，不启动界面用的 HTTP 服务。Git 与模型请求仍需各自的网络连接。使用外部模型时，Codex 与模型适配器之间会按轮次使用本机回环端口。
- 两版共用调度、隔离工作树、预算及审核逻辑。预算根据返回的用量检查，最后一次调用可能导致超额。任务结果保留在本机工作树，应用不会自动推送。

## 从源码构建与验证

在仓库根目录运行 `tools\agent-console\desktop\Build.cmd`，程序生成在 `tools\agent-console\artifacts\desktop\AgentDeckDesktop.exe`。构建脚本通过 NuGet 获取 Microsoft.Web.WebView2 1.0.2365.46，校验组件的签名、版本和加载器架构。也可使用 `Build.cmd -SdkDirectory "D:\WebView2SDK"` 指向同时包含该版本 `Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll` 和 x64 `WebView2Loader.dll` 的目录。无需在目标电脑安装 SDK。

在已登录 Codex 的 Windows 桌面会话运行 `.\tests\agent-console\desktop.ps1`。测试会在隔离目录加载已构建的 EXE，验证真实窗口、团队配置和项目检查，更新 `docs\screenshots\agent-console\desktop*.png`。测试使用当前仓库路径和本机登录状态，不会启动模型任务。

Microsoft Edge WebView2 SDK 组件版权归 Microsoft Corporation 所有。参见 [SDK 包及许可](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.2365.46) 和 [WebView2 分发说明](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution)。
