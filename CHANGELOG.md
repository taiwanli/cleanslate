# CHANGELOG

本项目遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [SemVer](https://semver.org/lang/zh-CN/)。

## [0.6.0] - 2026-12-25

### Added

- **精致液态玻璃外壳**：引入 `WPF-UI 4.3.0`（MIT）的 `FluentWindow` 与 `TitleBar`，主窗口及免责声明、卸载影响预览、强制卸载三个次级窗口统一为 Acrylic 背景、圆角与 44px 沉浸式标题栏；内容区保留 CleanSlate 自建玻璃样式与环境光色团。
- **亮暗主题令牌字典**：新增 `Themes/Tokens.Light.xaml` 与 `Tokens.Dark.xaml`，覆盖画布、玻璃面板、描边、按钮、输入框、导航、风险徽章与滚动条等语义令牌；控件样式全部改用 `DynamicResource`。
- **控件样式库**：新增 `Themes/Controls.Glass.xaml`，提供玻璃面板/内嵌卡片/胶囊标签、统一按钮模板（顶部内高光、指针高光层、按压层、涟漪画布）、图标按钮、输入框、风险徽章、软件行、导航胶囊与细圆角滚动条，并带仅键盘导航可见的焦点环。
- **按钮动效与页面转场**：`ButtonMotion` 提供按压 0.98 缩放与点击涟漪，支持键盘空格触发并遵循系统“显示动画”设置；`SpotlightBehavior` 为主扫描按钮提供跟随指针的径向高光；页面切换使用 200ms 淡入加 8px 上移动画。
- **主题切换器**：`ThemeSwitcher` 在 `WindowRoot` 上按亮/暗令牌与 WPF UI 主题字典做根级键值覆盖，避免重新求值 `FluentWindow` 样式或替换控件模板；次级窗口构造时继承当前明暗状态。
- **测试**：新增亮暗令牌键一致性、主题切换后资源值、按钮动效/高光挂载、次级窗口深色显示等 2 项 UI 冒烟测试；总计单元 132、集成 5、UI 5，共 142 项。

### Changed

- 主窗口重新布局为标题栏、环境光背景、品牌徽标侧栏与八个带图标的导航项；Home 搜索框增加搜索图标与水印提示；所有页面仍保留现有控件名与事件处理器。
- 侧栏导航选中态改用左侧 3px 指示条与胶囊高亮，移除原键盘焦点粗蓝框；滚动条改为 8px 无箭头细滑块。
- 免责声明、卸载影响预览与强制卸载对话框改用统一玻璃面板、`NeuButton`/`NeuButtonPrimary` 按钮与语义化警告色令牌。
- 版本号统一升级为 `0.6.0`。

### Fixed

- 修复运行期切换深色主题时触发 `FluentWindow` 重新计算 `AllowsTransparency` 导致的崩溃。
- 修复替换主题字典后活动动画清除模板链时抛出 `ArgumentNullException` 的崩溃。
- 清理主窗口与次级窗口内硬编码颜色，使亮暗主题与危险、警告状态保持一致对比度。

## [0.5.0] - 2026-12-25

### Added

- **历史与统一恢复中心**：把清理、卸载、强制卸载、启动项禁用、后台服务/计划任务治理与软件搬迁聚合为统一时间线；恢复前实时预览冲突、备份缺失与受保护项；支持单条恢复与整任务恢复，目标冲突时跳过而不是覆盖，半恢复会如实标记为部分恢复并持久化逐项状态。
- **启动与后台治理中心**：列出服务、计划任务与浏览器扩展；禁服务前保存启动类型/账户/原运行状态，禁计划任务前导出 XML 备份，Microsoft 路径下的系统任务与关键服务受保护不可操作；支持恢复与扩展移入隔离区；所有操作关联恢复中心任务号。
- **待重启删除队列**：解析 `PendingFileRenameOperations` 成对条目，区分 CleanSlate 自身写入与其他软件条目；用 Restart Manager 显示占用进程；支持取消自身删除项并只移除对应条目，重启后自动对账消失/仍存在状态。
- **通用卸载规则包**：内置 7-Zip、Notepad++、VLC、Git for Windows、WinRAR 五条规则，支持用户层导入（版本、ID 唯一、匹配名非空、SHA-256 校验、风险提示、旧规则备份、原子替换）、保守合并与导出；扫描时受保护策略优先于规则。
- **策略与保护中心**：新增自定义保护目录、Agent L4/L5 开关与强制卸载开关；批量卸载、注册表/COM 删除、Agent 敏感层、强制卸载在界面与执行层双重拦截；策略变更与拦截写入本地 JSONL 审计日志（不记录文件内容）；支持导入、导出、恢复默认且不删除隔离区或恢复历史。
- **软件健康体检 2.0**：只读巡检孤儿/残留、失效快捷方式与启动项新增/消失，按“建议处理/仅提示/受保护”分级；本地快照对比上次结果；取消巡检不写快照；可跳转深度清理审阅，敏感层保持未选。
- **带校验的自更新与发布流水线**：Release 解析 assets 并发现 `update-manifest.json`；RSA-SHA256 签名（公钥内嵌，私钥不入库）+ SHA-256 校验 + HTTPS/回环地址限制 + 防 Zip Slip 暂存；安装前备份旧程序目录，失败自动回滚，支持一键回滚上次安装；所有下载、安装、回滚由用户二次确认。
- **发布与质量工具**：`tools/sign-update-manifest.ps1`、`docs/release/update-manifest.schema.json`、`tools/check-release-readiness.ps1`、`tools/static-check.ps1`；CI 运行全部测试、静态检查、便携包与安装包构建并上传产物与 SHA-256。
- **测试**：新增 25 项专项测试，覆盖待重启队列、规则包、策略拦截与审计、恢复中心冲突与持久化、后台任务备份恢复、体检分级/对比/取消、签名自更新与暂存回滚；总计单元 132、集成 5、UI 3，共 140 项。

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
