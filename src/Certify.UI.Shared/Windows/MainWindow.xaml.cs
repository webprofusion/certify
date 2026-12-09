using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Certify.Locales;
using Certify.Management;
using Certify.Models;
using Certify.UI.Settings;
using Certify.UI.Shared;

namespace Certify.UI.Windows
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow
    {
        private TelemetryManager tc;

        protected static ViewModel.AppViewModel _appViewModel => ViewModel.AppViewModel.Current;
        protected static ViewModel.ManagedCertificateViewModel _itemViewModel => UI.ViewModel.ManagedCertificateViewModel.Current;

        private System.Timers.Timer _periodicCheckTimer;
        private System.Timers.Timer _hubStatusCheckTimer;

        public int NumManagedCertificates
        {
            get
            {
                if (_appViewModel != null && _appViewModel.ManagedCertificates != null)
                {
                    return _appViewModel.ManagedCertificates.Count;
                }
                else
                {
                    return 0;
                }
            }
        }

        public MainWindow()
        {
            InitializeComponent();
            DataContext = _appViewModel;

            Activate();
        }

        private async Task NewCertificate(ManagedCertificate original = null)
        {
            // save or discard site changes before creating a new site/certificate
            if (!await _itemViewModel.ConfirmDiscardUnsavedChanges())
            {
                return;
            }

            // evaluation mode is fully featured, we only advise the user of their license status
            if (_appViewModel.IsRegisteredVersion && _appViewModel.IsLicenseExpired)
            {
                MessageBox.Show(Certify.Locales.SR.MainWindow_KeyExpired);
            }

            PromptForAcmeAccountIfFirstManagedCertificate();

            //present new managed item (certificate request) UI
            //select tab Managed Items
            _appViewModel.MainUITabIndex = (int)PrimaryUITabs.ManagedCertificates;

            _appViewModel.SelectedItem = null; // deselect site list item

            if (original != null)
            {
                // start new from duplicate
                var duplicate = original.CopyAsTemplate(preserveAttributes: true);
                duplicate.Id = null;

                _appViewModel.SelectedItem = duplicate;
            }
            else
            {
                // start new
                _appViewModel.SelectedItem = new Certify.Models.ManagedCertificate();

                //default to auto deploy for new managed certs
                _appViewModel.SelectedItem.RequestConfig.DeploymentSiteOption = Models.DeploymentOption.Auto;
            }
        }

        private async void Button_NewCertificate(object sender, RoutedEventArgs e)
        {
            await NewCertificate();
        }

        private async void Button_RenewAll(object sender, RoutedEventArgs e)
        {
            var settings = new Models.RenewalSettings
            {
            };

            // if ctrl is pressed, force renewal
            if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
            {
                settings.Mode = Models.RenewalMode.All;
            }

            // save or discard site changes before creating a new site/certificate
            if (!await _itemViewModel.ConfirmDiscardUnsavedChanges())
            {
                return;
            }

            //present new renew all confirmation
            if (MessageBox.Show(SR.MainWindow_RenewAllConfirm, SR.Renew_All, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            {
                _appViewModel.MainUITabIndex = (int)PrimaryUITabs.CurrentProgress;

                // renewals is a long running process so we need to run renewals process in the
                // background and present UI to show progress.

                if (_appViewModel.RenewAllCommand.CanExecute(settings))
                {
                    _appViewModel.RenewAllCommand.Execute(settings);
                }
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            var uiSettings = _appViewModel.UISettings;

            if (uiSettings != null)
            {
                try
                {
                    // only apply saved left pos if it's not off-screen
                    var virtScreenWidth = System.Windows.SystemParameters.VirtualScreenWidth;
                    var virtScreenHeight = System.Windows.SystemParameters.VirtualScreenHeight;

                    if (uiSettings.Width > 128 && uiSettings.Width < virtScreenWidth)
                    {
                        Width = uiSettings.Width.Value;
                    }

                    if (uiSettings.Height > 128 && uiSettings.Height < virtScreenHeight)
                    {
                        Height = uiSettings.Height.Value;
                    }

                    if (uiSettings.Top >= 0 && uiSettings.Top < (virtScreenHeight - Height))
                    {
                        Top = (double)uiSettings.Top;
                    }

                    if (uiSettings.Left >= 0 && uiSettings.Left < (virtScreenWidth - Width))
                    {
                        Left = (double)uiSettings.Left;
                    }

                    // set theme based on pref
                    if (uiSettings.UITheme != null)
                    {
                        ((ICertifyApp)_appViewModel.GetApplication()).ToggleTheme(uiSettings.UITheme);
                    }
                    else
                    {
                        // default theme
                        ((ICertifyApp)_appViewModel.GetApplication()).ToggleTheme(_appViewModel.DefaultUITheme);
                    }

                    if (uiSettings.Scaling > 0.5 && uiSettings.Scaling < 2)
                    {
                        _appViewModel.UIScaleFactor = uiSettings.Scaling ?? 1;
                    }

                    _appViewModel.UISettings = uiSettings;
                }
                catch
                {
                    // failed to get window position etc
                }
            }
            else
            {
                _appViewModel.UISettings = new UISettings();

                // default theme
                ((ICertifyApp)_appViewModel.GetApplication()).ToggleTheme(_appViewModel.DefaultUITheme);
            }

            // note when the app was first run so we can avoid nagging brand new installs
            if (_appViewModel.UISettings.FirstRunUtc == null)
            {
                _appViewModel.UISettings.FirstRunUtc = DateTime.UtcNow;
                UISettings.Save(_appViewModel.UISettings);
            }

            await PerformAppStartupChecks();
        }

        private async Task PerformAppStartupChecks()
        {
            Mouse.OverrideCursor = Cursors.AppStarting;
            _appViewModel.IsLoading = true;

            // setup connection to background service

            var cts = new CancellationTokenSource();

            var sw = Stopwatch.StartNew();

            var connectedOk = await _appViewModel.InitServiceConnections(null, cts.Token);

            if (_appViewModel.IsServiceAvailable && !connectedOk)
            {
                // on some slower systems the service may connect but the status hub stream might fail (not yet started), try again
                await Task.Delay(2000);
                connectedOk = await _appViewModel.InitServiceConnections(null, cts.Token);

                if (!connectedOk)
                {
                    _appViewModel.Log.Error("Service connected, but status stream failed.");
                }
            }

            sw.Stop();

            _appViewModel.Log.Information("Service connection init process took {total}ms.", sw.ElapsedMilliseconds);

            string serviceAuthFaultMsg = null;

            if (_appViewModel.IsServiceAvailable)
            {
                try
                {
                    await _appViewModel.LoadSettingsAsync();
                }
                catch (Certify.Client.ServiceCommsException exp) when (exp.IsAuthFailure)
                {
                    // the service is running but did not accept our windows sign in, this is the first call which needs it
                    _appViewModel.Log.Error("Service refused the app's Windows sign in: {msg}", exp.Message);

                    _appViewModel.IsServiceAvailable = false;

                    serviceAuthFaultMsg = $"The service did not accept your Windows sign in ({(int)exp.StatusCode} {exp.StatusCode}). "
                        + "Only members of the local Administrators group can use the app, and the app signs in to the service using Windows authentication (NTLM) on the local connection. "
                        + "Check your account is a member of the local Administrators group and that NTLM is not restricted by group policy on this machine.";
                }
            }

            if (_appViewModel.IsServiceAvailable)
            {
                // service host diagnostics

                var svcDiag = await _appViewModel.PerformServiceDiagnostics();
                if (svcDiag.Any(d => d.IsSuccess == false))
                {
                    _appViewModel.SystemDiagnosticWarning = svcDiag.First(d => d.IsSuccess == false).Message;
                }
            }
            else
            {
                _appViewModel.Log.Information("Service not available after connection init. Check service has started and review logs.");
            }

            var diagnostics = await Management.Util.PerformAppDiagnostics(includeTempFileCheck: false, _appViewModel.Preferences.NtpServer);
            if (diagnostics.Any(d => d.IsSuccess == false))
            {
                _appViewModel.SystemDiagnosticWarning = diagnostics.First(d => d.IsSuccess == false).Message;
            }

            Mouse.OverrideCursor = Cursors.Arrow;

            // quit if service/service client cannot connect
            if (!_appViewModel.IsServiceAvailable)
            {
                _appViewModel.IsLoading = false;

                var config = _appViewModel.GetAppServiceConfig();

                if (!string.IsNullOrEmpty(serviceAuthFaultMsg))
                {
                    MessageBox.Show("Could not connect to Certify Management Agent service. " + serviceAuthFaultMsg);
                }
                else if (!string.IsNullOrEmpty(config.ServiceFaultMsg))
                {
                    MessageBox.Show("Could not connect to Certify Management Agent service. " + config.ServiceFaultMsg);
                }
                else
                {
                    MessageBox.Show("Could not connect to Certify Management Agent service, check service is started. If this problem persists please refer to https://docs.certifytheweb.com and if you cannot resolve the problem contact support@certifytheweb.com.");
                }

                if (_appViewModel.IsFeatureEnabled(FeatureFlags.SERVER_CONNECTIONS))
                {
                    // user can select a connection
                }
                else
                {
                    _appViewModel.GetApplication().Shutdown();
                }

                return;
            }

            if (_appViewModel.ServiceVersionWarning != null)
            {
                _appViewModel.SystemDiagnosticWarning = _appViewModel.ServiceVersionWarning;
                MessageBox.Show(Application.Current.MainWindow, _appViewModel.ServiceVersionWarning, ConfigResources.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // init telemetry if enabled
            InitTelemetry();

            var licensingManager = _appViewModel.LicensingManager;
            if (licensingManager != null)
            {
                try
                {
                    _appViewModel.IsRegisteredVersion = licensingManager.IsInstallRegistered(ViewModel.AppViewModel.ProductTypeId, EnvironmentUtil.EnsuredAppDataPath(), _appViewModel.Preferences?.InstanceId ?? string.Empty);

                    // license state is now confirmed, so the UI can report it
                    _appViewModel.IsLicenseStatusKnown = true;
                }
                catch (Exception exp)
                {
                    // license state could not be determined, leave it unknown rather than reporting the install as unlicensed
                    _appViewModel.Log?.Error("Failed to check license registration status: {err}", exp.Message);
                }
            }
            else
            {
                _appViewModel.Log?.Error("Licensing manager unavailable, license status could not be determined.");
            }

            // check if IIS is available, if so also populates IISVersion
            await _appViewModel.CheckServerAvailability(Models.StandardServerTypes.IIS);

            _appViewModel.IsLoading = false;

            //check for updates and report result to view model
            if (_appViewModel.IsServiceAvailable)
            {
                var updateCheck = await _appViewModel.CheckForUpdates();

                if (updateCheck != null && updateCheck.IsNewerVersion)
                {
                    _appViewModel.UpdateCheckResult = updateCheck;
                    _appViewModel.IsUpdateAvailable = true;

                    PerformUpdateConfirmation(updateCheck);
                }
            }

            // set title etc based on license status
            if (!_appViewModel.IsRegisteredVersion)
            {
                Title += SR.MainWindow_TitleTrialPostfix;

                if (_appViewModel.UISettings == null)
                {
                    _appViewModel.UISettings = new UISettings();
                }

                if (_appViewModel.UISettings?.CommunityMode == "personal")
                {
                    Title += " [Personal Use]";
                }
                else if (_appViewModel.NumManagedCerts > 0 && _appViewModel.UISettings?.CommunityMode != "personal")
                {
                    const int daysBetweenNag = 30;
                    const int daysBeforeFirstNag = 30;

                    var ui = _appViewModel.UISettings;
                    var lastNag = ui.LastEvaluationMsgUtc;

                    // don't mention evaluation mode until the app has been in use for a while
                    var firstRun = ui.FirstRunUtc ?? DateTime.UtcNow;
                    var isEstablishedInstall = (DateTime.UtcNow - firstRun.ToUniversalTime()).TotalDays >= daysBeforeFirstNag;

                    // only nag if we have never nagged before, or it's been long enough since we last did
                    var shouldShow = isEstablishedInstall && (!lastNag.HasValue || (DateTime.UtcNow - lastNag.Value.ToUniversalTime()).TotalDays >= daysBetweenNag);

                    if (shouldShow)
                    {
                        var evaluating = MessageBox.Show(this, "This app is running in Evaluation Mode. Are you still evaluating the app?", "Continue Evaluation?", MessageBoxButton.YesNo);

                        if (evaluating == MessageBoxResult.No)
                        {
                            MessageBox.Show(this, "Please apply a license key to continue using the app. \r\n\r\nVisit certifytheweb.com/register, then use About > Enter Key.. to activate.\r\nYou can also apply a Community Edition license key for personal use.");

                            ui.CommunityMode = "commercial";
                        }
                        else
                        {
                            ui.CommunityMode = "evaluating";
                        }

                        ui.LastEvaluationMsgUtc = DateTime.UtcNow;

                        UISettings.Save(ui);
                    }
                }
            }
            else
            {
                _appViewModel.IsLicenseExpired = await _appViewModel.CheckLicenseIsActive() == false;
            }

            Title = $"{Title} {Management.Util.GetAppVersion()}";

            _periodicCheckTimer = new System.Timers.Timer(60 * 60 * 1000); // every hour
            _periodicCheckTimer.Elapsed += _periodicCheckTimer_Elapsed;
            _periodicCheckTimer.Start();

            // the hub status indicator is always visible in the main UI so is refreshed often. This first check can run before
            // the service has connected to the hub (e.g. when the app and service start together), which the next check corrects.
            await _appViewModel.RefreshManagementHubStatus();

            // not auto reset, so a slow check can't overlap the next one and overwrite its newer result
            _hubStatusCheckTimer = new System.Timers.Timer(10 * 1000) { AutoReset = false }; // every 10 seconds
            _hubStatusCheckTimer.Elapsed += _hubStatusCheckTimer_Elapsed;
            _hubStatusCheckTimer.Start();
        }

        private async void _hubStatusCheckTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            try
            {
                await _appViewModel.RefreshManagementHubStatus();
            }
            finally
            {
                _hubStatusCheckTimer.Start();
            }
        }

        private async void _periodicCheckTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            // perform periodic update check

            try
            {
                var updateCheck = await _appViewModel.CheckForUpdates();

                if (updateCheck != null && updateCheck.IsNewerVersion)
                {
                    _appViewModel.UpdateCheckResult = updateCheck;
                    _appViewModel.IsUpdateAvailable = true;
                }
            }
            catch (Exception exp)
            {
                _appViewModel.Log?.Error("Periodic task failed: Update check {err}", exp.Message);
            }

            if (_appViewModel.IsRegisteredVersion)
            {
                try
                {
                    _appViewModel.IsLicenseExpired = !await _appViewModel.CheckLicenseIsActive();
                }
                catch (Exception exp)
                {
                    _appViewModel.Log?.Error("Periodic task failed: License status check {err}", exp.Message);
                }
            }
        }

        private void PromptForAcmeAccountIfFirstManagedCertificate()
        {
            if (!_appViewModel.HasRegisteredContacts && _appViewModel.NumManagedCerts == 0)
            {
                if (MessageBox.Show(SR.MainWindow_GetStartGuideWithNewCert, ConfigResources.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    var d = new Windows.EditAccountDialog
                    {
                        Owner = Window.GetWindow(this)
                    };

                    d.ShowDialog();
                }
            }
        }

        private void InitTelemetry()
        {
#if ENABLE_TELEMETRY
            if (_appViewModel.Preferences.EnableAppTelematics)
            {
                tc = new TelemetryManager(Certify.Locales.ConfigResources.AIInstrumentationKey);
                tc?.TrackEvent("Start");
            }
            else
            {
                tc?.Dispose();
                tc = null;
            }
#endif
        }

        private void ButtonUpdateAvailable_Click(object sender, RoutedEventArgs e)
        {
            if (_appViewModel.IsUpdateInProgress)
            {
                return;
            }

            if (_appViewModel.UpdateCheckResult != null)
            {
                PerformUpdateConfirmation(_appViewModel.UpdateCheckResult);
            }
        }

        private async void PerformUpdateConfirmation(Models.UpdateCheck updateCheck)
        {
            // offer to start download and notify when ready to apply

            var d = new Windows.UpdateAvailable(updateCheck)
            {
                Owner = Window.GetWindow(this)
            };

            if (d.ShowDialog() == true)
            {
                _appViewModel.IsUpdateInProgress = true;
                UpdateIcon.Spin = true;
                UpdateIcon.Icon = FontAwesome.WPF.FontAwesomeIcon.Superpowers;
                UpdateIcon.SpinDuration = 1;

                _appViewModel.UpdateCheckResult = await new Utils.UpdateCheckUtils().UpdateWithDownload();
                _appViewModel.IsUpdateInProgress = false;
                UpdateIcon.Spin = false;
            }
            else
            {
                // if update is mandatory (where there is a major bug etc) quit until user updates
                if (updateCheck.MustUpdate)
                {
                    // offer to take user to download page
                    var gotoDownload = MessageBox.Show(Application.Current.MainWindow, updateCheck.Message.Body + "\r\nVisit download page now?", ConfigResources.AppName, MessageBoxButton.YesNo);
                    if (gotoDownload == MessageBoxResult.Yes)
                    {
                        Utils.Helpers.LaunchBrowser(ConfigResources.AppWebsiteURL);
                    }
                    else
                    {
                        //quit
                        var quitNow = MessageBox.Show(Application.Current.MainWindow, SR.Update_MandatoryUpdateQuit, ConfigResources.AppName, MessageBoxButton.OKCancel);

                        if (quitNow == MessageBoxResult.OK)
                        {
                            _appViewModel.GetApplication().Shutdown();
                        }
                    }
                }
            }
        }

        private void Connect_Click(object sender, RoutedEventArgs e)
        {
            if (_appViewModel.IsFeatureEnabled(Models.FeatureFlags.SERVER_CONNECTIONS))
            {
                _appViewModel.ChooseConnection(this);
            }
        }

        private async void MetroWindow_Closing(object sender, CancelEventArgs e)
        {
            // allow canceling exit to save changes
            if (!await _itemViewModel.ConfirmDiscardUnsavedChanges())
            {
                e.Cancel = true;
            }

            if (_appViewModel.UISettings == null)
            {
                _appViewModel.UISettings = new UISettings();
            }

            _appViewModel.UISettings.Width = Width;
            _appViewModel.UISettings.Height = Height;
            _appViewModel.UISettings.Left = Left;
            _appViewModel.UISettings.Top = Top;
            _appViewModel.UISettings.Scaling = _appViewModel.UIScaleFactor;

            UISettings.Save(_appViewModel.UISettings);
        }

        private async void ManagedCertificates_OnDuplicate(ManagedCertificate original)
        {
            await Application.Current.Dispatcher.InvokeAsync(async delegate { await NewCertificate(original); });
        }

        private async void Button_AttemptReconnection(object sender, RoutedEventArgs e)
        {
            var result = await _appViewModel.AttemptDataStoreReconnection();

            if (result.IsSuccess)
            {
                _appViewModel.ShowNotification("Data store reconnected successfully.", NotificationType.Success);
            }
            else
            {
                _appViewModel.ShowNotification($"Failed to reconnect: {result.Message}", NotificationType.Error);
            }
        }
    }
}
