using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ServerChat.Desktop;

public partial class MainWindow : Window
{
    private readonly ChatViewModel _chat = new();
    private bool _follow = true;
    private bool _scrollPending;
    private bool _closing;
    private bool _canClose;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _chat;
        Loaded += (_, _) => NameBox.Focus();
        _chat.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(ChatViewModel.Online) && _chat.Online)
            {
                _follow = true;
                Dispatcher.InvokeAsync(() => Composer.Focus(), DispatcherPriority.Input);
                ScrollToLatest();
            }
        };
        _chat.Lines.CollectionChanged += (_, _) => ScrollToLatest();
    }

    private void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.VerticalChange != 0)
            _follow = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 0.01;
    }

    private void ScrollToLatest()
    {
        if (!_follow || _scrollPending || _chat.Lines.Count == 0) return;
        _scrollPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _scrollPending = false;
            if (_follow && Messages.Items.Count > 0) Messages.ScrollIntoView(Messages.Items[Messages.Items.Count - 1]);
        }, DispatcherPriority.Loaded);
    }

    private async void ToggleConnection(object sender, RoutedEventArgs e) => await _chat.ToggleAsync();

    private async void NameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat || !_chat.CanEdit) return;
        e.Handled = true;
        await _chat.ToggleAsync();
    }

    private async void SendClick(object sender, RoutedEventArgs e)
    {
        Composer.Focus();
        await _chat.SendAsync();
    }

    private async void ComposerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat) return;
        e.Handled = true;
        await _chat.SendAsync();
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_canClose || _chat.CanEdit) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        IsEnabled = false;
        await _chat.DisconnectAsync();
        _canClose = true;
        await Dispatcher.InvokeAsync(Close);
    }
}
