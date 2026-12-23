# MiniMcp 管理页

以下截图来自实际运行的 Blazor 管理页，以 2 倍像素密度截取。账号和本机路径使用示例值，端口以你的配置为准。点击图片可查看原图。

**两个对话共用一个连接。** 会话 #1 在 `handbook/main` 读取了项目技能，会话 #2 在 `notes/main` 找到配置文件、搜索语言选项并提交补丁。点击会话编号可查看各自的日志。

[![概览中两个项目各自的会话、分支和最近结果](images/overview.png)](images/overview.png)

**从提交追到原工作区。** 在补丁结果旁点“查看记录”，核对目录、分支和完整反向差异，再决定是否恢复。

[![notes 工作区内 preferences.json 的反向预览与恢复入口](images/recovery.png)](images/recovery.png)

<details>
<summary>展开查看同目录排队、取消结果、双项目设置、Git worktree 与深色概览</summary>

会话 #2 执行检查时，另一个共用目录的会话 #3 正在等待。点会话 #3 旁的“取消调用”只会撤掉这一项。

[![notes 的两个会话共用目录，分别显示运行中和等待执行](images/overview-bash.png)](images/overview-bash.png)

筛选到 `notes/main` 后，可以看到一个命令已取消，另一个命令正常退出。勾选预演与提交两条记录即可复制摘要。

[![运行日志中选中的补丁记录、已取消的调用和退出码 0](images/logs.png)](images/logs.png)

[![设置页中 notes 和 handbook 的目录与分支校验结果](images/settings.png)](images/settings.png)

在**设置 → 管理 Git worktree** 预览起点提交、分支和目标目录，确认后创建并登记。重启服务后可在另一个对话中打开 `notes/docs`。工作完成后可查看差异并保留目录，或按[清理条件](usage.md)移除由管理页创建的工作区。

[![从 notes/main 创建 task/docs 分支并将新目录登记为 notes/docs](images/worktrees.png)](images/worktrees.png)

[![深色主题下的双项目概览](images/overview-dark.png)](images/overview-dark.png)

</details>

更多操作见[使用指南](usage.md)。复现截图见[测试清单](testing.md)。
