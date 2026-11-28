using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SmartCloud.Desktop;

internal enum DesktopNoticeKind { Welcome, Failure, Lesson, Update, FilesChanged, SignIn }

public sealed partial class SmartCloudBrowser
{
    private const int NoticeHistoryLimit = 30;
    private const int NoticeBannerLimit = 3;
    private readonly List<DesktopNotice> _notices = [];
    private Flyout? _noticeCenter;
    private StackPanel? _noticeCenterItems;
    private TextBlock? _noticeCenterEmpty;
    private DataTemplate? _noticeCardTemplate;
    private bool _noticeCenterOpen;

    private sealed class DesktopNotice(DesktopNoticeKind kind, string title, string body, string? button,
        Func<Task>? action, string? key)
    {
        public DesktopNoticeKind Kind { get; } = kind;
        public string Title { get; } = title;
        public string Body { get; } = body;
        public string? Button { get; } = button;
        public Func<Task>? Action { get; } = action;
        public string? Key { get; } = key;
        public Border? Banner;
        public DispatcherQueueTimer? Timer;
    }

    private void InitializeNotifications()
    {
        if (_noticeCenter is not null)
            return;

        var heading = new TextBlock { Text = "通知中心", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var empty = new TextBlock { Text = "暂无通知" };
        var items = new StackPanel { Spacing = 8 };
        var scroll = new ScrollViewer { Content = items, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var content = new StackPanel { Spacing = 10, MaxWidth = 348 };
        content.Children.Add(heading);
        content.Children.Add(empty);
        content.Children.Add(scroll);

        _noticeCenterItems = items;
        _noticeCenterEmpty = empty;
        _noticeCenter = new Flyout { Content = content, Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        _noticeCenter.Opening += NoticeCenter_Opening;
        _noticeCenter.Closed += NoticeCenter_Closed;
        AutomationProperties.SetName(NoticeCenterButton, "通知中心");
        ToolTipService.SetToolTip(NoticeCenterButton, "通知中心");
        NoticeCenterButton.Flyout = _noticeCenter;
        UpdateNoticeCenterStatus();
    }

    private void DetachNotifications()
    {
        if (_noticeCenter is not { } center)
            return;

        center.Opening -= NoticeCenter_Opening;
        center.Closed -= NoticeCenter_Closed;
        center.Hide();
        NoticeCenterButton.Flyout = null;
        _noticeCenter = null;
        _noticeCenterOpen = false;
        _noticeCenterItems?.Children.Clear();
        _noticeCenterItems = null;
        _noticeCenterEmpty = null;
        _noticeCardTemplate = null;
        foreach (var notice in _notices)
            StopNoticeTimer(notice);
        _notices.Clear();
        NoticeBannerHost.Children.Clear();
    }

    // A timeout hides only the banner. The center retains the notice and its action.
    private void Notify(DesktopNoticeKind kind, string title, string body, string? button = null,
        Func<Task>? action = null, TimeSpan? displayFor = null, string? key = null)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => Notify(kind, title, body, button, action, displayFor, key));
            return;
        }
        if (_closed || _noticeCenter is null)
            return;

        if (key is not null)
            DismissNotice(key);
        if (_notices.Count == NoticeHistoryLimit)
            RemoveNotice(_notices.Count - 1);

        var notice = new DesktopNotice(kind, title, body, button, action, key);
        _notices.Insert(0, notice);
        if (_noticeCenterOpen)
            _noticeCenterItems!.Children.Insert(0, CreateNoticeCard(notice, isBanner: false));
        UpdateNoticeCenterStatus();

        if (displayFor is null || displayFor.Value > TimeSpan.Zero)
        {
            // ponytail: cap overlays; older banners remain actionable in the center.
            if (NoticeBannerHost.Children.Count == NoticeBannerLimit && _notices.FindLast(item => item.Banner is not null) is { } oldest)
                HideNoticeBanner(oldest);
            notice.Banner = CreateNoticeCard(notice, isBanner: true);
            NoticeBannerHost.Children.Add(notice.Banner);
            if (displayFor is { } duration)
            {
                var timer = DispatcherQueue.CreateTimer();
                timer.IsRepeating = false;
                timer.Interval = duration;
                timer.Tick += NoticeTimer_Tick;
                notice.Timer = timer;
                timer.Start();
            }
        }

        if (NoticeCenterButton.XamlRoot is not null)
            FrameworkElementAutomationPeer.CreatePeerForElement(NoticeCenterButton)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent,
                string.IsNullOrWhiteSpace(body) ? title : $"{title}：{body}", "SmartCloudNotice");
    }

    private void DismissNotice(string key)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => DismissNotice(key));
            return;
        }
        RemoveNotice(_notices.FindIndex(notice => string.Equals(notice.Key, key, StringComparison.Ordinal)));
    }

    private void RemoveNotice(int index)
    {
        if (index < 0)
            return;
        var notice = _notices[index];
        _notices.RemoveAt(index);
        HideNoticeBanner(notice);
        if (_noticeCenterOpen && _noticeCenterItems is { } center)
        {
            var card = (Border)center.Children[index];
            if (NoticeCardHasFocus(card))
            {
                if (center.Children.Count == 1)
                    _noticeCenter?.Hide();
                else
                {
                    var adjacent = (Border)center.Children[index + 1 < center.Children.Count ? index + 1 : index - 1];
                    ((Button)adjacent.FindName("Acknowledge")).Focus(FocusState.Programmatic);
                }
            }
            if (_noticeCenterOpen)
                center.Children.RemoveAt(index);
        }
        UpdateNoticeCenterStatus();
    }

    private void NoticeTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_notices.Find(item => ReferenceEquals(item.Timer, sender)) is { } notice)
            HideNoticeBanner(notice);
    }

    private void StopNoticeTimer(DesktopNotice notice)
    {
        if (notice.Timer is not { } timer)
            return;
        notice.Timer = null;
        timer.Tick -= NoticeTimer_Tick;
        timer.Stop();
    }

    private void HideNoticeBanner(DesktopNotice notice)
    {
        StopNoticeTimer(notice);
        if (notice.Banner is not { } banner)
            return;
        if (NoticeCardHasFocus(banner))
            NoticeCenterButton.Focus(FocusState.Programmatic);
        NoticeBannerHost.Children.Remove(banner);
        notice.Banner = null;
    }

    private static bool NoticeCardHasFocus(Border card) => card.XamlRoot is { } root &&
        FocusManager.GetFocusedElement(root) is Button focused &&
        (ReferenceEquals(focused, card.FindName("Acknowledge")) || ReferenceEquals(focused, card.FindName("NoticeAction")));

    private void NoticeCenter_Opening(object? sender, object args)
    {
        _noticeCenterOpen = true;
        var items = _noticeCenterItems!;
        items.Children.Clear();
        double windowWidth = NoticeCenterButton.XamlRoot?.Size.Width ?? 396;
        ((StackPanel)_noticeCenter!.Content).Width = Math.Clamp(windowWidth - 48, 1, 348);
        foreach (var notice in _notices)
            items.Children.Add(CreateNoticeCard(notice, isBanner: false));
    }

    private void NoticeCenter_Closed(object? sender, object args)
    {
        _noticeCenterOpen = false;
        _noticeCenterItems?.Children.Clear();
    }

    private void UpdateNoticeCenterStatus()
    {
        if (_noticeCenterEmpty is { } empty)
            empty.Visibility = _notices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(NoticeCenterButton, _notices.Count == 0 ? "暂无通知" : $"{_notices.Count} 条通知");
    }

    private Border CreateNoticeCard(DesktopNotice notice, bool isBanner)
    {
        _noticeCardTemplate ??= (DataTemplate)XamlReader.Load($$"""
            <DataTemplate xmlns="{{XamlNamespace}}" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Border Padding="12" CornerRadius="8" BorderThickness="1"
                      Background="{ThemeResource SolidBackgroundFillColorSecondaryBrush}"
                      BorderBrush="{ThemeResource ControlStrokeColorDefaultBrush}">
                <Grid ColumnSpacing="10" RowSpacing="8">
                  <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>
                  <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="Auto"/></Grid.RowDefinitions>
                  <Image x:Name="NoticeIcon" Width="34" Height="34" VerticalAlignment="Top" AutomationProperties.AccessibilityView="Raw"/>
                  <StackPanel Grid.Column="1" Spacing="3">
                    <TextBlock x:Name="NoticeTitle" TextWrapping="Wrap" FontWeight="SemiBold" AutomationProperties.HeadingLevel="Level2"/>
                    <TextBlock x:Name="NoticeBody" TextWrapping="Wrap" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
                  </StackPanel>
                  <StackPanel Grid.Row="1" Grid.ColumnSpan="2" Orientation="Horizontal" HorizontalAlignment="Right" Spacing="8">
                    <Button x:Name="NoticeAction" Visibility="Collapsed"/>
                    <Button x:Name="Acknowledge" Content="知道了"/>
                  </StackPanel>
                </Grid>
              </Border>
            </DataTemplate>
            """);

        var card = (Border)_noticeCardTemplate.LoadContent();
        var icon = (Image)card.FindName("NoticeIcon");
        icon.Source = new SvgImageSource(new Uri($"ms-appx:///Assets/Notice{notice.Kind}.svg"));
        var title = (TextBlock)card.FindName("NoticeTitle");
        var body = (TextBlock)card.FindName("NoticeBody");
        title.Text = notice.Title;
        body.Text = notice.Body;
        body.Visibility = string.IsNullOrWhiteSpace(notice.Body) ? Visibility.Collapsed : Visibility.Visible;
        if (isBanner)
        {
            title.MaxLines = 2;
            body.MaxLines = 3;
            title.TextTrimming = body.TextTrimming = TextTrimming.CharacterEllipsis;
        }

        var acknowledge = (Button)card.FindName("Acknowledge");
        AutomationProperties.SetName(acknowledge, $"知道了：{notice.Title}");
        acknowledge.Click += (_, _) => RemoveNotice(_notices.IndexOf(notice));
        if (notice.Action is { } action && !string.IsNullOrWhiteSpace(notice.Button))
        {
            var button = (Button)card.FindName("NoticeAction");
            button.Content = notice.Button;
            button.Visibility = Visibility.Visible;
            AutomationProperties.SetName(button, $"{notice.Button}：{notice.Title}");
            button.Click += async (_, _) =>
            {
                int index = _notices.IndexOf(notice);
                if (_closed || index < 0)
                    return;
                _noticeCenter?.Hide();
                RemoveNotice(index);
                try
                {
                    await action();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _connection?.Record("Notification action", ex);
                    Notify(DesktopNoticeKind.Failure, "通知操作失败", "请稍后再试。", displayFor: TimeSpan.FromSeconds(10));
                }
            };
        }
        return card;
    }
}
