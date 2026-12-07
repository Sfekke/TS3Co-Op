using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TS3CoOp.Gui
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        private void OnHostNav(object? sender, RoutedEventArgs e)
        {
            ShowPage(true);
        }

        private void OnJoinNav(object? sender, RoutedEventArgs e)
        {
            ShowPage(false);
        }

        // Shows one page and lights up its button.
        private void ShowPage(bool host)
        {
            HostPage.IsVisible = host;
            JoinPage.IsVisible = !host;
            HostNav.Classes.Set("selected", host);
            JoinNav.Classes.Set("selected", !host);
        }
    }
}