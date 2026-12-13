using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ServerChat.Protocol;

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

    private async void LoadEarlier(object sender, RoutedEventArgs e)
    {
        _follow = false;
        await _chat.LoadEarlierAsync();
        if (Messages.Items.Count > 0) Messages.ScrollIntoView(Messages.Items[0]);
    }

    private void OpenActions(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    private async void EditMessage(object sender, RoutedEventArgs e)
    {
        if (((MenuItem)sender).DataContext is not ChatLine line) return;
        var input = new TextBox
        {
            Text = line.Text, MaxLength = ProtocolLimits.MaxTextLength, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 120, Padding = new Thickness(8)
        };
        var save = new Button { Content = "Сохранить", IsDefault = true, Width = 120, Height = 34 };
        var cancel = new Button { Content = "Отмена", IsCancel = true, Width = 100, Margin = new Thickness(8, 0, 0, 0) };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0), Children = { save, cancel }
        };
        var dialog = new Window
        {
            Title = "Изменить сообщение", Owner = this, ShowInTaskbar = false, Width = 440,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, FontSize = 15,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Children = { input, actions } }
        };
        input.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        save.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() == true && input.Text != line.Text) await _chat.ChangeAsync(line, input.Text);
    }

    private async void DeleteMessage(object sender, RoutedEventArgs e)
    {
        if (((MenuItem)sender).DataContext is not ChatLine line) return;
        if (MessageBox.Show(this, "Удалить сообщение у всех участников?", "Удаление сообщения",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            await _chat.ChangeAsync(line, null);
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
