using System;
using NoSave.Models;
using NoSave.MVVM;
using NoSave.Services;
using NoSave.Services.Interfaces;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace NoSave.ViewModels
{
    public class MainWindowVM : ViewModelBase
    {
        private static readonly SolidColorBrush WaitingBrush = CreateBrush(0x5C, 0x61, 0x64);
        private static readonly SolidColorBrush PartialBrush = CreateBrush(0xAD, 0xB2, 0xB5);
        private static readonly SolidColorBrush ReadyBrush = CreateBrush(0x7F, 0xBE, 0x9A);

        private readonly FirewallModel _firewallModel;
        private readonly IRadminSyncService _sync;

        public bool IsRuleActive => _firewallModel.IsRuleActive;

        public string SyncStatusText
        {
            get
            {
                if (_sync == null)
                    return string.Empty;

                return _sync.PlayerCount.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + RadminSyncService.MaxPlayers.ToString(CultureInfo.InvariantCulture);
            }
        }

        public Brush SyncStatusBrush
        {
            get
            {
                if (_sync == null || !_sync.IsBound)
                    return WaitingBrush;

                if (_sync.PlayerCount >= RadminSyncService.MaxPlayers)
                    return ReadyBrush;

                return PartialBrush;
            }
        }

        public string SyncStatusToolTip
        {
            get
            {
                string problem = BuildSyncProblem();
                if (problem != null)
                    return problem;

                if (_sync == null || App.Localization == null)
                    return null;

                return string.Format(
                    CultureInfo.CurrentCulture,
                    App.Localization.GetString("SyncPlayers"),
                    _sync.LocalAddress,
                    _sync.PlayerCount);
            }
        }

        public string BuildSyncProblem()
        {
            if (_sync == null || App.Localization == null || _sync.PlayerCount >= 2)
                return null;

            if (!_sync.IsBound)
            {
                if (string.IsNullOrEmpty(_sync.LastError))
                    return App.Localization.GetString("SyncRadminMissing");

                return string.Format(
                    CultureInfo.CurrentCulture,
                    App.Localization.GetString("SyncPortFailed"),
                    _sync.LocalAddress,
                    _sync.LastError);
            }

            if (_sync.ListedOwnAddress)
            {
                return string.Format(
                    CultureInfo.CurrentCulture,
                    App.Localization.GetString("SyncOwnAddress"),
                    _sync.LocalAddress);
            }

            string peers = _sync.ConfiguredPeersText;
            if (string.IsNullOrEmpty(peers))
                peers = App.Localization.GetString("SyncWaitNobody");

            string message = string.Format(
                CultureInfo.CurrentCulture,
                App.Localization.GetString("SyncStillAlone"),
                _sync.LocalAddress,
                peers);

            if (!string.IsNullOrEmpty(_sync.TransportStatus))
                message += Environment.NewLine + _sync.TransportStatus;

            return message;
        }

        public Visibility SyncStatusVisibility
        {
            get { return _sync == null ? Visibility.Collapsed : Visibility.Visible; }
        }

        public MainWindowVM(FirewallModel firewallModel, IRadminSyncService sync)
        {
            _firewallModel = firewallModel;
            _sync = sync;
            _firewallModel.PropertyChanged += OnFirewallModelPropertyChanged;

            if (_sync != null)
                _sync.StatusChanged += OnSyncStatusChanged;
        }

        private void OnSyncStatusChanged()
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                RaiseSyncProperties();
                return;
            }

            dispatcher.BeginInvoke(new System.Action(RaiseSyncProperties));
        }

        private void RaiseSyncProperties()
        {
            OnPropertyChanged(nameof(SyncStatusText));
            OnPropertyChanged(nameof(SyncStatusBrush));
            OnPropertyChanged(nameof(SyncStatusToolTip));
        }

        private static SolidColorBrush CreateBrush(byte red, byte green, byte blue)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        private void OnFirewallModelPropertyChanged(
            object sender,
            PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FirewallModel.IsRuleActive))
            {
                OnPropertyChanged(nameof(IsRuleActive));
            }
        }
    }
}
