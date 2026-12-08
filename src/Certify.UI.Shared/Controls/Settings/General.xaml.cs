using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Certify.Models;
using Certify.Shared;
using Certify.SharedUtils;
using Certify.UI.Shared;

namespace Certify.UI.Controls.Settings
{
    /// <summary>
    /// Interaction logic for Settings.xaml
    /// </summary>
    public partial class General : UserControl
    {
        public class Model : BindableBase
        {
            public Certify.UI.ViewModel.AppViewModel MainViewModel => ViewModel.AppViewModel.Current;
            public Models.Preferences Prefs => MainViewModel.Preferences;
            public ServiceConfig ServiceConfig { get; set; } = new ServiceConfig();

            public bool SettingsInitialised { get; set; }

            public string[] LogLevels { get; } = ["information", "verbose", "debug"];

            public string[] PowershellExecutionPolicies { get; } = ["Bypass", "RemoteSigned", "Unrestricted", "AllSigned", "Restricted"];

            public KeyValuePair<string, string>[] KeyTypeList = new KeyValuePair<string, string>[] {
                new KeyValuePair<string,string>("ECDSA256", "ECDSA P-256" ),
                new KeyValuePair<string,string>("ECDSA384", "ECDSA P-384 (recommended)" ),
                new KeyValuePair<string,string>("ECDSA521", "ECDSA P-521" ),
                new KeyValuePair<string,string>("RS256", "RSA 2048" ),
                new KeyValuePair<string,string>("RS256_3072", "RSA 3072 (recommended)" ),
                new KeyValuePair<string,string>("RS256_4096", "RSA 4096" ),
                new KeyValuePair<string,string>(StandardKeyTypes.MLDSA44, "ML-DSA-44" ),
                new KeyValuePair<string,string>(StandardKeyTypes.MLDSA65, "ML-DSA-65" ),
                new KeyValuePair<string,string>(StandardKeyTypes.MLDSA87, "ML-DSA-87" )
            };

            public KeyValuePair<string, string>[] CsrCommonNameModeList = new KeyValuePair<string, string>[] {
                new KeyValuePair<string,string>(CsrCommonNameModes.IncludeInCsr, "Include CN in CSR (default)"),
                new KeyValuePair<string,string>(CsrCommonNameModes.Optional, "Optional")
            };

            public KeyValuePair<string, string>[] WindowsKeyStorageProviderList = new KeyValuePair<string, string>[] {
                new KeyValuePair<string,string>("", "System Default (CNG)"),
                new KeyValuePair<string,string>(WindowsKeyStorageProviders.EnhancedCryptographicProvider, "Legacy CSP - Microsoft Enhanced Cryptographic Provider v1.0"),
                new KeyValuePair<string,string>(WindowsKeyStorageProviders.RsaSChannelCryptographicProvider, "Legacy CSP - Microsoft RSA SChannel Cryptographic Provider")
            };
        }

        public class MaintenanceWindowViewModel
        {
            public string Id { get; set; }
            public string DisplayText { get; set; }
        }

        public Model EditModel { get; set; } = new Model();

        private ComboBox? CsrCommonNameModeSelector => CsrCommonNameModeSelectorControl;

        private ComboBox? WindowsKeyStorageProviderSelector => WindowsKeyStorageProviderSelectorControl;

        public General()
        {
            InitializeComponent();

            DataContext = EditModel;
        }

        private void Prefs_AfterPropertyChanged(object sender, EventArgs e)
        {
            if (EditModel.SettingsInitialised)
            {
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                EditModel.MainViewModel.SavePreferences();
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
            }
        }

        private void LoadCurrentSettings()
        {

            if (!EditModel.MainViewModel.IsServiceAvailable)
            {
                return;
            }

            if (EditModel.Prefs.CertificateCleanupMode == CertificateCleanupMode.None)
            {
                CertCleanup_None.IsChecked = true;
            }
            else if (EditModel.Prefs.CertificateCleanupMode == CertificateCleanupMode.AfterExpiry)
            {
                CertCleanup_AfterExpiry.IsChecked = true;
            }
            else if (EditModel.Prefs.CertificateCleanupMode == CertificateCleanupMode.AfterRenewal)
            {
                CertCleanup_AfterRenewal.IsChecked = true;
            }
            else if (EditModel.Prefs.CertificateCleanupMode == CertificateCleanupMode.FullCleanup)
            {
                CertCleanup_FullCleanup.IsChecked = true;
            }

            if (EditModel.Prefs.DefaultCertificateStore == "WebHosting")
            {
                CertStoreSelector.SelectedIndex = 1;
            }
            else
            {
                CertStoreSelector.SelectedIndex = 0;
            }

            // the deprecated day based modes are only offered while an instance is still configured to use one
            DeprecationWarning.Visibility = RenewalIntervalModes.IsDeprecatedMode(EditModel.Prefs.RenewalIntervalMode)
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (EditModel.Prefs.RenewalIntervalMode == RenewalIntervalModes.DaysBeforeExpiry)
            {
                RenewalIntervalMode_DaysBeforeExpiry.IsChecked = true;
                RenewalIntervalMode_DaysBeforeExpiry.Visibility = Visibility.Visible;
            }
            else if (EditModel.Prefs.RenewalIntervalMode == RenewalIntervalModes.DaysAfterLastRenewal)
            {
                RenewalIntervalMode_DaysAfterLastRenewal.IsChecked = true;
                RenewalIntervalMode_DaysAfterLastRenewal.Visibility = Visibility.Visible;
            }
            else
            {
                // PercentageLifetime, which is also the default for new configurations
                RenewalIntervalMode_PercentageLifetime.IsChecked = true;
            }

            DefaultKeyType.ItemsSource = EditModel.KeyTypeList;
            if (CsrCommonNameModeSelector != null)
            {
                CsrCommonNameModeSelector.ItemsSource = EditModel.CsrCommonNameModeList;
            }

            if (WindowsKeyStorageProviderSelector != null)
            {
                WindowsKeyStorageProviderSelector.ItemsSource = EditModel.WindowsKeyStorageProviderList;
                WindowsKeyStorageProviderSelector.SelectedValue = EditModel.Prefs.WindowsKeyStorageProvider ?? "";
            }

            if (string.IsNullOrEmpty(EditModel.Prefs.DefaultKeyType))
            {
                DefaultKeyType.SelectedValue = StandardKeyTypes.DefaultKeyType; // MS Exchange etc do not support ECDSA key types so we default to RSA 3072
            }
            else
            {
                DefaultKeyType.SelectedValue = EditModel.Prefs.DefaultKeyType;
            }

            UpdateKeyTypeRecommendation();

            if (string.IsNullOrEmpty(EditModel.Prefs.CsrCommonNameMode))
            {
                if (CsrCommonNameModeSelector != null)
                {
                    CsrCommonNameModeSelector.SelectedValue = CsrCommonNameModes.IncludeInCsr;
                }
            }
            else
            {
                if (CsrCommonNameModeSelector != null)
                {
                    CsrCommonNameModeSelector.SelectedValue = EditModel.Prefs.CsrCommonNameMode;
                }
            }

            ThemeSelector.SelectedValue = EditModel.MainViewModel.UISettings?.UITheme ?? EditModel.MainViewModel.DefaultUITheme;
            CultureSelector.SelectedValue = EditModel.MainViewModel.UISettings?.PreferredUICulture ?? "en-US";
            EditModel.ServiceConfig = EditModel.MainViewModel.GetAppServiceConfig() ?? new ServiceConfig();

            RefreshRewalIntervalLimits();

            // re-add property changed tracking for save
            EditModel.Prefs.AfterPropertyChanged -= Prefs_AfterPropertyChanged;
            EditModel.Prefs.AfterPropertyChanged += Prefs_AfterPropertyChanged;

            EditModel.SettingsInitialised = true;

            EditModel.RaisePropertyChangedEvent(null);

        }

        private void DefaultKeyType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateKeyTypeRecommendation();
        }

        private void UpdateKeyTypeRecommendation()
        {
            if (KeyTypeRecommendation == null)
            {
                return;
            }

            var selectedKeyType = DefaultKeyType?.SelectedValue?.ToString() ?? EditModel.Prefs?.DefaultKeyType;
            var recommendation = StandardKeyTypes.GetKeyTypeRecommendation(selectedKeyType, isInstanceDefault: true);

            KeyTypeRecommendation.Text = recommendation ?? string.Empty;
            KeyTypeRecommendation.Visibility = string.IsNullOrEmpty(recommendation) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void SettingsUpdated(object sender, RoutedEventArgs e)
        {
            if (EditModel.SettingsInitialised)
            {

                // cert cleanup mode
                if (CertCleanup_None.IsChecked == true)
                {
                    EditModel.Prefs.CertificateCleanupMode = CertificateCleanupMode.None;
                    EditModel.Prefs.EnableCertificateCleanup = false;
                }
                else if (CertCleanup_AfterExpiry.IsChecked == true)
                {
                    EditModel.Prefs.CertificateCleanupMode = CertificateCleanupMode.AfterExpiry;
                    EditModel.Prefs.EnableCertificateCleanup = true;
                }
                else if (CertCleanup_AfterRenewal.IsChecked == true)
                {
                    EditModel.Prefs.CertificateCleanupMode = CertificateCleanupMode.AfterRenewal;
                    EditModel.Prefs.EnableCertificateCleanup = true;
                }
                else if (CertCleanup_FullCleanup.IsChecked == true)
                {
                    EditModel.Prefs.CertificateCleanupMode = CertificateCleanupMode.FullCleanup;
                    EditModel.Prefs.EnableCertificateCleanup = true;
                }

                // cert store
                if (CertStoreSelector.SelectedIndex == 0)
                {
                    EditModel.Prefs.DefaultCertificateStore = null;
                }
                else
                {
                    EditModel.Prefs.DefaultCertificateStore = "WebHosting";
                }

                // renewal mode
                if (RenewalIntervalMode_DaysAfterLastRenewal.IsChecked == true)
                {
                    EditModel.Prefs.RenewalIntervalMode = RenewalIntervalModes.DaysAfterLastRenewal;
                }
                else if (RenewalIntervalMode_PercentageLifetime.IsChecked == true)
                {
                    EditModel.Prefs.RenewalIntervalMode = RenewalIntervalModes.PercentageLifetime;
                }
                else
                {
                    EditModel.Prefs.RenewalIntervalMode = RenewalIntervalModes.DaysBeforeExpiry;
                }

                DeprecationWarning.Visibility = RenewalIntervalModes.IsDeprecatedMode(EditModel.Prefs.RenewalIntervalMode)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                RefreshRewalIntervalLimits();

                EditModel.Prefs.CsrCommonNameMode = CsrCommonNameModeSelector?.SelectedValue?.ToString() ?? CsrCommonNameModes.IncludeInCsr;

                // an empty selection means use the system default provider
                var selectedKeyStorageProvider = WindowsKeyStorageProviderSelector?.SelectedValue?.ToString();
                EditModel.Prefs.WindowsKeyStorageProvider = string.IsNullOrWhiteSpace(selectedKeyStorageProvider) ? null : selectedKeyStorageProvider;

                // save settings
                await EditModel.MainViewModel.SavePreferences();

            }
        }

        /// <summary>
        /// Apply min/max setting to interval days (or percentage) input for the given mode
        /// </summary>
        private void RefreshRewalIntervalLimits()
        {
            if (EditModel.Prefs.RenewalIntervalMode == RenewalIntervalModes.DaysAfterLastRenewal)
            {
                RenewalIntervalDays.Minimum = 1;
                RenewalIntervalDays.Maximum = 60;
            }
            else if (EditModel.Prefs.RenewalIntervalMode == RenewalIntervalModes.DaysBeforeExpiry)
            {
                RenewalIntervalDays.Minimum = 14;
                RenewalIntervalDays.Maximum = 180;
            }
            else
            {
                // PercentageLifetime, which is also the mode an instance falls back to when none is set
                RenewalIntervalDays.Minimum = RenewalIntervalModes.MinPercentageLifetime;
                RenewalIntervalDays.Maximum = RenewalIntervalModes.MaxPercentageLifetime;
            }

            if (EditModel.Prefs.RenewalIntervalDays < RenewalIntervalDays.Minimum)
            {
                EditModel.Prefs.RenewalIntervalDays = (int)RenewalIntervalDays.Minimum;
            }
            else if (EditModel.Prefs.RenewalIntervalDays > RenewalIntervalDays.Maximum)
            {
                EditModel.Prefs.RenewalIntervalDays = (int)RenewalIntervalDays.Maximum;
            }
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e) => LoadCurrentSettings();

        private void ThemeSelector_Selected(object sender, RoutedEventArgs e)
        {
            var theme = (sender as ComboBox).SelectedValue?.ToString();

            if (theme != null)
            {
                ((ICertifyApp)EditModel.MainViewModel.GetApplication()).ToggleTheme(theme);

                if (EditModel.MainViewModel.UISettings == null)
                {
                    EditModel.MainViewModel.UISettings = new UI.Settings.UISettings();
                }

                EditModel.MainViewModel.UISettings.UITheme = theme;
                UI.Settings.UISettings.Save(EditModel.MainViewModel.UISettings);
            }
        }

        private void ImportExport_Click(object sender, RoutedEventArgs e)
        {
            //present dialog
            var d = new Windows.ImportExport
            {
                Owner = Window.GetWindow(this)
            };
            d.ShowDialog();
        }

        private void CultureSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CultureSelector.SelectedValue != null)
            {
                try
                {
                    var cultureID = CultureSelector.SelectedValue?.ToString();
                    if (!string.IsNullOrEmpty(cultureID))
                    {
                        ((ICertifyApp)Application.Current).ChangeCulture(cultureID, true);
                        EditModel.MainViewModel.UISettings.PreferredUICulture = cultureID;
                    }
                }
                catch
                {
                    // some locales may have trouble selecting the new culture
                    MessageBox.Show("Language selection could not be completed.");
                }
            }
        }

        private async void RedeployCertificates_Click(object sender, RoutedEventArgs e)
        {

            var msg = "This action will automatically re-apply all managed certificates as per the Deployment option of each item. Additional Deployment Tasks will not be performed. Redeployment can take up to 1hr and progress will be shown on the Progress tab.";
            if (IncludeDeploymentTasks.IsChecked == true)
            {
                msg = "This action will automatically re-apply all managed certificates as per the Deployment option of each item. Additional Deployment Tasks will also be performed where applicable. Redeployment can take up to 1hr and progress will be shown on the Progress tab.";
            }

            if (MessageBox.Show(msg, "Perform Certificate Redeployment?", MessageBoxButton.YesNoCancel) == MessageBoxResult.Yes)
            {
                await ViewModel.AppViewModel.Current.RedeployManagedCertificates(isPreviewOnly: false, IncludeDeploymentTasks.IsChecked == true);
            }
        }

        private void EnableExternalPlugins_Click(object sender, RoutedEventArgs e)
        {
            if (EditModel.SettingsInitialised && EnableExternalPlugins.IsChecked == true)
            {
                MessageBox.Show("Enabling custom plugins is a significant security risk. Do not use plugins from unknown third parties.");
            }
        }

        private void EditDataStores(object sender, RoutedEventArgs e)
        {
            //present dialog
            var d = new Windows.DataStoreConnections
            {
                Owner = Window.GetWindow(this)
            };
            d.ShowDialog();
        }

        private void ApplyServiceConfig_Click(object sender, RoutedEventArgs e)
        {

            ServiceConfigManager.StoreUpdatedAppServiceConfig(EditModel.ServiceConfig);
            MessageBox.Show("Service configuration saved. Restart the background service for changes to take effect.", "Service Config Updated", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
