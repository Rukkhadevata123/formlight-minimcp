# 测试清单

在仓库根目录用 .NET 11 SDK 构建 Debug 解决方案。Windows 使用 Git for Windows；Linux 使用 Bash、Git 和 util-linux 的 `setsid`。Bash 搜索用例调用 `rg` 或 `grep`。

```powershell
dotnet build MiniMcp.slnx
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build -- --filter patch_faults
```

第二条运行全部九组。第三条按组名复验补丁与恢复故障。每组使用独立的临时项目、v2 配置和恢复目录。

| `--filter` | 验收依据 |
| --- | --- |
| `read_file` | 真实 HTTP 的本机认证、Host 和 Origin、三工具发现、指定行读取及工具错误后的继续调用 |
| `bash` | Git 与文本搜索、工作目录、输出截断、超时、取消及子进程清理 |
| `configuration` | v2 路径解析、文件修订、并发保存和无效草稿 |
| `apply_patch` | SDK 补丁预演与提交、BOM 和行尾字节、移动与删除，以及恢复前文件或备份变化 |
| `patch_faults` | 备份与安装中断、回滚、最终清单写入失败；恢复目录链接、记录数和字节配额 |
| `access` | 本地签名的 Access 断言、密钥验证、错误凭据拒绝及管理路由隔离 |
| `tunnel` | 受管连接进程的退出、停止、故障重试和 MCP 监听器独立运行 |
| `management` | 启动取消、残留资源清理、过期 RunId 操作及 100 条日志缓存 |
| `settings_recovery` | 切换配置、重启时应用保存版本、停服维护会话共享及过期处理 |

## Windows 浏览器验收

安装 PowerShell 7 和 Chrome 后，使用上述 Debug 构建运行以下五个场景。Chrome 安装在其他位置时，可在任一命令末尾加 `-ChromePath 'D:\Apps\Chrome\chrome.exe'`。脚本自行启动使用临时配置的管理宿主和无头 Chrome。

```powershell
pwsh -NoProfile -File ./tests/browser-check.ps1
pwsh -NoProfile -File ./tests/browser-check.ps1 -ManagedTunnel
pwsh -NoProfile -File ./tests/browser-check.ps1 -PortConflict
pwsh -NoProfile -File ./tests/browser-check.ps1 -CleanupFault
pwsh -NoProfile -File ./tests/browser-check.ps1 -SettingsRecovery
```

默认场景关闭全部管理标签页后，从独立 MCP 客户端读文件，再打开管理页核对 RunId 和日志。`-ManagedTunnel` 使用本地替身进程验证双标签页启停与重试。`-PortConflict` 占用真实端口，`-CleanupFault` 注入首次释放失败，两者分别核对故障主操作、按 RunId 查看日志和重试。`-SettingsRecovery` 验证草稿冲突、完整反向 diff 和显式恢复，并逐字节核对恢复后的文件。

## 与旧版用例对照

旧版已在 `winui-final:tests/second-batch-coverage.md` 记录跨层去重，在 `winui-final:tests/third-batch-results.md` 记录故障矩阵。下表列出此次发布前复核的场景。

| 旧版用例或场景 | 新版归属与取舍 |
| --- | --- |
| `RecoveryStorageGuardChecks` 的目录链接与容量边界 | `patch_faults` 中的 `RecoveryStorageChecks` 使用 Windows junction 或 Linux 目录符号链接，覆盖存储内含链接和存储祖先为链接。实际填满记录槽后尝试恢复，核对原清单、备份和项目文件，再释放一个槽完成恢复。精确字节上限及临时清单所需空间用数值边界验证。 |
| `RecordedPatchFaultChecks`、`RecoveryRestoreFaultChecks` | `patch_faults` 核对代表性故障后的磁盘内容、记录 ID 和最终状态；`apply_patch` 负责成功往返和过期预览；浏览器只需复核所有者能看到并确认的结果。 |
| `ConfigurationSaveChecks`、`RuntimeSnapshotChecks`、`RuntimeDiagnosticsChecks` | `configuration`、`settings_recovery` 和 `management` 检查修订与宿主状态；浏览器场景检查双页交互、离页保护和日志导航。 |
| WinUI 控件、三种权限模式、专用 Git 和 rg 工具 | 对应的旧接口已退役；现行管理页、两种接入认证和 Bash 分别由上面的浏览器、认证与命令执行用例覆盖。 |

**覆盖边界。** 这次的链接夹具覆盖目录及其祖先。旧版的悬空文件链接、扫描深度和条目数上限，以及恢复写入各阶段的完整取消矩阵，仍可在修改相应实现时按需迁入。第 8 步另用实际发布包和既有恢复记录副本验收。
