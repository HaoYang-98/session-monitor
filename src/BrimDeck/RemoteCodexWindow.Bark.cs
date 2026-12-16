using System.Windows;
using System.Windows.Controls;
using BrimDeck.Core;

namespace BrimDeck;

internal sealed partial class RemoteCodexWindow
{
    private RemoteBarkOptions _barkOptions = new();
    private readonly PasswordBox _barkAddress = new() { MaxLength = 2048, Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBlock _barkMessage = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _barkStatus = new() { TextWrapping = TextWrapping.Wrap, FontSize = 10.5, Margin = new Thickness(0, 4, 0, 0) };
    private RemoteBarkNotifier _barkNotifier = null!;
    private bool _testingBark;

    private Border BuildBarkOptions(DeckSettings settings, RemoteBarkNotifier bark)
    {
        _barkOptions = settings.RemoteBark; _barkNotifier = bark;
        _barkAddress.Password = _passwordStore.Read(RemoteBarkNotifier.SecretId);
        var body = new StackPanel();
        body.Children.Add(UI.Text(Loc.T("手机推送（Bark）", "Phone notifications (Bark)"), 15, _palette.Primary, FontWeights.SemiBold));
        var enabled = new CheckBox { Content = Loc.T("启用 Bark 手机推送", "Enable Bark phone notifications"),
            IsChecked = _barkOptions.Enabled, Foreground = Foreground, Margin = new Thickness(0, 9, 0, 8) };
        enabled.Checked += (_, _) => _barkOptions = _barkOptions with { Enabled = true };
        enabled.Unchecked += (_, _) => _barkOptions = _barkOptions with { Enabled = false };
        body.Children.Add(enabled);
        _barkAddress.ToolTip = Loc.T("例如 https://api.day.app/你的Key/；也可粘贴带示例文字的完整地址。", "For example https://api.day.app/your_key/; URLs containing sample message text also work.");
        StyleInput(_barkAddress);
        body.Children.Add(Field(Loc.T("推送地址 / Key（本机加密保存）", "Push URL / key (stored encrypted on this PC)"), _barkAddress));
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var completion = new CheckBox { Content = Loc.T("完成时推送", "On completion"), IsChecked = _barkOptions.Completion,
            Foreground = Foreground, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        completion.Checked += (_, _) => _barkOptions = _barkOptions with { Completion = true };
        completion.Unchecked += (_, _) => _barkOptions = _barkOptions with { Completion = false };
        actions.Children.Add(completion);
        var waiting = new CheckBox { Content = Loc.T("等待回复 / 审批时推送", "On reply / approval needed"), IsChecked = _barkOptions.Waiting,
            Foreground = Foreground, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        waiting.Checked += (_, _) => _barkOptions = _barkOptions with { Waiting = true };
        waiting.Unchecked += (_, _) => _barkOptions = _barkOptions with { Waiting = false };
        actions.Children.Add(waiting);
        var test = Button(Loc.T("发送测试通知", "Send test notification"), () => { });
        test.Click += async (_, _) =>
        {
            if (_testingBark) return;
            _testingBark = true; test.IsEnabled = false;
            _barkMessage.Text = Loc.T("正在发送测试通知…", "Sending test notification…");
            try
            {
                var result = await bark.TestAsync(_barkAddress.Password, _lifetime.Token);
                if (!_lifetime.IsCancellationRequested) _barkMessage.Text = result.Message;
            }
            catch (ArgumentException ex) { _barkMessage.Text = ex.Message; }
            catch (OperationCanceledException) { }
            finally { _testingBark = false; test.IsEnabled = true; }
        };
        actions.Children.Add(test); body.Children.Add(actions);
        body.Children.Add(UI.Text(Loc.T("单行标题：✅ 234 · 会话名称 · 16:30；长名称会简写，实际字号由 iOS 决定。",
            "Single title: ✅ 234 · Session · 16:30. Long names are shortened; iOS controls the font size."), 10.5, _palette.Secondary));
        body.Children.Add(UI.Text(Loc.T("点击“应用选择”后生效。手机推送与电脑提醒独立，只关注已勾选会话的新状态变化。",
            "Apply selection to save. Phone and desktop reminders are independent and follow new state changes in selected sessions."), 10.5, _palette.Secondary));
        _barkMessage.Foreground = _barkStatus.Foreground = UI.Brush(_palette.Secondary);
        body.Children.Add(_barkMessage); body.Children.Add(_barkStatus);
        UpdateBarkStatus(); bark.StatusChanged += UpdateBarkStatus;
        return Card(body);
    }

    private void UpdateBarkStatus()
    {
        if (!_lifetime.IsCancellationRequested) _barkStatus.Text = Loc.T("最近自动推送：", "Last automatic push: ") + _barkNotifier.LastStatus;
    }
}
