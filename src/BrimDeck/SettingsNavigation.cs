using System.Windows.Controls;
using System.Windows.Threading;

namespace BrimDeck;

// Capture navigation intent on press, then let focus-loss commits and the input
// event finish before replacing page content. Rapid requests keep the last page.
internal sealed class SettingsNavigation(Dispatcher dispatcher, Action<int> open)
{
    private int? _pending;
    private bool _posted;

    internal void Attach(Button button, int page)
    {
        button.ClickMode = ClickMode.Press;
        button.Click += (_, _) => Request(page);
    }

    internal void Request(int page)
    {
        _pending = page;
        if (_posted) return;
        _posted = true;
        dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            _posted = false;
            if (_pending is not { } next) return;
            _pending = null;
            open(next);
        });
    }

    internal void Cancel() => _pending = null;
}
