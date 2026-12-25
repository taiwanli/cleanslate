# CHANGELOG

本项目遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [SemVer](https://semver.org/lang/zh-CN/)。

## [0.4.0] - 2026-12-25

### Added

- **卸载闭环**：卸载前后有限快照（安装目录 + 按产品名匹配的 AppData/ProgramData 目录），保留的目录/文件作为带证据、大小与置信度的残留项，与名称扫描结果合并去重；界面展示证据徽章。
- **异步界面**：软件扫描分阶段（缓存 → 注册表 → Store → 便携）异步执行并可取消；残留列表使用虚拟化 ListBox。
- **隔离区管理中心**：列出、单条恢复、整任务恢复、永久删除、按保留天数清理过期项、容量统计；保留天数可配置（默认 30 天，0 为永久保留且过期清理需确认）。
- **启动项管理**：列出标准 Run/RunOnce 与启动文件夹项；禁用前把注册表值（保留类型与未展开的原始数据）或快捷方式备份到 `%LOCALAPPDATA%\CleanSlate\startup`，可恢复且不覆盖同名项。
- **Agent 保护增强**：清理敏感层（L4 凭据/L5 模型）前导出 ZIP 备份（2 GB 复制上限，模型层仅写清单，仍可从隔离区恢复），需“明确确认 + 备份存在”才执行；目标摘要展示文件数、大小、最近修改时间；敏感层不参与一键选中。
- **差异化能力**：卸载影响面预览（进程、启动项、服务、计划任务、浏览器扩展）、强制卸载向导（文件/注册表分组逐项确认、结果本地化）、安装监控（前后快照 diff + Markdown 安装映射报告）、Agent 规则导入预览与本地/远程更新、体检入口。
- **发布与质量**：`AppSettingsService`、`InventoryCacheService`、`UpdateCheckService`（GitHub Releases API、HTTPS/回环校验、启动静默检查、手动检查与打开发布页）、`DiagnosticsService`（本地诊断 ZIP，不上传）；UI 冒烟测试、UAC 端到端脚本、签名脚本、便携包 SHA-256；版本统一为 0.4.0。
- **测试**：新增快照/合并、隔离区管理、启动项安全、Agent 备份与门禁、设置/缓存/更新解析/诊断包、UI 冒烟等 31 项测试（单元 107、集成 5、UI 3，共 115）。
- 解决方案骨架：Core / Inventory / Uninstall / Leftover / AgentRules / Safety / ElevatedHelper / App
- 文档模板：PRD、ADR、开发环境、Git 工作流、编码规范、配置、路径、测试策略、数据契约、发布检查单
- 领域模型草案与 Agent 规则包 JSON Schema + 样例
- **Safety**：`PathSafetyPolicy`（保护路径/共享运行时/风险分级）、`QuarantineService`（隔离与恢复）
- **Inventory**：`RegistrySoftwareInventory`（HKLM/HKCU Uninstall 枚举、隐藏/捆绑标记、静默检测）
- **AgentRules**：`AgentRuleLoader`（JSON 规则包，L4/L5 强制默认不勾选）
- **Leftover**：`LeftoverScanner`（目录残留扫描 + 置信度/风险标注）
- **Uninstall**：`UninstallCommandParser`（MSI/NSIS/Inno 解析、静默参数）+ `UninstallExecutor`（执行与相关进程结束）
- **Leftover**：`OrphanScanner`（注册表损坏卸载项 + 孤儿文件夹）
- **App**：液态玻璃 × 新拟态主界面（软件列表 / 残留审阅 / Agent / 安全中心）
- **CI**：`.github/workflows/ci.yml` 使用 `tools/dotnet-env.ps1`（ProgramFiles 环境修复）
- **Workflow**：`CleanupWorkflowService` 串联枚举→卸载→残留扫描→隔离区；UI 可切换演示/真实数据
- **ElevatedHelper**：命名管道协议 + SafetyGate + `ElevatedCleanupClient`（注册表/文件删除，可提权）
- **Agent**：规则包计划器 + UI 分层清理（L4/L5 默认跳过自动删除）
- **Report**：`CleanupReportExporter` JSON/HTML 报告
- **Inventory**：Appx/UWP（Get-AppxPackage）、隐藏项、Composite 合并枚举
- **Leftover**：服务/计划任务/快捷方式/注册表残留扫描
- **Uninstall**：`BatchUninstallService` 批量卸载
- **Agent**：`agent-rules.json` 30 条规则 + `ProjectAgentResidualScanner`
- **Safety**：`UndoLogService` 撤销日志 + 注册表 `.reg` 备份
- **UI**：深色主题、中英切换、批量卸载、安全中心撤销入口
- **Inventory**：启动项关联、便携软件启发式枚举
- **Uninstall**：强制卸载向导规划、占用文件延迟删除（PendingFileRename）
- **Storage**：`HistoryStore`（SQLite 清理历史）、`RulePackWatcher` 规则热更新
- **Safety**：`QuarantineRestorer` 一键恢复隔离区任务
- **Phase2**：`InstallMonitor` 安装快照 diff、`BrowserExtensionInventory`、`SoftwareRelocator`、`PolicyWhitelist`
- **CLI**：`cleanslate` 静默命令（list/uninstall/clean-leftovers/orphans/export-report）
- **Phase2 UI**：安装监控 / 浏览器扩展 / 软件搬迁页签；强制卸载可执行
- **Rules**：`RulePackUpdater` URL/文件更新 + SHA256 校验 + 备份；`RulePackCdnClient` 正式 CDN（manifest/fallback）
- **UI**：拖拽文件/目录到窗口 → 强制卸载向导/执行
- **GapFill**：COM/防火墙/环境变量残留；服务停止/禁用；扩展禁用/移除；占用文件延迟删除接线；孤儿三组 UI；列表虚拟化
- **Release**：便携 ZIP 发布脚本、PRIVACY、LICENSE；集成测试 5 项
- **Bugfix**：用户已知文件夹整树保护；UNC 路径不再被压扁；PendingFileRename 格式；文件夹隔离 meta/可恢复；注册表优先删键；强制卸载注册表走 Helper；批量卸载 UI 异步；启动项不再误读 StartupApproved
- **P0 001–008**：Demo 默认关闭、rules 路径、层 relativePath、跨卷隔离、命令解析、进程确认、UAC 提权、Helper 管道 ACL+Token
- 单元测试 64

### Changed

- 无

### Fixed

- 无

## [0.1.0-alpha.1] — 未发布

初始工程骨架。
