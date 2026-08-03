using Avalonia.Controls;
using Avalonia.Interactivity;

namespace RTSP;

public partial class MessageBox : Window
{
    public static readonly Avalonia.StyledProperty<string> ContentProperty =
        Avalonia.AvaloniaProperty.Register<MessageBox, string>(nameof(Content));

    public string Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }
    
    public MessageBox()
    {
        InitializeComponent();
    }

    private void OnOkClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}