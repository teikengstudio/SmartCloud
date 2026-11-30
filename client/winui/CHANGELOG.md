# SmartCloud 桌面版变更记录

## 云文件与快速上课

- 已用空间取个人云盘 2002 的 `usersize`（字节）；账户总空间仍取 2006 的 `disksize`（KiB）。已用空间缺失时显示未知，不误报为 512 MB 或 0。登录遇到可重试的错误时最多额外尝试五次。
- 标题栏对临时无效的系统尺寸使用安全值，避免创建 `GridLength` 时崩溃。
- 下载时可选「快速下载」「快速下载并打开」或「另存为」。前两项存入与预览相同的科目目录；另存为仍不覆盖已有文件。
- 文件无法由默认程序打开时交给资源管理器处理；对可执行、脚本、快捷方式或未知类型仅在资源管理器中定位，不执行。
- 设置可为当前用户注册或取消注册 `.scup`（SmartCloud Update Pack）。打开更新包会自动验证发布者签名；没有签名或验证失败时，默认取消，也可在确认来源可信后手动继续。
- 文件列表的「日期」优先显示明确的修改时间；服务端只返回创建时间时，列表改用创建时间，详情分别标明。
- 多窗口时关闭只影响当前窗口；最后一个窗口仍遵循后台驻留设置。
- 快速上课的快捷启动支持自定义显示名和图标、带参数的 EXE（如 `"C:\Program Files\App\App.exe" --参数`）、HTTP(S) 链接。
- 未处理异常或检测到的致命进程退出显示崩溃报告，记录到 `%LOCALAPPDATA%\YuWang\CrashReports`。可恢复的上传、登录和网络失败只走原有任务状态及常规诊断，记录到 `%LOCALAPPDATA%\YuWang\Logs\operations.log`，不会弹出崩溃窗口。
- 默认从 ClassIsland 识别科目。换科后首次打开对应个人云盘时显示快速上课；不再展示按科目保存，可从设置中重新启用。预览保存到 `我的文档\Yuwang\科目名\原始文件名`，在个人云盘根目录可打开该目录。同名文件不另行编号，下载验证通过后替换。
- 快速上课标题为 `快速上课·科目`，使用无边框固定窗口，标题、课件和操作按钮居中排列；「打开我的云盘」为更大的系统强调色按钮。
- 快速上课中，快捷方式显示「启动中...」，未缓存的课件显示下载进度，其他按钮仍可用。最后一项操作结束 3 秒后自动关闭；再点击会重新计时。「打开我的云盘」「关闭窗口」「永远不再展示」立即关闭快速上课窗口。
- 「打开我的云盘」优先激活已在对应个人盘内的窗口，保留该窗口所在的目录。
- 应用内通知在状态栏任务列表右侧；Windows 传输通知可在设置中关闭。请求结果无法确认时，不直接重发写操作。
- Windows 传输通知保留显示但不播放声音。另存为遇到目标目录无写权限时，已验证的下载留在缓存，通知列出实际路径；不会覆盖已有文件。
- 点击地址栏空白处，或按 Ctrl+L、Alt+D，可以输入云盘路径；点击上级面包屑仍会跳转。个人盘使用五位教职工号（如 `10437\课件`），共享盘使用本地固定编号 `001`–`099`。右键「复制路径」和「属性」显示同一路径。
- ClassIsland 换课后自动刷新当前科目强调和切换通知；打开快速上课或点击切换时重新查询，避免用上一节课的结果。
- 「设置」显示程序版本与许可证；Windows 文件属性也包含版本信息。
- 更新确认框跟随窗口主题；窄窗口缩小导航栏和搜索框，文件详情改为覆盖显示，避免挤压列表。

### 发布更新包

在 GitHub 发布 `vX.Y.Z` 或 `vX.Y.Z-rc.1` 后，Actions 从该标签构建 Windows x64 发布目录，为程序文件加上 Authenticode 签名，再为整个 `.scup` 加上内嵌的发布者签名。标签版本同时用于程序版本和包名；不要移动已发布的标签。手动运行仅验证打包，不发布测试文件。

正式发布前，配置 Actions secrets `SMARTCLOUD_SIGNING_PFX`（含私钥的 RSA 代码签名 PFX，转 Base64）和 `SMARTCLOUD_SIGNING_PASSWORD`，以及变量 `SMARTCLOUD_UPDATE_PUBLIC_KEY`（同一证书的 RSA SubjectPublicKeyInfo，转 Base64）。正式发布缺少凭据或签名失败时不会上传未签名的包；请勿提交私钥。各第三方组件许可见 `licenses/Runtime-NOTICES.txt`。

可以使用自签名证书。发布脚本只在一次性的 GitHub 托管 runner 上临时信任与更新公钥匹配的证书，以验证 Authenticode；不会修改用户电脑上的信任设置。Windows 可能仍显示「未知发布者」，但内置对应公钥的 SmartCloud 无需安装证书即可验证 `.scup`。保留原签名密钥；改用不同公钥后，旧版本无法自动信任新包。

### 启动参数

```powershell
.\SmartCloud.exe --silent
.\SmartCloud.exe --account "科目名"
.\SmartCloud.exe --account "用户名" --open '课件\第一课.txt'
.\SmartCloud.exe --open '10437\课件\第一课.txt'
.\SmartCloud.exe --quick-lesson
.\SmartCloud.exe --quick-lesson --account "科目名"
.\SmartCloud.exe 'C:\Packages\SmartCloud.scup'
.\SmartCloud.exe --update 'C:\Packages\SmartCloud.scup'
```

直接打开 `.scup` 使用图形确认。`--update` 不打开窗口：后台准备，等所有窗口关闭后安装，并以 `--silent` 重启。未验证的包会写入警告，不会默认静默安装；如已从其他来源确认包可信，可显式追加 `--allow-untrusted-update`。后台记录位于 `%LOCALAPPDATA%\SmartCloud.Update\update.log`。

`--account` 匹配已保存的用户名、昵称或科目，不接收密码。`--open` 操作的是云盘，不是本地路径。打开文件会先缓存，再交给 Windows 处理。

更新写入当前运行的程序目录，不要求放在 `%LOCALAPPDATA%\Programs\SmartCloud`。支持固定盘及移动盘上普通用户可写的本地 NTFS 目录，不跟随符号链接或目录联接。安装会备份被替换的文件，保留包中未涉及的文件，并在新版本启动未确认时尝试回滚。完整 x64 发布文件位于 ZIP 根目录；直接打开包时可在通知中心点击「安装」。目标机器需安装 x64 Windows App Runtime 2.7、.NET Desktop 10 和 VC++ 运行库。
