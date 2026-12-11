using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using Certify.Models;
using Certify.Shared.Core.Utils.PKI;

namespace Certify.UI.Windows
{
    /// <summary>
    /// Create or edit details for an ACME Account
    /// </summary>
    public partial class EditAccountDialog
    {
        private readonly bool _isEditMode;
        private AccountDetails _existingAccount;

        public ContactRegistration Item { get; set; }

        public Certify.UI.ViewModel.AppViewModel MainViewModel => ViewModel.AppViewModel.Current;

        public IEnumerable<CertificateAuthority> CertificateAuthorities => MainViewModel.CertificateAuthorities;

        public IEnumerable<KeyValuePair<string, string>> AccountKeyTypes { get; } = StandardKeyTypes.AccountKeyTypes
            .Select(k => new KeyValuePair<string, string>(
                k,
                k == StandardKeyTypes.DefaultAccountKeyType
                    ? $"{StandardKeyTypes.GetDisplayName(k)} (default)"
                    : StandardKeyTypes.GetDisplayName(k)))
            .ToList();

        public string RolloverKeyType { get; set; } = StandardKeyTypes.DefaultAccountKeyType;

        public EditAccountDialog(ContactRegistration editItem = null, AccountDetails existingAccount = null)
        {
            InitializeComponent();

            Item = editItem ?? new ContactRegistration();
            _existingAccount = existingAccount;
            _isEditMode = !string.IsNullOrWhiteSpace(Item.StorageKey);

            if (string.IsNullOrWhiteSpace(Item.AccountKeyType))
            {
                Item.AccountKeyType = StandardKeyTypes.DefaultAccountKeyType;
            }

            RolloverKeyType = StandardKeyTypes.AccountKeyTypes.Contains(Item.AccountKeyType)
                ? Item.AccountKeyType
                : StandardKeyTypes.DefaultAccountKeyType;

            DataContext = this;

            Width *= MainViewModel.UIScaleFactor;
            Height *= MainViewModel.UIScaleFactor;

            if (_isEditMode)
            {
                Item.AgreedToTermsAndConditions = true;
                CreateAccountTabs.Visibility = Visibility.Collapsed;
                EditAccountTabs.Visibility = Visibility.Visible;
                Save.Content = Certify.Locales.SR.Save;
                UpdateAccountSummaryDisplay();
            }
            else
            {
                CreateAccountTabs.Visibility = Visibility.Visible;
                EditAccountTabs.Visibility = Visibility.Collapsed;
                Save.Content = Certify.Locales.SR.Register_Contact;
            }
        }

        private void UpdateAccountSummaryDisplay()
        {
            var ca = MainViewModel.CertificateAuthorities.FirstOrDefault(c => c.Id == Item?.CertificateAuthorityId);
            var caTitle = ca?.Title ?? Item?.CertificateAuthorityId ?? "[Unknown CA]";
            SummaryCaTitle.Text = Item.IsStaging ? $"{caTitle} [Staging]" : caTitle;

            var accountUri = _existingAccount?.AccountURI ?? Item.ImportedAccountURI ?? string.Empty;
            SummaryAccountUri.Text = accountUri;
            SummaryAccountUri.Visibility = string.IsNullOrWhiteSpace(accountUri) ? Visibility.Collapsed : Visibility.Visible;

            var currentKeyType = _existingAccount?.AccountKeyType ?? Item.AccountKeyType;
            var keyTypeDisplay = string.IsNullOrWhiteSpace(currentKeyType) ? string.Empty : StandardKeyTypes.GetDisplayName(currentKeyType);
            SummaryKeyType.Text = string.IsNullOrWhiteSpace(keyTypeDisplay) ? string.Empty : $"Key Type: {keyTypeDisplay}";
            SummaryKeyType.Visibility = string.IsNullOrWhiteSpace(keyTypeDisplay) ? Visibility.Collapsed : Visibility.Visible;

            CurrentKeyTypeText.Text = string.IsNullOrWhiteSpace(keyTypeDisplay) ? "Current Key Type: Unknown" : $"Current Key Type: {keyTypeDisplay}";
            var fingerprint = _existingAccount?.AccountFingerprint ?? string.Empty;
            CurrentKeyFingerprintText.Text = fingerprint;
            CurrentKeyFingerprintText.Visibility = string.IsNullOrWhiteSpace(fingerprint) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void RolloverMode_Changed(object sender, RoutedEventArgs e)
        {
            if (RolloverKeyTypePanel == null || RolloverCustomPemPanel == null)
            {
                return;
            }

            var useCustom = RolloverCustomPemRadio?.IsChecked == true;
            RolloverKeyTypePanel.Visibility = useCustom ? Visibility.Collapsed : Visibility.Visible;
            RolloverCustomPemPanel.Visibility = useCustom ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Mouse.OverrideCursor = Cursors.Arrow;
            Close();
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            //add/update contact

            var ca = MainViewModel.CertificateAuthorities.FirstOrDefault(c => c.Id == Item?.CertificateAuthorityId);

            if (ca == null)
            {
                MessageBox.Show("Certificate authority not selected - cannot proceed. Ensure the app has loaded correctly and the Certify background service is running.");
                return;
            }

            // if ca requires email address, check that first
            if (ca.RequiresEmailAddress)
            {
                var isValidEmail = true;
                if (string.IsNullOrEmpty(Item.EmailAddress))
                {
                    isValidEmail = false;
                }
                else
                {
                    if (!Regex.IsMatch(Item.EmailAddress,
                                @"^(?("")("".+?(?<!\\)""@)|(([0-9a-z]((\.(?!\.))|[-!#\$%&'\*\+/=\?\^`\{\}\|~\w])*)(?<=[0-9a-z])@))" +
                                @"(?(\[)(\[(\d{1,3}\.){3}\d{1,3}\])|(([0-9a-z][-\w]*[0-9a-z]*\.)+[a-z0-9][\-a-z0-9]{0,22}[a-z0-9]))$",
                                RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250)))
                    {
                        isValidEmail = false;
                    }
                }

                if (!isValidEmail)
                {
                    MessageBox.Show(Certify.Locales.SR.New_Contact_EmailError);

                    return;
                }
            }

            if (!_isEditMode)
            {
                // use password fields (account key and eab key) if set
                if (!string.IsNullOrWhiteSpace(EabKey.Password))
                {
                    Item.EabKey = EabKey.Password;
                }

                if (!string.IsNullOrWhiteSpace(AccountKey.Password))
                {
                    Item.ImportedAccountKey = AccountKey.Password;
                }

                // if EAB is required and not importing an existing account, show CA specific instructions or general prompt for EAB
                if (ca.RequiresExternalAccountBinding && (string.IsNullOrEmpty(Item.ImportedAccountKey) || string.IsNullOrEmpty(Item.ImportedAccountURI)))
                {
                    if (string.IsNullOrEmpty(Item.EabKeyId) || string.IsNullOrEmpty(Item.EabKey))
                    {
                        MessageBox.Show(string.IsNullOrEmpty(ca.EabInstructions) ? "An external account binding Key Id and (HMAC) Key are required and will be provided by your Certificate Authority. You can enter these on the Advanced tab." : ca.EabInstructions);
                        return;
                    }
                }

                if (Item.IsStaging && string.IsNullOrEmpty(ca.StagingAPIEndpoint))
                {
                    MessageBox.Show("This certificate authority does not have a staging (test) API so can't be used for Staging certificate requests.");
                    return;
                }
            }

            if (Item.AgreedToTermsAndConditions)
            {
                Save.IsEnabled = false;
                Cancel.IsEnabled = false;
                Mouse.OverrideCursor = Cursors.Wait;

                try
                {
                    Models.Config.ActionResult result;
                    if (!_isEditMode)
                    {
                        result = await MainViewModel.AddContactRegistration(Item);
                    }
                    else
                    {
                        result = await MainViewModel.UpdateContactRegistration(Item);
                    }

                    Mouse.OverrideCursor = Cursors.Arrow;

                    if (result.IsSuccess)
                    {
                        await MainViewModel.RefreshAccountsList();

                        Close();
                    }
                    else
                    {
                        MessageBox.Show(result.Message);
                    }
                }
                finally
                {
                    Mouse.OverrideCursor = Cursors.Arrow;
                    Save.IsEnabled = true;
                    Cancel.IsEnabled = true;
                }
            }
            else
            {
                MessageBox.Show(Certify.Locales.SR.Account_Edit_AgreeConditions);
            }
        }

        private void CertificateAuthorityList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {

        }

        private async void AccountKeyChange_Click(object sender, RoutedEventArgs e)
        {
            var useCustom = RolloverCustomPemRadio?.IsChecked == true;
            var customKeyPem = useCustom ? RolloverNewKeyPem.Text?.Trim() : null;

            if (useCustom && string.IsNullOrWhiteSpace(customKeyPem))
            {
                MessageBox.Show("Please enter a PEM-encoded RSA, ECDSA, or ML-DSA private key.");
                return;
            }

            var newKeyType = useCustom ? null : RolloverKeyType;
            var confirmMessage = useCustom
                ? "Replace this account's key at the certificate authority with the provided PEM private key?"
                : $"Rotate this account's key at the certificate authority to a new {StandardKeyTypes.GetDisplayName(RolloverKeyType)} key?";

            if (MessageBox.Show(confirmMessage, "Update Account Key?", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            AccountKeyChange.IsEnabled = false;
            Save.IsEnabled = false;
            Cancel.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;

            try
            {
                var result = await MainViewModel.ChangeAccountKey(Item.StorageKey, customKeyPem, newKeyType);

                if (result.IsSuccess)
                {
                    RolloverNewKeyPem.Text = string.Empty;
                    Cancel.Content = "Close";

                    var refreshed = MainViewModel.AccountDetails.FirstOrDefault(a => (a.StorageKey ?? a.ID) == Item.StorageKey);
                    if (refreshed != null)
                    {
                        _existingAccount = refreshed;
                        Item.AccountKeyType = refreshed.AccountKeyType;
                        UpdateAccountSummaryDisplay();
                    }

                    MainViewModel.ShowNotification("Account key changed");
                }
                else
                {
                    MainViewModel.ShowNotification(result.Message, Shared.NotificationType.Error);
                }
            }
            finally
            {
                Mouse.OverrideCursor = Cursors.Arrow;
                AccountKeyChange.IsEnabled = true;
                Save.IsEnabled = true;
                Cancel.IsEnabled = true;
            }
        }

        private void AccountKeyGenerate_Click(object sender, RoutedEventArgs e)
        {
            var pem = CSRUtils.GeneratePrivateKeyPem(Item.AccountKeyType);

            Item.ImportedAccountKey = pem;

            AccountKey.Password = pem;
        }
    }
}
