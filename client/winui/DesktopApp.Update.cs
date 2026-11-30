namespace SmartCloud.Desktop;

public sealed partial class DesktopApp
{
    private bool silentUpdatePreparing;
    private DesktopUpdate.Staged? silentUpdate;
    private bool NoVisibleWindows => windows.Count == (hiddenWindow is null ? 0 : 1);

    private void RouteLaunch(DesktopLaunch request)
    {
        if (quitting) return;
        if (request.SilentUpdate) _ = PrepareSilentUpdateAsync(request);
        else DispatchLaunch(request);
    }

    private async Task PrepareSilentUpdateAsync(DesktopLaunch request)
    {
        if (silentUpdatePreparing || silentUpdate is not null)
        {
            DesktopUpdate.LogSilentUpdate("已有更新正在准备或等待安装；本次请求未替换它。");
            return;
        }

        silentUpdatePreparing = true;
        try
        {
            if (request.Error is not null || request.Update is not { } package)
                throw new ArgumentException(request.Error ?? "未提供更新包。");
            if (stop is not { } lifetime) return;
            var staged = await DesktopUpdate.StageAsync(package, signature =>
            {
                var reason = signature == DesktopUpdate.PackageSignature.Missing ? "更新包没有签名" : "更新包签名无法验证";
                DesktopUpdate.LogSilentUpdate(request.AllowUntrustedUpdate
                    ? $"警告：{reason}；按命令行显式授权继续。"
                    : $"警告：{reason}；请双击更新包确认，或显式传入 --allow-untrusted-update。");
                return Task.FromResult(request.AllowUntrustedUpdate);
            }, lifetime.Token);
            if (quitting) { staged?.Dispose(); return; }
            silentUpdate = staged;
            if (staged is not null) DesktopUpdate.LogSilentUpdate("更新已准备，等待所有窗口关闭。");
            else if (NoVisibleWindows && !KeepResident) Environment.ExitCode = 1;
        }
        catch (OperationCanceledException) when (quitting) { }
        catch (Exception ex) when (DesktopUpdate.IsUpdateFailure(ex))
        {
            DesktopUpdate.LogSilentUpdate($"无法准备更新：{ex.Message}");
            if (NoVisibleWindows && !KeepResident) Environment.ExitCode = 1;
        }
        finally
        {
            silentUpdatePreparing = false;
            if (!quitting && NoVisibleWindows)
            {
                InstallSilentUpdateIfIdle();
                if (!KeepResident) Quit();
            }
        }
    }

    private void InstallSilentUpdateIfIdle()
    {
        if (!NoVisibleWindows || silentUpdate is not { } staged) return;
        silentUpdate = null;
        using (staged)
        {
            try
            {
                DesktopUpdate.Install(staged, ["--silent"]);
                Quit();
            }
            catch (Exception ex) when (DesktopUpdate.IsUpdateFailure(ex))
            {
                DesktopUpdate.LogSilentUpdate($"无法开始安装：{ex}");
                if (!KeepResident) { Environment.ExitCode = 1; Quit(); }
            }
        }
    }
}
