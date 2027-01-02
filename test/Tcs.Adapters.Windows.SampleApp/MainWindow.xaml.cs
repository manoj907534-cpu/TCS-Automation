using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Tcs.Adapters.Windows.SampleApp;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void GreetButton_Click(object sender, RoutedEventArgs e)
    {
        var name = string.IsNullOrWhiteSpace(NameInput.Text) ? "World" : NameInput.Text.Trim();
        StatusLabel.Text = $"Hello, {name}!";
    }

    private void AgreeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        AgreeLabel.Text = AgreeCheckBox.IsChecked == true ? "Agreed" : "Not agreed";
    }

    private void OptionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OptionComboBox.SelectedItem is ComboBoxItem item)
        {
            OptionLabel.Text = item.Content?.ToString() ?? "None";
        }
    }

    private void DelayedButton_Click(object sender, RoutedEventArgs e)
    {
        DelayedLabel.Visibility = Visibility.Collapsed;
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            DelayedLabel.Visibility = Visibility.Visible;
        };
        timer.Start();
    }
}
