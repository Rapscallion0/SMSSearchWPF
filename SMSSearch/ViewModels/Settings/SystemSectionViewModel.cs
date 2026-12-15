using SMS_Search.Services;
using SMS_Search.Utils;
using SMS_Search.Views;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.Generic;

namespace SMS_Search.ViewModels.Settings
{
    public partial class SystemSectionViewModel : SettingsSectionViewModel
    {
        private readonly ISettingsRepository _repository;
        private readonly ILoggerService _loggerService;
        private readonly IDialogService _dialogService;
        private readonly UpdateChecker _updateChecker;

        [ObservableProperty]
        private string _updateStatusMessage = "";

        [ObservableProperty]
        private string? _updateStatusColor = null;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
        private bool _isCheckingForUpdates;

        public override string Title => "System";
        public override ControlTemplate Icon => (ControlTemplate)System.Windows.Application.Current.FindResource("Icon_Nav_Logging");

        [ObservableProperty]
        private string _currentLogFile = "";

        [ObservableProperty]
        private string _currentSettingsFile = "";

        public SystemSectionViewModel(
            ISettingsRepository repository,
            ILoggerService loggerService,
            IDialogService dialogService,
            UpdateChecker updateChecker)
        {
            _repository = repository;
            _loggerService = loggerService;
            _dialogService = dialogService;
            _updateChecker = updateChecker;

            // IsEnabled
            var enabledStr = repository.GetValue(AppSettings.Sections.Logging, AppSettings.Keys.Enabled);
            IsEnabled = new ObservableSetting<bool>(
                repository, AppSettings.Sections.Logging, AppSettings.Keys.Enabled,
                enabledStr != "0", // Default true
                v => v ? "1" : "0");

            IsEnabled.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ObservableSetting<bool>.Value))
                {
                    // Update config immediately so LoggerService sees the change
                    _repository.SetValue(AppSettings.Sections.Logging, AppSettings.Keys.Enabled, IsEnabled.Value ? "1" : "0");
                    _loggerService.ApplyConfig();
                    UpdateCurrentLogFile();
                }
            };

            // LogLevel
            var levelStr = repository.GetValue(AppSettings.Sections.Logging, AppSettings.Keys.Level);
            if (!Enum.TryParse(levelStr, out SMS_Search.Utils.LogLevel level)) level = SMS_Search.Utils.LogLevel.Info;
            LogLevel = new ObservableSetting<SMS_Search.Utils.LogLevel>(
                repository, AppSettings.Sections.Logging, AppSettings.Keys.Level,
                level,
                v => v.ToString());

            LogLevel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ObservableSetting<SMS_Search.Utils.LogLevel>.Value))
                {
                    _repository.SetValue(AppSettings.Sections.Logging, AppSettings.Keys.Level, LogLevel.Value.ToString());
                    _loggerService.ApplyConfig();
                }
            };

            // RetentionDays
            var retentionStr = repository.GetValue(AppSettings.Sections.Logging, AppSettings.Keys.Retention);
            if (!int.TryParse(retentionStr, out int retention)) retention = 14;
            RetentionDays = new ObservableSetting<int>(
                repository, AppSettings.Sections.Logging, AppSettings.Keys.Retention,
                retention,
                v => v.ToString());

            RetentionDays.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ObservableSetting<int>.Value))
                {
                    _repository.SetValue(AppSettings.Sections.Logging, AppSettings.Keys.Retention, RetentionDays.Value.ToString());
                    _loggerService.ApplyConfig();
                }
            };

            UpdateCurrentLogFile();
            CurrentSettingsFile = PathHelper.GetSettingsPath();

            // Check Update
            var checkUpdateStr = repository.GetValue(AppSettings.Sections.System, AppSettings.Keys.CheckUpdate);
            CheckUpdate = new ObservableSetting<bool>(
                repository, AppSettings.Sections.System, AppSettings.Keys.CheckUpdate,
                checkUpdateStr == "1",
                v => v ? "1" : "0");

            string? exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            var version = exePath != null ? System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).FileVersion : "Unknown";
            UpdateStatusMessage = $"Your Version: v{version}";

            if (CheckUpdate.Value)
            {
                _ = CheckUpdateSilentAsync();
            }

        }

        private void UpdateCurrentLogFile()
        {
            CurrentLogFile = _loggerService.GetCurrentLogPath();
        }


        public ObservableSetting<bool> CheckUpdate { get; }

        private async Task CheckUpdateSilentAsync()
        {
            try
            {
                string? exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                var version = exePath != null ? System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).FileVersion : "Unknown";
                var info = await _updateChecker.CheckForUpdatesAsync();

                if (info.IsNewer)
                {
                    UpdateStatusMessage = $"An updated version is available!\n\nYour Version: v{version}\nAvailable Version: {info.Version}";
                    UpdateStatusColor = "Red";
                }
                else
                {
                    UpdateStatusMessage = $"Application is up to date: v{version}";
                    UpdateStatusColor = "Green";
                }
            }
            catch (Exception)
            {
                // Silent fail
            }
        }

        private bool CanCheckUpdate() => !IsCheckingForUpdates;

        [RelayCommand(CanExecute = nameof(CanCheckUpdate))]
        private async Task CheckUpdateAsync()
        {
            string? exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            var version = exePath != null ? System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).FileVersion : "Unknown";
            try
            {
                IsCheckingForUpdates = true;
                UpdateStatusMessage = "Checking for updates...";
                UpdateStatusColor = null;
                _loggerService.LogInfo("Manual update check triggered by user.");
                var info = await _updateChecker.CheckForUpdatesAsync();

                if (info.IsNewer)
                {
                    _loggerService.LogInfo($"Update found manually: {info.Version}");
                    UpdateStatusMessage = $"An updated version is available!\n\nYour Version: v{version}\nAvailable Version: {info.Version}";
                    UpdateStatusColor = "Red";

                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        var updateWindow = new SMS_Search.Views.Windows.UpdateWindow(info, _updateChecker);
                        updateWindow.Owner = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().FirstOrDefault(x => x.IsActive && !(x is SMS_Search.Views.ToastWindow)) ?? System.Windows.Application.Current.MainWindow;
                        updateWindow.ShowDialog();
                    });
                }
                else
                {
                    _loggerService.LogInfo($"No updates found manually. Current version is {version}");
                    UpdateStatusMessage = $"Application is up to date: v{version}";
                    UpdateStatusColor = "Green";
                    _dialogService.ShowToast("You are on the latest version.", "Update", ToastType.Success);
                }
            }
            catch (Exception ex)
            {
                _loggerService.LogError("Manual update check failed.", ex);
                UpdateStatusMessage = $"Failed to check for updates.";
                UpdateStatusColor = "Red";
                _dialogService.ShowToast("Failed to check for updates: " + ex.Message, "Update Error", ToastType.Error);
            }
            finally
            {
                IsCheckingForUpdates = false;
            }
        }

        public ObservableSetting<bool> IsEnabled { get; }
        public ObservableSetting<SMS_Search.Utils.LogLevel> LogLevel { get; }
        public ObservableSetting<int> RetentionDays { get; }

        public IEnumerable<SMS_Search.Utils.LogLevel> LogLevels => new[]
        {
            SMS_Search.Utils.LogLevel.Critical,
            SMS_Search.Utils.LogLevel.Error,
            SMS_Search.Utils.LogLevel.Warning,
            SMS_Search.Utils.LogLevel.Info,
            SMS_Search.Utils.LogLevel.Debug
        };

        [RelayCommand]
        private void OpenLogFile()
        {
            try
            {
                string path = CurrentLogFile;
                if (File.Exists(path))
                {
                    new Process
                    {
                        StartInfo = new ProcessStartInfo(path)
                        {
                            UseShellExecute = true
                        }
                    }.Start();
                }
                else
                {
                    // Maybe just open the folder if file doesn't exist
                    string? dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        new Process
                        {
                            StartInfo = new ProcessStartInfo(dir)
                            {
                                UseShellExecute = true
                            }
                        }.Start();
                    }
                    else
                    {
                        _dialogService.ShowToast("Log file or directory not found.", "Error", ToastType.Error);
                    }
                }
            }
            catch (Exception ex)
            {
                _loggerService.LogError("Failed to open log file", ex);
                _dialogService.ShowToast("Failed to open log file.", "Error", ToastType.Error);
            }
        }

        [RelayCommand]
        private void OpenLogFolder()
        {
            try
            {
                string path = CurrentLogFile;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    new Process
                    {
                        StartInfo = new ProcessStartInfo(dir)
                        {
                            UseShellExecute = true
                        }
                    }.Start();
                }
                else
                {
                    _dialogService.ShowToast("Log directory not found.", "Error", ToastType.Error);
                }
            }
            catch (Exception ex)
            {
                _loggerService.LogError("Failed to open log folder", ex);
                _dialogService.ShowToast("Failed to open log folder.", "Error", ToastType.Error);
            }
        }

        [RelayCommand]
        private void OpenSettingsFile()
        {
            try
            {
                string path = CurrentSettingsFile;
                if (File.Exists(path))
                {
                    new Process
                    {
                        StartInfo = new ProcessStartInfo(path)
                        {
                            UseShellExecute = true
                        }
                    }.Start();
                }
                else
                {
                    _dialogService.ShowToast("Settings file not found.", "Error", ToastType.Error);
                }
            }
            catch (Exception ex)
            {
                _loggerService.LogError("Failed to open settings file", ex);
                _dialogService.ShowToast("Failed to open settings file.", "Error", ToastType.Error);
            }
        }

        [RelayCommand]
        private async Task ResetEula()
        {
            await _repository.SaveAsync(AppSettings.Sections.General, AppSettings.Keys.Eula, "0");
            _dialogService.ShowToast("EULA has been reset. It will appear on next startup.", "Settings", ToastType.Info);
        }

        public override bool Matches(string query)
        {
             if (base.Matches(query)) return true;

             if ("Log".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;
             if ("Update".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;
             if ("Debug".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;
             if ("EULA".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;
             if ("Agreement".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;
             if ("License".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;
             if ("Reset".Contains(query, System.StringComparison.OrdinalIgnoreCase)) return true;

             return false;
        }
    }
}
