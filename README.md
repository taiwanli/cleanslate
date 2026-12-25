# CleanSlate — Windows 完美卸载工具

通透干净、可审可控的 Windows 卸载与残留治理工具。覆盖：全量软件枚举（含隐藏项）、卸载后残留清理、历史孤儿残留、Agent 工具专项清理，以及隔离区撤销等安全机制。

## 文档索引

| 文档 | 说明 |
|------|------|
| [docs/requirements/PRD.md](docs/requirements/PRD.md) | 产品需求基线 |
| [docs/adr/](docs/adr/) | 架构决策记录 |
| [docs/dev-setup.md](docs/dev-setup.md) | 开发环境搭建 |
| [docs/git-ops.md](docs/git-ops.md) | 分支与版本策略 |
| [docs/coding-standards.md](docs/coding-standards.md) | 编码规范 |
| [docs/configuration.md](docs/configuration.md) | 配置管理 |
| [docs/paths.md](docs/paths.md) | 本地路径与权限 |
| [docs/test-strategy.md](docs/test-strategy.md) | 测试策略 |
| [docs/api/](docs/api/) | 数据模型与接口 |
| [docs/release-checklist.md](docs/release-checklist.md) | 发布与回滚 |
| [docs/release-engineering.md](docs/release-engineering.md) | 构建、测试、签名与 UAC 验证流程 |

历史设计稿（会话交付物）：功能与实现范围、UI 设计报告（液态玻璃×新拟态）、开发前准备清单。

## 解决方案结构

```
src/
  CleanSlate.App              UI（WPF / WinUI 3）
  CleanSlate.Core             领域模型与工作流
  CleanSlate.Inventory        软件枚举
  CleanSlate.Uninstall        卸载执行
  CleanSlate.Leftover         残留扫描与清理
  CleanSlate.AgentRules       Agent 规则包
  CleanSlate.Safety           白名单、隔离区、撤销
  CleanSlate.ElevatedHelper   提权助手
tests/
  CleanSlate.UnitTests
  CleanSlate.IntegrationTests
  CleanSlate.UiSmokeTests
```

## 快速开始

```powershell
# 需要：.NET 8 SDK、Windows 10/11 x64
dotnet --list-sdks
dotnet restore CleanSlate.sln
dotnet build CleanSlate.sln
dotnet test CleanSlate.sln
```

详细步骤见 [docs/dev-setup.md](docs/dev-setup.md)。  
若本机 `dotnet restore` 报 NuGet `path1` 错误，见 [docs/known-env-issues.md](docs/known-env-issues.md)。

## 设计原则（摘要）

1. **先审后删**：任何删除必须经过审阅列表。  
2. **红色项永不默认勾选**；系统/凭证/模型/工作区强保护。  
3. **优先可恢复**（隔离区 / 回收站），永久删除为次级动作。  
4. **精致液态玻璃 UI**：WPF UI 4.3.0（MIT）提供 FluentWindow 外壳与 Acrylic 背景，内容区使用 CleanSlate 自建玻璃令牌与控件样式，支持亮/暗主题、细圆角滚动条与轻量按钮动效，风险操作保持高对比。  

## 版本

SemVer：`0.6.0`。详见 [docs/git-ops.md](docs/git-ops.md) 与 [CHANGELOG.md](CHANGELOG.md)。

## 发布与质量

- 测试：`UnitTests`、`IntegrationTests`、`UiSmokeTests`（WPF 窗口构造、导航、对话框默认值）。
- 发布脚本：`tools/publish-portable.ps1` 生成自包含便携 ZIP 与 SHA-256；`tools/build-installer.ps1` 调用 Inno Setup 6 生成安装包。
- 可选代码签名：`tools/sign-artifacts.ps1`（证书存储指纹或 PFX，SHA-256 时间戳）；发布脚本加 `-Sign` 即可串联签名。
- UAC 端到端：`tools/test-uac-e2e.ps1`（需从非管理员窗口运行；`-CheckOnly` 只编译检查，不弹 UAC）。
- 诊断包：设置页「导出诊断包」生成本地 ZIP（环境、设置、隔离区/撤销摘要、最近报告与日志尾部），不上传。

## 许可

MIT，见 [docs/LICENSE.txt](docs/LICENSE.txt)。第三方组件：WPF UI 4.3.0（MIT）。
