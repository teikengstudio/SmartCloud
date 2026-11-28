# SmartCloud 桌面版变更记录

## 云文件与快速上课

- 已用空间取个人云盘 2002 的 `usersize`（字节）；账户总空间仍取 2006 的 `disksize`（KiB）。已用空间缺失时显示未知，不误报为 512 MB 或 0。登录遇到可重试的错误时最多额外尝试五次。
- 标题栏对临时无效的系统尺寸使用安全值，避免创建 `GridLength` 时崩溃。
- 下载时可选「快速下载」「快速下载并打开」或「另存为」。前两项存入与预览相同的科目目录；另存为仍不覆盖已有文件。
- 文件无法由默认程序打开时交给资源管理器处理；对可执行、脚本、快捷方式或未知类型仅在资源管理器中定位，不执行。
- 设置可为当前用户注册或取消注册 `.scup`（SmartCloud Update Pack）。打开更新包会自动计算并显示 SHA-256；与可信渠道核对后再确认安装，无需输入摘要。
- 文件列表的「日期」优先显示明确的修改时间；服务端只返回创建时间时，列表改用创建时间，详情分别标明。
- 多窗口时关闭只影响当前窗口；最后一个窗口仍遵循后台驻留设置。
- 快速上课的快捷启动支持自定义显示名和图标、带参数的 EXE（如 `"C:\Program Files\App\App.exe" --参数`）、HTTP(S) 链接。
- 未处理异常或检测到的致命进程退出显示崩溃报告，记录到 `%LOCALAPPDATA%\YuWang\CrashReports`。可恢复的上传、登录和网络失败只走原有任务状态及常规诊断，记录到 `%LOCALAPPDATA%\YuWang\Logs\operations.log`，不会弹出崩溃窗口。
- 默认从 ClassIsland 识别科目。换科后首次打开对应个人云盘时显示快速上课；不再展示按科目保存，可从设置中重新启用。预览保存到 `我的文档\Yuwang\科目名\原始文件名`，在个人云盘根目录可打开该目录。同名文件不另行编号，下载验证通过后替换。
- 快速上课标题为 `快速上课·科目`，使用无边框固定窗口，标题、课件和操作按钮居中排列；「打开我的云盘」为更大的系统强调色按钮。
- 「打开我的云盘」优先激活已在对应个人盘内的窗口，保留该窗口所在的目录。
- 应用内通知在状态栏任务列表右侧；Windows 传输通知可在设置中关闭。请求结果无法确认时，不直接重发写操作。
- Windows 传输通知保留显示但不播放声音。另存为遇到目标目录无写权限时，已验证的下载留在缓存，通知列出实际路径；不会覆盖已有文件。
- 点击地址栏空白处，或按 Ctrl+L、Alt+D，可以输入云盘路径；点击上级面包屑仍会跳转。个人盘使用五位教职工号（如 `10437\课件`），共享盘使用本地固定编号 `001`–`099`。右键「复制路径」和「属性」显示同一路径。
- ClassIsland 换课后自动刷新当前科目强调和切换通知；打开快速上课或点击切换时重新查询，避免用上一节课的结果。
- 「设置」显示程序版本与许可证；Windows 文件属性也包含版本信息。

### 发布更新包

在 GitHub 发布 `vX.Y.Z` 或 `vX.Y.Z-rc.1` 后，Actions 从该标签构建 Windows x64 的 `.scup` 和 `.scup.sha256`。标签版本同时用于程序版本和包名；不要移动已发布的标签。也可手动运行构建并核验打包，不会创建 Release。

安装包包含 Microsoft SDK 可再分发组件，适用独立条款（见 `licenses/Runtime-NOTICES.txt`）。维护者确认已满足再分发条件后，将仓库 Actions 变量 `WINDOWS_SDK_REDISTRIBUTION_APPROVED` 设为 `true`，正式发布时才会自动附上二进制文件。

### 启动参数

```powershell
.\SmartCloud.exe --silent
.\SmartCloud.exe --account "科目名"
.\SmartCloud.exe --account "用户名" --open '课件\第一课.txt'
.\SmartCloud.exe --open '10437\课件\第一课.txt'
.\SmartCloud.exe --quick-lesson
.\SmartCloud.exe --quick-lesson --account "科目名"
.\SmartCloud.exe 'C:\Packages\SmartCloud.scup'
.\SmartCloud.exe --update 'C:\Packages\SmartCloud.scup' --update-sha256 '<独立核验的 SHA-256>'
```

`--account` 匹配已保存的用户名、昵称或科目，不接收密码。`--open` 操作的是云盘，不是本地路径。打开文件会先缓存，再交给 Windows 处理。

更新仅用于 `%LOCALAPPDATA%\Programs\SmartCloud` 下的本地 NTFS 安装，使用普通用户运行。完整 x64 发布文件直接放在 ZIP 根目录，不打包运行时；摘要应从可信渠道独立取得。验证通过后在通知中心点击「安装」。更新确认成功后只删除能够验证归属的旧版；无法验证的旧目录会保留。目标机器需安装 x64 Windows App Runtime 2.7、.NET Desktop 10 和 VC++ 运行库。
