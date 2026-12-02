using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace EchoGarage.App.Views;

/// <summary>
/// 遵循当前应用主题的通用消息框，替代原生 <see cref="MessageBox"/>。
/// </summary>
public partial class ThemedMessageWindow : ThemedWindow
{
    private static readonly Geometry InfoGeometry =
        Geometry.Parse("M 16,10 L 16,10.4 M 16,14 L 16,22");

    private static readonly Geometry QuestionGeometry =
        Geometry.Parse("M 12.8,12.5 A 3.4,3.4 0 1 1 18.4,15 C 17.5,16 16,16.5 16,18.2 M 16,21.8 L 16,22.2");

    private static readonly Geometry WarningGeometry =
        Geometry.Parse("M 16,9.5 L 16,17.5 M 16,21.5 L 16,22");

    private static readonly Geometry ErrorGeometry =
        Geometry.Parse("M 11.5,11.5 L 20.5,20.5 M 20.5,11.5 L 11.5,20.5");

    private readonly string _message;
    private readonly MessageBoxButton _buttons;
    private readonly Button? _initialFocusButton;

    private ThemedMessageWindow(
        string message,
        string title,
        MessageBoxButton buttons,
        MessageBoxImage icon,
        MessageBoxResult defaultResult)
    {
        InitializeComponent();

        _message = message;
        _buttons = buttons;

        Title = string.IsNullOrWhiteSpace(title) ? "EchoGarage" : title;
        MessageText.Text = message;

        Result = GetCancelFallbackResult(buttons);
        ConfigureIcon(icon);
        _initialFocusButton = ConfigureButtons(buttons, defaultResult);
    }

    public MessageBoxResult Result { get; private set; }

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.Information,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var window = new ThemedMessageWindow(message, title, buttons, icon, defaultResult);
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        window.ShowDialog();
        return window.Result;
    }

    private void ConfigureIcon(MessageBoxImage icon)
    {
        switch (icon)
        {
            case MessageBoxImage.None:
                IconHost.Visibility = Visibility.Collapsed;
                break;

            case MessageBoxImage.Information:
                ApplyIconStyle("AccentBrush", InfoGeometry);
                break;

            case MessageBoxImage.Question:
                ApplyIconStyle("AccentBrush", QuestionGeometry);
                break;

            case MessageBoxImage.Warning:
                ApplyIconStyle("DangerBrush", WarningGeometry);
                break;

            case MessageBoxImage.Error:
                ApplyIconStyle("DangerBrush", ErrorGeometry);
                break;

            default:
                IconHost.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void ApplyIconStyle(string brushKey, Geometry geometry)
    {
        IconHost.Visibility = Visibility.Visible;
        IconCircle.SetResourceReference(Shape.FillProperty, brushKey);
        IconGlyph.SetResourceReference(Shape.StrokeProperty, brushKey);
        IconGlyph.Data = geometry;
    }

    private Button? ConfigureButtons(MessageBoxButton buttons, MessageBoxResult defaultResult)
    {
        switch (buttons)
        {
            case MessageBoxButton.OK:
                OkButton.Visibility = Visibility.Visible;
                OkButton.IsDefault = true;
                return OkButton;

            case MessageBoxButton.OKCancel:
                CancelButton.Visibility = Visibility.Visible;
                OkButton.Visibility = Visibility.Visible;
                if (defaultResult == MessageBoxResult.Cancel)
                {
                    CancelButton.IsDefault = true;
                    return CancelButton;
                }

                OkButton.IsDefault = true;
                return OkButton;

            case MessageBoxButton.YesNo:
                NoButton.Visibility = Visibility.Visible;
                YesButton.Visibility = Visibility.Visible;
                if (defaultResult == MessageBoxResult.No)
                {
                    NoButton.IsDefault = true;
                    return NoButton;
                }

                YesButton.IsDefault = true;
                return YesButton;

            case MessageBoxButton.YesNoCancel:
                CancelButton.Visibility = Visibility.Visible;
                NoButton.Visibility = Visibility.Visible;
                YesButton.Visibility = Visibility.Visible;
                if (defaultResult == MessageBoxResult.Cancel)
                {
                    CancelButton.IsDefault = true;
                    return CancelButton;
                }

                if (defaultResult == MessageBoxResult.No)
                {
                    NoButton.IsDefault = true;
                    return NoButton;
                }

                YesButton.IsDefault = true;
                return YesButton;

            default:
                OkButton.Visibility = Visibility.Visible;
                OkButton.IsDefault = true;
                return OkButton;
        }
    }

    private static MessageBoxResult GetCancelFallbackResult(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OK => MessageBoxResult.OK,
        MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
        MessageBoxButton.YesNo => MessageBoxResult.No,
        MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
        _ => MessageBoxResult.OK
    };

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _initialFocusButton?.Focus();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Result = GetCancelFallbackResult(_buttons);
            Close();
            return;
        }

        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            try
            {
                Clipboard.SetText(_message);
            }
            catch (ExternalException)
            {
                // Clipboard locked by another process.
            }

            e.Handled = true;
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.OK;
        Close();
    }

    private void OnYesClick(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Yes;
        Close();
    }

    private void OnNoClick(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.No;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Cancel;
        Close();
    }
}
