using System;
using NoSave.Models;
using NoSave.Services.Interfaces;
using NoSave.ViewModels;
using NoSave.Views;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace NoSave
{
    public partial class MainWindow : Window
    {
        private readonly IFirewallService _firewallService;
        private readonly FirewallModel _firewallModel;
        private readonly IRadminSyncService _sync;
        private DispatcherTimer _syncHintTimer;

        public MainWindow(
            IFirewallService firewallService,
            FirewallModel firewallModel,
            IRadminSyncService sync)
        {
            _firewallService = firewallService;
            _firewallModel = firewallModel;
            _sync = sync;

            InitializeComponent();

            Closing += MainWindowClosing;

            DataContext = new MainWindowVM(_firewallModel, sync);

            SetVersionInfo();
            MainFrame.Navigate(new MainPage(_firewallService, _firewallModel, sync));

            if (_sync != null)
            {
                _syncHintTimer = new DispatcherTimer();
                _syncHintTimer.Interval = TimeSpan.FromSeconds(8);
                _syncHintTimer.Tick += SyncHintTimer_Tick;
                _syncHintTimer.Start();
            }
        }

        private void SyncHintTimer_Tick(object sender, EventArgs e)
        {
            _syncHintTimer.Stop();
            if (!IsLoaded)
                return;

            MainWindowVM viewModel = DataContext as MainWindowVM;
            if (viewModel == null)
                return;

            string problem = viewModel.BuildSyncProblem();
            if (string.IsNullOrEmpty(problem))
                return;

            MessageBox.Show(
                problem,
                "NoSave",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void SetVersionInfo()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            VersionInfoBlock.Text = $"NoSave v{version.Major}.{version.Minor}.{version.Build}";
        }

        private void DragWindow(object sender, RoutedEventArgs e)
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed)
                DragMove();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void ExitButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OpenM310ClubLink(object sender, MouseButtonEventArgs e)
        {
            Process.Start("https://discord.gg/wJAbKFg2Ab");
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_syncHintTimer != null)
                _syncHintTimer.Stop();

            base.OnClosed(e);
        }

        private void MainWindowClosing(object sender, CancelEventArgs e)
        {
            if (!_firewallModel.IsRuleActive)
                return;

            MessageBoxResult result = MessageBox.Show(
                App.Localization.GetString("ServersBlockedCloseWarningMessage"),
                App.Localization.GetString("ServersBlockedCloseWarningTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
            }
        }
    }
}
