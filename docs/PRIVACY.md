# 隐私说明（Privacy Notice）

CleanSlate 是本地卸载与残留清理工具。默认设计原则：**尽量少收集、不上传、可审计**。

## 本地数据

| 数据 | 位置 | 用途 |
|------|------|------|
| 设置 / 策略 | `%LOCALAPPDATA%\CleanSlate\settings.json` | 保留天数、启动更新检查、更新源等偏好 |
| 软件枚举缓存 | `%LOCALAPPDATA%\CleanSlate\cache\inventory.json` | 加速启动与离线展示 |
| 清理日志 / 撤销 | `%LOCALAPPDATA%\CleanSlate\undo\` | 可恢复、可审计 |
| 隔离区 | `%LOCALAPPDATA%\CleanSlate\quarantine\` | 被删文件暂存，可恢复 |
| 启动项备份 | `%LOCALAPPDATA%\CleanSlate\startup\` | 禁用启动项时保存注册表值或快捷方式，可恢复 |
| Agent 备份 | `%LOCALAPPDATA%\CleanSlate\agent-backup\` | 清理敏感 Agent 层前导出的本地 ZIP |
| 诊断包 | `%LOCALAPPDATA%\CleanSlate\diagnostics\` | 由用户主动导出，仅保存在本地 |
| SQLite 历史 | `%LOCALAPPDATA%\CleanSlate\data\history.db` | 清理任务记录 |
| 报告 | `%LOCALAPPDATA%\CleanSlate\reports\` | JSON/HTML 与安装监控 Markdown 报告 |

## 网络

- **默认不上报**软件清单、路径、文件名或遥测；诊断包只写入本地 ZIP，不上传。  
- 可选「从 CDN 更新规则包」仅下载公开 Agent 规则 JSON；不上传本机信息。  
- 规则包更新使用 HTTPS；校验 SHA256（若清单提供）。  
- 可选「检查更新」只向公开的 GitHub Releases API（默认 `https://api.github.com/repos/taiwanli/cleanslate/releases/latest`）发起只读请求，不携带本机软件或用户数据；也可以关闭“启动时检查更新”或自行填写更新源。更新检查不会自动下载或执行安装包。

## 敏感内容

- Agent 清理默认**不删除** L4 凭证 / L5 模型；用户显式选择后，需要先导出本地 ZIP 备份并再次确认才会进入隔离区。模型文件超过复制上限时只记录清单，原文件仍由隔离区保留以便恢复。
- 备份 ZIP 存放在本机 `%LOCALAPPDATA%\CleanSlate\agent-backup\`，不会上传；请自行妥善保管或按需删除。
- 用户文档、桌面、下载等已知文件夹受保护路径策略约束。

## 联系

问题反馈与隐私联系：https://github.com/taiwanli/cleanslate/issues