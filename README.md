# Mihomo Proxy Manager

Windows 桌面代理管理器，为 **Antigravity App、ChatGPT 和通用应用**管理独立 Mihomo 实例、多端口节点映射及代理启动入口。

本项目采用 C#、.NET 10 和 WPF，Antigravity 模组仅面向 App，不支持 Antigravity IDE。

## 功能与边界

| 功能 | 行为 |
| --- | --- |
| 应用发现 | 打开界面时识别 Antigravity App 和 ChatGPT；旧 IDE 路径自动重新识别 |
| 实例管理 | 独立订阅、控制端口、运行目录及节点绑定 |
| 多端口代理 | 每个端口可选不同出口，支持两跳链路 |
| 本地启动 | 按当前选中端口启动应用，按钮显示端口 |
| 桌面快捷方式 | 绑定实例和端口标识，调用同一管理器启动逻辑 |
| 快捷方式恢复 | 恢复首次保存的原桌面 Antigravity 入口 |
| 连接检查 | 显示连接快照，不能代替真实业务请求验证 |
| ChatGPT | 自动发现安装，支持本次启动的代理参数和环境配置 |

不会修改系统代理。已运行应用不自动重启；请保存工作并正常退出后再通过本工具启动。
独立后台服务和不读取代理环境的组件不保证自动接管。

## 安装与启动

需要 Windows x64，以及单独安装的 Antigravity App 或 ChatGPT。
源码构建需要 .NET 10 SDK；自包含发行程序不需要另装 .NET。

从 Mihomo 官方固定版本获取 Windows amd64 核心，解压并命名为 `mihomo.exe`，
放在管理器目录；当前要求版本为 `v1.19.30`：

- [Mihomo 官方发行版本](https://github.com/MetaCubeX/mihomo/releases/tag/v1.19.30)
- [Mihomo 许可证](https://github.com/MetaCubeX/mihomo/blob/v1.19.30/LICENSE)

双击 `MihomoProxyManager.exe`。首次使用添加订阅、选择节点、指派端口，再点击“应用实例”。

核心缺失时不能应用实例；当前 C# 版本不会自动下载核心。

## Antigravity App 使用流程

1. 打开管理器，检查自动识别的程序是 `Antigravity.exe`。
2. 选择 Antigravity 实例与监听端口，建议使用 `7899`。
3. 加载订阅，指派节点，点击“应用实例”。
4. 点击“启动 Antigravity App · 7899”，本次进程使用该端口。
5. 点击“配置桌面代理快捷方式”，以后使用桌面 Antigravity 图标。
6. 若更换端口绑定，重新配置快捷方式；绑定删除后旧快捷方式会报错，不会猜测其他端口。
7. 需要恢复时点击“恢复桌面快捷方式”。

旧版在项目路径以反斜杠结尾时可能生成无法启动的快捷方式；更新后重新点击
“配置桌面代理快捷方式”即可重建，支持带空格路径、尾随反斜杠和盘符根目录。

桌面入口直接调用管理器，使用 `--launch-instance` 和 `--binding`，
不依赖另一套 PowerShell 应用启动脚本，也不通过“第一个端口”推断目标。
先应用配置，快捷方式启动时会校验核心、节点、监听器和出口锁定。
已有应用会提示正常退出，不强制终止用户会话。

## 本地通信与外网代理

Antigravity 的 `localhost`、`127.0.0.1`、`::1` 通信用于前端和本机服务，
绕过代理以保持本地通信；这些服务访问外网时仍须遵循代理设置。
新进程收到 HTTP / HTTPS / ALL_PROXY 环境变量及 Chromium 代理参数。
代理启动参数只覆盖支持这些机制的网络栈。

ChatGPT 沿用单独的 Chromium 本地回环策略，环境变量排除本地地址。
带 Codex 的集成版本目前还使用原有 WinHTTP 辅助模块；独立 ChatGPT 无 Codex 目录时不部署该模块。
“进程已启动”与“所有子进程的外网流量已核验”是不同状态。

代理参数说明依据 [Electron 官方文档](https://www.electronjs.org/docs/latest/api/command-line-switches)。

## 端口与界面说明

端口下拉框表示本次选择的绑定。首次配置可能因端口冲突分配其他可用端口，请以界面为准。
“加载订阅”用于查看，“应用实例”才使配置生效；未应用更改会阻止启动。
即时切换用于已有配置中的节点切换，端口或链路结构变化需要重新应用。
关闭主窗口收起到托盘；从托盘退出管理器，已运行的代理核心按原有生命周期策略处理。

## 项目结构

- `src/ProxyManager.Core/`：设置、订阅、Mihomo 配置、进程与应用启动。
- `src/ProxyManager.Desktop/`：WPF 界面、托盘、当前用户 IPC。
- `src/ProxyManager.Cli/`：命令行操作入口。
- `tests/ProxyManager.Tests/`：回归测试。
- `runtime/`：本机配置、订阅、密钥、缓存和诊断，不公开。
- `publish.ps1`：生成自包含正式程序。
- `package.ps1`：公开发行包与显式私人备份。

## 开发与打包

在 PowerShell 7 中执行：

```powershell
dotnet build src/ProxyManager.Desktop/ProxyManager.Desktop.csproj
.\publish.ps1
.\package.ps1
```

默认公开包不读取或复制本机设置、订阅池、订阅缓存、入口备份、日志或核心二进制。
私人迁移使用 `package.ps1 -PrivateBackup`，文件名带 `PRIVATE`，含真实订阅，禁止公开。
私人包保留设置和订阅池，清空安装路径、运行配置路径与探测状态，不携带订阅缓存。

现有目录不得覆盖，打包失败应检查原因后处理。
测试结果与发布阻断项见本地审计报告；构建成功不代表真实应用所有业务已验证。

## 隐私与公开发布

不要上传本机截图、`runtime/`、`app/`、`releases/`、`.codex/` 或私人配置。
订阅 URL 可能本身就是访问凭据，应视为密码处理。
提交前检查暂存文件、密钥扫描结果及完整历史，历史去敏不能靠新增忽略规则实现。

**当前发布限制：**既有 `Native/codex-winhttp.dll` 的可再分发许可及对应源码尚未确认，
该模块已纳入发布清单，并由项目嵌入管理器；来源核查状态见 THIRD_PARTY_NOTICES.md。
无模块版本不能保证集成 Codex 子进程的专用代理，相关启动会明确报错；独立 ChatGPT 无该依赖。
包含模块不表示本项目 MIT 许可自动覆盖第三方文件，其作者及再分发许可仍待补充确认。
原本地历史的个人路径、提交身份也需处理，不能直接推送整个开发目录。

## 许可证

项目现有 MIT 许可证适用于本项目有权授权的代码；不替代 Mihomo 或其他第三方组件的许可。
项目与 Antigravity、Google、OpenAI 和 Mihomo 官方无隶属关系。
