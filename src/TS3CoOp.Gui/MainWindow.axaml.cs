using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TS3CoOp.Gui
{
    public partial class MainWindow : Window
    {
        // What the round play button does. It follows whichever of Host or Join you picked last.
        private bool playHost = true;

        public MainWindow()
        {
            InitializeComponent();
            ShowPage(HomePage, HomeNav);
        }

        private void OnHomeNav(object? sender, RoutedEventArgs e)
        {
            ShowPage(HomePage, HomeNav);
        }

        private void OnHostNav(object? sender, RoutedEventArgs e)
        {
            playHost = true;
            ShowPage(HostPage, HostNav);
        }

        private void OnJoinNav(object? sender, RoutedEventArgs e)
        {
            playHost = false;
            ShowPage(JoinPage, JoinNav);
        }

        private void OnSettingsNav(object? sender, RoutedEventArgs e)
        {
            ShowPage(SettingsPage, SettingsNav);
        }

        private void OnPlay(object? sender, RoutedEventArgs e)
        {
            // Next step: start the real server, launcher and bridge here.
            if (playHost)
                AddLog("Play: would start hosting.");
            else
                AddLog("Play: would join " + JoinAddress.Text + ".");
        }

        // Shows one page, lights up its menu button, and updates the text under the play button.
        private void ShowPage(Control page, Button nav)
        {
            Control[] pages = { HomePage, HostPage, JoinPage, SettingsPage };
            foreach (Control p in pages)
                p.IsVisible = p == page;

            Button[] navs = { HomeNav, HostNav, JoinNav, SettingsNav };
            foreach (Button b in navs)
                b.Classes.Set("selected", b == nav);

            PlayLabel.Text = playHost ? "Host a game" : "Join a game";
        }

        // Adds a line to the log and scrolls down to it.
        private void AddLog(string line)
        {
            Log.Text += "\n" + line;
            LogScroll.ScrollToEnd();
        }
    }
}