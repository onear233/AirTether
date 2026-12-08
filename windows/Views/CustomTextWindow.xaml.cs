using System.Windows;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AirTether.Views;

public partial class CustomTextWindow : FluentWindow
{
    public string ResultText { get; private set; } = "";

    public CustomTextWindow(string currentText)
    {
        InitializeComponent();
        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);

        ResultText = currentText;
        TbCustomText.Text = currentText;
        Loaded += (_, _) =>
        {
            TbCustomText.Focus();
            TbCustomText.SelectAll();
        };
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        ResultText = "";
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        ResultText = TbCustomText.Text.Trim();
        DialogResult = true;
        Close();
    }
}
