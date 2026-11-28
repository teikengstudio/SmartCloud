// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Globalization;

namespace SmartCloud.Desktop
{
    internal static class DesktopText
    {
        // Labels from Files.App/Strings/zh-Hans/Resources.resw.
        internal static string Get(string key) => key switch
        {
            "Cancel" => "取消",
            "Copy" => "复制",
            "Cut" => "剪切",
            "Delete" => "删除",
            "EmptyFolder.Text" => "此文件夹为空。",
            "Open" => "打开",
            "OpenInNewWindow" => "在新窗口中打开",
            "Password" => "密码",
            "Paste" => "粘贴",
            "Refresh" => "刷新",
            "Rename" => "重命名",
            "SmartCloudNewFolder" => "新建文件夹",
            "SmartCloudName" => "名称",
            "SmartCloudInvalidName" => "请输入有效的 Windows 文件或文件夹名称。",
            "SmartCloudNameConflict" => "此处已有同名的文件或文件夹。",
            "SmartCloudEntryChanged" => "项目已更改或不存在，请刷新后重试。",
            "SmartCloudMutationUnconfirmed" => "无法确认更改，请刷新后检查结果。",
            "SmartCloudServerRejected" => "服务器拒绝了此操作。",
            "Save" => "保存",
            "Settings" => "设置",
            "ThisPC" => "云文件",
            "SmartCloudAccount" => "教师账户",
            "SmartCloudDrives" => "设备和驱动器",
            "SmartCloudNetworkLocations" => "网络位置",
            "SmartCloudNewWindow" => "新建窗口",
            "SmartCloudNoMatches" => "没有匹配的项目。",
            "SmartCloudNoTeacherDrives" => "尚未添加教师云盘",
            "SmartCloudOneSelected" => "已选择 1 个项目",
            "SmartCloudPersonalDrive" => "个人云盘 · A 盘",
            "SmartCloudSelectedCount" => "已选择 {0} 个项目",
            "SmartCloudCredentialsRequired" => "请输入用户名和密码。",
            "SmartCloudEditCredentials" => "编辑凭据",
            "SmartCloudEditSubject" => "编辑科目",
            "SmartCloudEndpoint" => "服务器地址",
            "SmartCloudEnroll" => "登录其他账户",
            "SmartCloudFilesOnly" => "请选择文件而不是文件夹。",
            "SmartCloudFtpDisabled" => "设置中未启用 FTP 上传。",
            "SmartCloudInvalidEndpoint" => "请输入有效的 HTTPS 地址，或允许 HTTP。不要包含凭据、查询参数或片段。",
            "SmartCloudInvalidMove" => "无法将文件夹移动到自身。",
            "SmartCloudItemCount" => "{0} 个项目",
            "SmartCloudKeepReady" => "关闭窗口后继续运行",
            "SmartCloudLegacyHttp" => "允许未加密的 HTTP",
            "SmartCloudLogin" => "登录",
            "SmartCloudLoginFailed" => "无法登录或读取云盘。",
            "SmartCloudLoginName" => "用户名",
            "SmartCloudNewPassword" => "新密码",
            "SmartCloudNoPersonalDrive" => "此账户没有 A 盘。",
            "SmartCloudNotConfigured" => "请在设置中填写服务器地址。",
            "SmartCloudOperationFailed" => "操作失败。",
            "SmartCloudPlainFtp" => "允许通过未加密的 FTP 上传",
            "SmartCloudQuit" => "退出 SmartCloud",
            "SmartCloudRefreshFailed" => "无法刷新。",
            "SmartCloudRemoveAccount" => "移除账户",
            "SmartCloudSaveAccount" => "保存账户",
            "SmartCloudSettingsChanged" => "设置已在另一个窗口中更改。",
            "SmartCloudSettingsFailed" => "无法访问设置。",
            "SmartCloudSubject" => "科目",
            "SmartCloudTitle" => "SmartCloud",
            _ => key,
        };

        private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

        internal static string FormatSize(long size)
        {
            double value = size;
            int unit = 0;
            while (Math.Abs(value) >= 1024 && unit < SizeUnits.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return string.Create(CultureInfo.GetCultureInfo("zh-Hans"), $"{value:0.##} {SizeUnits[unit]}");
        }

        internal static string FormatQuota(long bytes)
        {
            const long mb = 1L << 20;
            const long gb = 1L << 30;
            if (bytes is > 0 and < mb / 100)
                return "<0.01 MB";
            return bytes < gb
                ? FormattableString.Invariant($"{bytes / (double)mb:0.##} MB")
                : FormattableString.Invariant($"{bytes / (double)gb:0.##} GB");
        }
    }
}