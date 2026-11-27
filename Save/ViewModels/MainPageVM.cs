using NoSave.Models;
using NoSave.MVVM;
using NoSave.Services;
using NoSave.Services.Interfaces;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace NoSave.ViewModels
{
    public class MainPageVM : ViewModelBase, IDisposable
    {
        private readonly IFirewallService _firewallService;
        private readonly FirewallModel _firewallModel;

        private readonly IGlobalHotkeyService _hotkeyService;
        private readonly IRadminSyncService _sync;
        private bool _isHotkeyRegistered;
        private bool? _pendingRemote;

        private string _ruleName = "NoSave";
        private string _remoteIP = "192.81.241.171";

        private bool _isBusy;

        public bool IsBusy
        {
            get { return _isBusy; }
            set
            {
                if (_isBusy != value)
                {
                    _isBusy = value;
                    OnPropertyChanged();
                }
            }
        }

        public string ButtonText => _firewallModel.IsRuleActive ? "Unblock R*" : "Block R*";

        public ICommand ToggleRuleCommand { get; }

        public MainPageVM(
            IFirewallService firewallService,
            FirewallModel firewallModel,
            IRadminSyncService sync)
        {
            _firewallService = firewallService;
            _firewallModel = firewallModel;
            _sync = sync;

            if (_sync != null)
                _sync.StateReceived += OnRemoteStateReceived;

            _firewallModel.PropertyChanged += OnFirewallModelPropertyChanged;

            _hotkeyService = new GlobalHotkeyService();
            ToggleRuleCommand = new RelayCommand(
                execute: async (obj) => await ToggleRule(),
                canExecute: (obj) => !IsBusy
            );

            _firewallModel.UpdateStatus();
        }

        public void RegisterHotkeys()
        {
            if (_isHotkeyRegistered)
                return;

            var keyToRegister = Key.F9;

            string configFileName = "hotkey.txt";
            string configFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, configFileName);

            if (File.Exists(configFilePath))
            {
                string keyNameFromFile = File.ReadAllText(configFilePath).Trim();

                if (Enum.TryParse<Key>(keyNameFromFile, true, out Key customKey))
                {
                    keyToRegister = customKey;
                }
            }
            
            bool registered = _hotkeyService.Register(keyToRegister);

            if (!registered)
            {
                MessageBox.Show(
                    App.Localization.GetString("HotkeyRegisterFailedMessage"),
                    App.Localization.GetString("HotkeyRegisterFailedTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                return;
            }

            _hotkeyService.HotkeyPressed += OnHotkeyPressed;
            _isHotkeyRegistered = true;
        }

        private async Task ToggleRule()
        {
            if (IsBusy)
                return;

            await SetRuleAsync(!_firewallModel.IsRuleActive, publish: true);
        }

        private void OnRemoteStateReceived(bool ruleActive)
        {
            var dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                ApplyRemoteState(ruleActive);
                return;
            }

            dispatcher.BeginInvoke(new Action(() => ApplyRemoteState(ruleActive)));
        }

        private async void ApplyRemoteState(bool ruleActive)
        {
            try
            {
                if (IsBusy)
                {
                    _pendingRemote = ruleActive;
                    return;
                }

                if (_firewallModel.IsRuleActive == ruleActive)
                    return;

                await SetRuleAsync(ruleActive, publish: false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
        }

        private async Task SetRuleAsync(bool enableRule, bool publish)
        {
            if (IsBusy || _firewallModel.IsRuleActive == enableRule)
                return;

            IsBusy = true;
            (ToggleRuleCommand as RelayCommand)?.RaiseCanExecuteChanged();
            Debug.WriteLine(publish ? "Toggle" : "Remote sync");

            try
            {
                await Task.Run(() =>
                {
                    if (enableRule)
                        _firewallService.AddRule(_ruleName, _remoteIP);
                    else
                        _firewallService.RemoveRule(_ruleName);
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
            finally
            {
                IsBusy = false;
                _firewallModel.UpdateStatus();
                (ToggleRuleCommand as RelayCommand)?.RaiseCanExecuteChanged();

                bool newerRemotePending = _pendingRemote.HasValue && _pendingRemote.Value != enableRule;
                if (publish
                    && _sync != null
                    && !newerRemotePending
                    && _firewallModel.IsRuleActive == enableRule)
                {
                    _sync.Publish(enableRule);
                }
            }

            if (!_pendingRemote.HasValue)
                return;

            bool pending = _pendingRemote.Value;
            _pendingRemote = null;
            if (_firewallModel.IsRuleActive != pending)
                await SetRuleAsync(pending, publish: false);
        }

        private void OnHotkeyPressed()
        {
            Debug.WriteLine("Hotkey pressed!");

            if (ToggleRuleCommand.CanExecute(null))
            {
                ToggleRuleCommand.Execute(null);
            }
            else
            {
                Debug.WriteLine("Command cannot be executed right now.");
            }
        }

        private void OnFirewallModelPropertyChanged(
            object sender,
            PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FirewallModel.IsRuleActive))
            {
                OnPropertyChanged(nameof(ButtonText));
            }
        }

        public void Dispose()
        {
            if (_sync != null)
                _sync.StateReceived -= OnRemoteStateReceived;

            if (!_isHotkeyRegistered)
                return;

            _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
            _hotkeyService.Dispose();
            _isHotkeyRegistered = false;
        }
    }
}