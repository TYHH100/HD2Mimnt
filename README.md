# HD2Mimnt

**中文** | [English](README.en.md)

Helldivers 2（绝地潜兵 2）模组管理器，基于 .NET 10 与 Avalonia 开发，主要面向 Windows 10/11。

## 主要功能

- **模组库管理**：导入、整理和搜索模组，支持 HD2IR 嵌套压缩包格式
- **配置系统**：多套 Profile 管理不同场景下启用的模组，一键切换
- **多种部署方式**：Copy、符号链接、硬链接
- **后台任务**：扫描、导入、部署异步执行，支持进度查看与取消
- **插件系统**：提供 SDK 与独立宿主进程，插件隔离运行；支持 .NET 10 / .NET Framework 4.8 DLL、Lua 脚本、纯网页以及混合插件
- **插件开发**：.NET 模板、API 与 AI 开发说明、示例插件维护在独立仓库 [HD2Mimnt-Plugin-Template](https://github.com/TYHH100/HD2Mimnt-Plugin-Template)

## 技术栈

.NET 10 · Avalonia · SQLite · CommunityToolkit.MVVM · SharpCompress

## 构建与运行

需要 .NET 10 SDK。

```powershell
dotnet build HD2Mimnt.slnx
dotnet run --project src/HD2Mimnt.UI/HD2Mimnt.UI.csproj

# 单元测试与 UI 测试
dotnet test tests/HD2Mimnt.Tests/HD2Mimnt.Tests.csproj --no-build
dotnet test tests/HD2Mimnt.UITests/HD2Mimnt.UITests.csproj --no-build
```

## 项目结构

| 项目 | 职责 |
| --- | --- |
| `HD2Mimnt.Core` | 领域实体与接口 |
| `HD2Mimnt.Infrastructure` | 数据访问、部署实现、工作流 |
| `HD2Mimnt.Application` | 业务服务与流程编排 |
| `HD2Mimnt.UI` | Avalonia 界面（MVVM） |
| `HD2Mimnt.Cli` | 命令行入口：转发到运行中的 UI，或在 UI 未运行时独立执行 |
| `HD2Mimnt.PluginSDK` / `PluginHost` / `PluginLua` | 插件 SDK、隔离宿主进程与 Lua 脚本运行时 |
| `HD2Mimnt.Worker` | 后台工作进程 |

`tests/` 下分为单元测试（Tests）、UI 测试（UITests）与性能（PerformanceTests）三个测试项目。

## 文档

- [文档导航](docs/README.md)
- [发布流程](docs/RELEASE_PROCESS.md)
- [协作规则](AGENTS.md)

## AI 声明

本项目在开发过程中使用了多种 AI 辅助工具（涵盖代码编写、重构与文档撰写）。鉴于同时涉及多个 AI 模型，无法逐一列明具体名称，故在此统一说明。所有 AI 参与的产出均经人工审查、构建与测试验证，代码质量与正确性由维护者负责。

## 许可证

[MIT](LICENSE)
