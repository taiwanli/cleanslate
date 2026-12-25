# 发布与质量工程（v0.4）

本文档说明 CleanSlate 0.4.0 的构建、测试、签名、UAC 验证与发布产物流程。所有命令都在仓库根目录执行。

## 1. 版本与质量闸门

版本号统一定义在 `Directory.Build.props`（`0.4.0`）、`installer/CleanSlate.iss` 与 `tools/build-installer.ps1` 默认值中；发布前确认三处一致，并更新 `CHANGELOG.md`。

```powershell
# 还原与 Release 构建（要求 0 警告 0 错误）
.\tools\dotnet-env.ps1 restore CleanSlate.sln
.\tools\dotnet-env.ps1 build CleanSlate.sln -c Release --nologo

# 运行全部测试（单元 + 集成 + UI 冒烟）
$env:DOTNET_ROLL_FORWARD = "LatestMajor"
.\tools\dotnet-env.ps1 test CleanSlate.sln -c Release --no-build --nologo
```

当前基线：单元测试 107、集成测试 5、UI 冒烟测试 3，共 115 项。UI 冒烟测试在 STA 线程构造 `MainWindow`、启用演示数据后显示窗口、校验列表与页面导航、切换深浅主题，并检查卸载影响面与强制卸载向导的默认勾选状态。

## 2. 发布产物

```powershell
# 便携 ZIP + SHA-256（自包含 win-x64）
.\tools\publish-portable.ps1 -Configuration Release -Output dist -Runtime win-x64

# Inno Setup 安装包（需要安装 Inno Setup 6，提供 ISCC.exe）
.\tools\build-installer.ps1 -Version 0.4.0
```

便携脚本会校验 WPF 核心 DLL 未被覆盖，并把 SHA-256 写入 `dist\*.zip.sha256`。当前开发机未安装 Inno Setup 6，安装包未在本机生成；正式发布需在安装 Inno Setup 6 的机器或 CI 上执行。

## 3. 代码签名（可选，发布必需）

签名脚本为 `tools/sign-artifacts.ps1`，支持证书存储指纹或 PFX，使用 SHA-256 摘要与时间戳：

```powershell
# 证书已安装到当前用户证书存储
.\tools\sign-artifacts.ps1 -Path dist\App\CleanSlate*.exe -CertificateThumbprint <SHA1> -Verify

# 使用 PFX
.\tools\sign-artifacts.ps1 -Path dist\App\CleanSlate*.exe -PfxPath cert.pfx -PfxPassword <密码> -Verify
```

`publish-portable.ps1` 与 `build-installer.ps1` 均支持 `-Sign`，可将同一组证书参数透传给签名脚本，串联“发布 → 签名 → 打包/安装包 → SHA-256”。注意：`-PfxPassword` 会出现在命令行参数中，正式发布优先使用证书存储指纹或受控 CI 密钥。

仓库不包含真实代码签名证书；本次交付只提供签名支持脚本与参数，未执行真实签名，发布前需由证书持有人完成签名并运行 `signtool verify /pa` 验证。

## 4. UAC 端到端验证

`tools/test-uac-e2e.ps1` 用于验证“非提权进程 → `runas` 启动提权 Helper → 命名管道鉴权 → 删除文件”的完整链路：

```powershell
# 仅编译检查（不触发 UAC），可在管理员或 CI 窗口运行
.\tools\test-uac-e2e.ps1 -CheckOnly

# 交互验证：从“非管理员”PowerShell 运行，接受 UAC 后目标临时文件必须被删除
.\tools\test-uac-e2e.ps1

# 取消路径：从“非管理员”PowerShell 运行，并在 UAC 提示中点击“否”，应返回 E_UAC_CANCELLED 且文件保留
.\tools\test-uac-e2e.ps1 -ExpectCancel
```

脚本在临时目录生成一次性测试程序（引用 `CleanSlate.ElevatedHelper`），不会修改系统启动项或 Program Files。若当前窗口已提权，脚本会拒绝执行交互验证并提示改用非管理员窗口；交互式 UAC 点击无法由自动化环境代替，本次交付未宣称该项交互验证通过。

## 5. 诊断包与更新检查

- **诊断包**：设置页“导出诊断包”调用 `DiagnosticsService`，在 `%LOCALAPPDATA%\CleanSlate\diagnostics` 生成 ZIP，内含环境、设置、隔离区摘要、撤销任务摘要、最近 3 份报告与 `startup.log` 尾部 200 行；只写本地，不上传。
- **更新检查**：`UpdateCheckService` 默认读取 `https://api.github.com/repos/taiwanli/cleanslate/releases/latest`，仅允许 HTTPS 或本机回环 HTTP；草稿与预发布标记会标注为暂不提示更新；发现新版本时只展示发布页按钮，不自动下载或执行安装。需先在该仓库发布 Release 才能得到真实检查结果。
- **设置文件**：`%LOCALAPPDATA%\CleanSlate\settings.json`；保留天数支持 0/7/14/30/60/90，0 表示永久保留且不自动清理过期项。

## 6. 发布前仍需人工完成

1. 在安装 Inno Setup 6 的机器构建并冒烟安装/卸载安装包。
2. 使用正式证书签名并验证（`signtool verify /pa`）。
3. 在非管理员窗口执行交互式 UAC 端到端（接受与取消两条路径）并记录结果。
4. 在真实 Win10/Win11 环境回归隔离区恢复、启动项禁用/恢复与 Agent 敏感层清理。