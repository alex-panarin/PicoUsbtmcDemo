using Avalonia.Controls;
using System;

namespace PicoUsbtmcDemo.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as IDisposable)?.Dispose();
        base.OnClosed(e);
    }

    private void BtnReset_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
    }
}