using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private string[] _recentModels = [];
    private JLinkTarget[] _jlinkTargets = [];
    private CancellationTokenSource? _jlinkQuery;

    private void ResetJLinkCatalog()
    {
        _jlinkQuery?.Cancel();
        _jlinkQuery = null;
        _jlinkTargets = [];
        JLinkDevice.IsSuggestionListOpen = false;
        JLinkDevice.ItemsSource = null;
    }

    private bool Searchable => !_flashUpdating && !_closed && _flashTask == null &&
        _flashKind == FlashBackend.JFlash && string.IsNullOrWhiteSpace(FlashConfig.Text);

    private void JLinkDeviceFocused(object sender, RoutedEventArgs args)
    {
        if (!Searchable || args.OriginalSource is not TextBox box) return;
        box.SelectAll();
        if (_recentModels.Length == 0) return;
        JLinkDevice.ItemsSource = _recentModels.Select(name =>
            _jlinkTargets.FirstOrDefault(d => d.Name == name) ?? new JLinkTarget(name, "最近使用", 0)).ToArray();
        JLinkDevice.IsSuggestionListOpen = true;
    }

    private void JLinkDeviceChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || !Searchable) return;
        ResetStepStatus();
        SuggestJLinkDevices();
    }

    private void JLinkQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!Searchable) return;
        var device = args.ChosenSuggestion as JLinkTarget ??
            _jlinkTargets.FirstOrDefault(d => d.Name.Equals(args.QueryText.Trim(), StringComparison.OrdinalIgnoreCase));
        if (device == null)
        {
            DispatcherQueue.TryEnqueue(SuggestJLinkDevices);
            return;
        }
        JLinkDevice.Text = device.Name;
        JLinkDevice.IsSuggestionListOpen = false;
        ResetStepStatus();
        FlashStatus.Text = device.Name + "  ·  " + device.Detail;
        RememberJLinkModel(device.Name);
    }

    private void RememberJLinkModel(string name)
    {
        _recentModels = _recentModels.Prepend(name).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        SaveFlashProfiles();
    }

    private async void SuggestJLinkDevices()
    {
        if (!Searchable || _jlinkQuery != null) return;
        if (_jlinkTargets.Length == 0)
        {
            var tool = FlashTool.Text.Trim();
            using var query = _jlinkQuery = new();
            FlashStatus.Text = "正在读取本机 J-Link 型号库…";
            try
            {
                var targets = await Task.Run(() => JLinkCatalog.ReadAsync(tool, query.Token));
                if (query.IsCancellationRequested || !Searchable) return;
                _jlinkTargets = targets;
            }
            catch (Exception ex)
            {
                if (!query.IsCancellationRequested && Searchable)
                    FlashStatus.Text = ex.Message + " 可手动输入完整型号。";
                return;
            }
            finally { if (_jlinkQuery == query) _jlinkQuery = null; }
        }
        // Read the latest input, even if several keys arrived during the initial export.
        string text = JLinkDevice.Text.Trim();
        var suggestions = JLinkCatalog.Search(_jlinkTargets, text, _recentModels);
        if (JLinkDevice.XamlRoot == null) return;
        // WinUI gives keyboard focus to the inner TextBox, even while the
        // AutoSuggestBox itself reports Unfocused.
        var focus = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(JLinkDevice.XamlRoot) as DependencyObject;
        while (focus != null && focus != JLinkDevice)
            focus = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(focus);
        if (focus == null) return;
        JLinkDevice.ItemsSource = suggestions;
        JLinkDevice.IsSuggestionListOpen = suggestions.Length != 0;
        FlashStatus.Text = suggestions.Length switch
        {
            0 => "本机型号库无匹配项，可输入完整型号或检查 J-Link 版本。",
            1 when suggestions[0].Name.Equals(text, StringComparison.OrdinalIgnoreCase) => suggestions[0].Detail,
            40 => "显示前 40 个型号，请继续输入筛选。",
            _ => $"匹配 {suggestions.Length} 个型号，选中后点击「连接」。"
        };
    }
}
