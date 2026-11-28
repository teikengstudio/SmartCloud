using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace SmartCloud.Desktop;

public sealed partial class SmartCloudBrowser
{
    private sealed class ExtraSettings
    {
        private readonly CheckBox _autoStart;
        private readonly CheckBox _transferNotifications;
        private readonly (TextBox Target, TextBox Name, TextBox Icon)[] _programs;
        private readonly TextBox _hiddenSubjects;
        private readonly StackPanel _rulePanel = new() { Spacing = 12 };
        private readonly List<(TextBox Path, TextBox Message)> _rules = [];

        public UIElement Content { get; }

        public ExtraSettings(DesktopOptions options, IntPtr windowHandle, Action<string> showError)
        {
            _autoStart = new CheckBox { Content = "登录 Windows 时自动启动", IsChecked = options.AutoStart };
            _transferNotifications = new CheckBox { Content = "显示 Windows 上传和下载通知", IsChecked = options.TransferNotifications };
            var form = new StackPanel { Spacing = 8, Children = { _autoStart, _transferNotifications } };
            form.Children.Add(UpdateAssociationControls());
            form.Children.Add(new TextBlock
            {
                Text = "快速启动支持本地 .exe 绝对路径、加引号的 .exe 路径加参数，或 http://、https:// 链接。留空目标可移除此项。",
                TextWrapping = TextWrapping.Wrap,
            });
            _programs = new (TextBox, TextBox, TextBox)[options.QuickProgramSlotCount];
            for (int i = 0; i < _programs.Length; i++)
            {
                var appearance = i < options.QuickProgramAppearance.Length ? options.QuickProgramAppearance[i] : null;
                var target = new TextBox
                {
                    Header = $"快速启动 {i + 1}：目标",
                    PlaceholderText = "\"C:\\Program Files\\App\\app.exe\" --参数",
                    Text = i < options.QuickPrograms.Length ? options.QuickPrograms[i] ?? "" : "",
                };
                var name = new TextBox { Header = "显示名（可选）", Text = appearance?.DisplayName ?? "" };
                var icon = new TextBox
                {
                    Header = "自定义图标（可选）",
                    PlaceholderText = "本地图片路径，留空使用默认图标",
                    Text = appearance?.IconPath ?? "",
                };
                _programs[i] = (target, name, icon);
                form.Children.Add(new StackPanel
                {
                    Spacing = 4,
                    Children = { BrowseRow(target, "浏览 EXE", [".exe"]), name, BrowseRow(icon, "浏览图标", QuickLaunchTarget.IconExtensions) },
                });
            }

            _hiddenSubjects = Multiline("不显示快速上课窗口的科目（每行一个）", string.Join(Environment.NewLine, options.HiddenSubjects));
            form.Children.Add(_hiddenSubjects);
            form.Children.Add(new TextBlock { Text = "欢迎规则" });
            form.Children.Add(_rulePanel);
            foreach (var rule in options.WelcomeRules)
                if (rule is not null)
                    AddRule(rule.Path, rule.Message);
            var add = new Button { Content = "添加欢迎规则" };
            add.Click += (_, _) => AddRule(null, null).Focus(FocusState.Programmatic);
            form.Children.Add(add);
            Content = form;

            Grid BrowseRow(TextBox editor, string label, IReadOnlyList<string> extensions)
            {
                var button = new Button { Content = label, IsEnabled = windowHandle != IntPtr.Zero, VerticalAlignment = VerticalAlignment.Bottom };
                button.Click += async (_, _) =>
                {
                    try
                    {
                        var picker = new FileOpenPicker();
                        WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
                        foreach (var extension in extensions) picker.FileTypeFilter.Add(extension);
                        if (await picker.PickSingleFileAsync() is { Path.Length: > 0 } file)
                            editor.Text = file.Path;
                    }
                    catch (Exception ex) { showError($"无法打开文件选择器：{ex.Message}"); }
                };
                var row = new Grid { ColumnSpacing = 6, Children = { editor, button } };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(button, 1);
                return row;
            }
        }

        private static UIElement UpdateAssociationControls()
        {
            var register = new Button { Content = "注册 .scup" };
            var unregister = new Button { Content = "取消注册 .scup" };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { register, unregister } };
            var hint = new TextBlock
            {
                Text = "仅为当前 Windows 用户设置，点击即生效，无需保存。建议从固定安装位置注册；移动 SmartCloud 后，请在新位置重新注册。",
                TextWrapping = TextWrapping.Wrap,
            };
            var status = new InfoBar { IsClosable = true };
            const string chooseApp = "如需更改默认应用，请在 Windows 设置 → 应用 → 默认应用中搜索 .scup，或右键 .scup 文件并选择「打开方式」→「选择其他应用」。";
            register.Click += (_, _) => Apply(true);
            unregister.Click += (_, _) => Apply(false);
            return new StackPanel { Spacing = 4, Children = { buttons, hint, status } };

            void Apply(bool enable)
            {
                status.Severity = InfoBarSeverity.Informational;
                try
                {
                    status.Message = enable
                        ? DesktopUpdateAssociation.Register()
                            ? $"已为当前用户注册 .scup，可尝试双击文件。{chooseApp}"
                            : $"已将 SmartCloud 添加到 .scup 的「打开方式」，未更改现有默认应用。{chooseApp}请选择 SmartCloud。"
                        : DesktopUpdateAssociation.Unregister()
                            ? $"已移除 SmartCloud 为当前用户建立的 .scup 注册。{chooseApp}"
                            : "未找到 SmartCloud 为当前用户建立的 .scup 注册。";
                }
                catch (Exception ex)
                {
                    status.Severity = InfoBarSeverity.Error;
                    status.Message = $"{(enable ? "注册" : "取消注册")} .scup 失败：{ex.Message}";
                }
                status.IsOpen = true;
            }
        }

        public DesktopOptions Read(DesktopOptions current)
        {
            var programs = new string[_programs.Length];
            var appearance = new QuickProgramAppearance?[_programs.Length];
            for (int i = 0; i < programs.Length; i++)
            {
                var editors = _programs[i];
                string target = editors.Target.Text;
                programs[i] = "";
                if (string.IsNullOrWhiteSpace(target)) continue;
                if (!QuickLaunchTarget.TryParse(target, out _))
                    throw new ArgumentException($"快速启动 {i + 1}：请输入本地 .exe 绝对路径；如需添加参数，请用双引号括住路径。也可以输入完整的 http:// 或 https:// 链接。");
                string name = editors.Name.Text.Trim();
                if (name.Any(char.IsControl))
                    throw new ArgumentException($"快速启动 {i + 1}：显示名含有无效字符。");
                string customIcon = editors.Icon.Text.Trim();
                string? iconPath = QuickLaunchTarget.GetIconPath(customIcon);
                if (customIcon.Length != 0 && iconPath is null)
                    throw new ArgumentException($"快速启动 {i + 1}：图标必须是本地 ICO、PNG、JPG、BMP 或 GIF 图片的绝对路径。");
                programs[i] = target;
                if (name.Length != 0 || iconPath is not null)
                    appearance[i] = new(name.Length == 0 ? null : name, iconPath);
            }

            var subjects = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in _hiddenSubjects.Text.AsSpan().EnumerateLines())
            {
                var trimmed = line.Trim();
                if (trimmed.IsEmpty) continue;
                string subject;
                try { subject = trimmed.ToString().Normalize(NormalizationForm.FormC); }
                catch (ArgumentException) { throw new ArgumentException("科目名称含有无效字符，请检查后重试。"); }
                if (seen.Add(subject)) subjects.Add(subject);
            }

            var rules = new List<WelcomeRule>(_rules.Count);
            for (int i = 0; i < _rules.Count; i++)
            {
                var path = _rules[i].Path.Text.Trim();
                var message = _rules[i].Message.Text.Trim();
                if (path.Length == 0 && message.Length == 0) continue;
                if (SplitCloudPath(path) is not { Length: > 0 } parts || Array.Exists(parts, string.IsNullOrWhiteSpace))
                    throw new ArgumentException($"欢迎规则 {i + 1} 的云盘路径无效，请填写有效的云盘路径。");
                if (message.Length == 0)
                    throw new ArgumentException($"请填写欢迎规则 {i + 1} 的消息，或删除该规则。");
                rules.Add(new WelcomeRule(path, message));
            }

            return current with
            {
                AutoStart = _autoStart.IsChecked == true,
                TransferNotifications = _transferNotifications.IsChecked == true,
                QuickPrograms = programs,
                QuickProgramAppearance = appearance,
                HiddenSubjects = subjects.ToArray(),
                WelcomeRules = rules.ToArray(),
            };
        }

        private TextBox AddRule(string? path, string? message)
        {
            var pathEditor = new TextBox
            {
                Header = "云盘路径",
                PlaceholderText = @"例如：账户\云盘\文件夹",
                Text = path ?? string.Empty,
            };
            var messageEditor = Multiline("欢迎消息", message ?? string.Empty);
            var remove = new Button { Content = "删除此规则" };
            var row = new StackPanel { Spacing = 4, Children = { pathEditor, messageEditor, remove } };
            _rules.Add((pathEditor, messageEditor));
            _rulePanel.Children.Add(row);
            remove.Click += (_, _) =>
            {
                _rules.Remove((pathEditor, messageEditor));
                _rulePanel.Children.Remove(row);
            };
            return pathEditor;
        }

        private static TextBox Multiline(string header, string text)
        {
            var editor = new TextBox
            {
                Header = header,
                Text = text,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 72,
                MaxHeight = 150,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
            return editor;
        }
    }
}
