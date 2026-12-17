using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Certify.Client;
using Certify.Models;
using Certify.Models.Config;
using Certify.Models.Shared.Validation;
using Certify.UI.ViewModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Certify.Tests.UI.Integration
{
    [TestClass]
    public class ViewModelTest
    {

        [TestMethod]
        public void TestManagedCertViewModelValidationWithDomains()
        {
            var model = new ManagedCertificateViewModel();

            // ensure item with selected primary domain is valid
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                    new DomainOption{ Domain="test1.test.com", IsSelected=true, IsPrimaryDomain=true, IsManualEntry=true, Type= CertIdentifierType.Dns}
                }
            };

            var result = model.Validate(applyAutoConfiguration: true);

            Assert.IsTrue(result.IsValid, result.Message);

            // ensure item with selected domain not set to primary is valid after auto config
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                    new DomainOption{ Domain="test1.test.com", IsSelected=true, IsPrimaryDomain=false, IsManualEntry=true, Type= CertIdentifierType.Dns}
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsTrue(result.IsValid, result.Message);

            // ensure item with no name is invalid
            model.SelectedItem = new ManagedCertificate() { Name = "" };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.REQUIRED_NAME.ToString(), result.ErrorCode);

            // ensure item with no identifiers is invalid
            model.SelectedItem = new ManagedCertificate();

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.IDENTIFIER_REQUIRED.ToString(), result.ErrorCode);

            // ensure item with no selected identifiers (but present) is invalid
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                        new DomainOption{ Domain="www.test.com", IsPrimaryDomain=false, IsSelected=false, IsManualEntry=true, Type=CertIdentifierType.Dns }
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.IDENTIFIER_REQUIRED.ToString(), result.ErrorCode);

            // ensure item with local host name is invalid
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                        new DomainOption{ Domain="srv01", IsPrimaryDomain=true, IsSelected=true }
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.INVALID_IDENTIFIER_DNS.ToString(), result.ErrorCode);

            // ensure item with wildcard cannot use http validation
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                        new DomainOption{ Domain="*.test.com", IsPrimaryDomain=true, IsSelected=true }
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.CHALLENGE_TYPE_INVALID.ToString(), result.ErrorCode);

            // ensure item with multiple auth config can only have one blank domain match rule
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                        new DomainOption{ Domain="test.com", IsPrimaryDomain=true, IsSelected=true }
                },
                RequestConfig = new CertRequestConfig
                {
                    Challenges = new System.Collections.ObjectModel.ObservableCollection<CertRequestChallengeConfig> {
                        new CertRequestChallengeConfig{ DomainMatch=""},
                        new CertRequestChallengeConfig{ DomainMatch=""}
                 }
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.CHALLENGE_TYPE_INVALID.ToString(), result.ErrorCode);

            // ensure item with dns challenge type must have challenge provider set
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                        new DomainOption{ Domain="test.com", IsPrimaryDomain=true, IsSelected=true }
                },
                RequestConfig = new CertRequestConfig
                {
                    Challenges = new System.Collections.ObjectModel.ObservableCollection<CertRequestChallengeConfig> {
                        new CertRequestChallengeConfig{ DomainMatch="", ChallengeType=SupportedChallengeTypes.CHALLENGE_TYPE_DNS , ChallengeProvider=""}
                    }
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.CHALLENGE_TYPE_INVALID.ToString(), result.ErrorCode);

            // ensure item with challenge type required parameters has param set
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                        new DomainOption{ Domain="test.com", IsPrimaryDomain=true, IsSelected=true }
                },
                RequestConfig = new CertRequestConfig
                {
                    Challenges = new System.Collections.ObjectModel.ObservableCollection<CertRequestChallengeConfig> {
                        new CertRequestChallengeConfig{
                            DomainMatch="",
                            ChallengeType=SupportedChallengeTypes.CHALLENGE_TYPE_DNS ,
                            ChallengeProvider="An.Example.Provider",
                            Parameters = new System.Collections.ObjectModel.ObservableCollection<ProviderParameter>{
                                new ProviderParameter{ IsRequired=true, Name="param01", Value=""  },
                                new ProviderParameter{ IsRequired=false, Name="param02", Value="test"  }
                            }
                        }
                    }
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.REQUIRED_CHALLENGE_CONFIG_PARAM.ToString(), result.ErrorCode);

            // ensure item cannot select over 100 domains 
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption>
                {
                }
            };

            for (var i = 0; i < 200; i++)
            {
                model.SelectedItem.DomainOptions.Add(new DomainOption { Domain = i + ".test.com", IsSelected = true });
            }

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.SAN_LIMIT.ToString(), result.ErrorCode);

            model.SelectedItem = null;
            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);
            Assert.AreEqual(ValidationErrorCodes.ITEM_NOT_FOUND.ToString(), result.ErrorCode);

        }

        [TestMethod]
        public void TestManagedCertViewModelValidationWithIPs()
        {
            var model = new ManagedCertificateViewModel();

            // ensure item with selected primary ip is valid
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                    new DomainOption{ Domain="192.168.1.1", IsSelected=true, IsPrimaryDomain=true, IsManualEntry=true, Type=  CertIdentifierType.Ip}
                }
            };

            var result = model.Validate(applyAutoConfiguration: true);

            Assert.IsTrue(result.IsValid, result.Message);

            // ensure item with selected identifier not set to primary is valid after auto config
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                    new DomainOption{ Domain="192.168.1.1", IsSelected=true, IsPrimaryDomain=false, IsManualEntry=true, Type=  CertIdentifierType.Ip}
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsTrue(result.IsValid, result.Message);

            // ensure item can have mix of domains and ip
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                    new DomainOption{ Domain="192.168.1.1", IsSelected=true, IsPrimaryDomain=true, IsManualEntry=true, Type= CertIdentifierType.Ip},
                    new DomainOption{ Domain="www.test.com", IsSelected=true, IsPrimaryDomain=false, IsManualEntry=true, Type= CertIdentifierType.Dns}
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsTrue(result.IsValid, result.Message);

            // ensure item is rejected with invalid IP
            model.SelectedItem = new ManagedCertificate
            {
                DomainOptions = new System.Collections.ObjectModel.ObservableCollection<DomainOption> {
                    new DomainOption{ Domain="192.168.1.1", IsSelected=true, IsPrimaryDomain=true, IsManualEntry=true, Type= CertIdentifierType.Ip},
                    new DomainOption{ Domain="2typo001:db8:3333:4444:5555:6666:7777:8888", IsSelected=true, IsPrimaryDomain=false, IsManualEntry=true, Type= CertIdentifierType.Ip},
                    new DomainOption{ Domain="www.test.com", IsSelected=true, IsPrimaryDomain=false, IsManualEntry=true, Type= CertIdentifierType.Dns}
                }
            };

            result = model.Validate(applyAutoConfiguration: true);

            Assert.IsFalse(result.IsValid, result.Message);

        }

        [TestMethod]
        public void DeleteManagedCertificateBlockingUsesSourceIdOwnership()
        {
            var locallyOwnedSubscription = new ManagedCertificate
            {
                ItemType = ManagedCertificateType.SSL_ExternallyManaged,
                SourceId = null
            };

            var externallyManagedCertificate = new ManagedCertificate
            {
                ItemType = ManagedCertificateType.SSL_ExternallyManaged,
                SourceId = "certbot"
            };

            Assert.IsFalse(AppViewModel.IsDeleteBlockedForManagedCertificate(locallyOwnedSubscription));
            Assert.IsTrue(AppViewModel.IsDeleteBlockedForManagedCertificate(externallyManagedCertificate));
        }

        [TestMethod]
        public void SubscriptionDefaultsToManagementHubForNewItem()
        {
            var defaultSubscription = new ExternalCertificateSubscription();
            Assert.AreEqual(ExternalCertificateSourceTypes.ManagementHub, defaultSubscription.SourceType);

            var model = new ManagedCertificateViewModel();

            model.SelectedItem = new ManagedCertificate
            {
                ItemType = ManagedCertificateType.SSL_ExternallyManaged,
                Id = null,
                ExternalSource = new ExternalCertificateSubscription
                {
                    SourceType = null,
                    RetrievalMode = null,
                    PollIntervalMinutes = 0
                }
            };

            model.EnsureExternalSourceConfiguration();

            Assert.IsNotNull(model.SelectedItem.ExternalSource);
            Assert.AreEqual(ExternalCertificateSourceTypes.ManagementHub, model.SelectedItem.ExternalSource.SourceType);
            Assert.AreEqual(ExternalCertificateRetrievalModes.Auto, model.SelectedItem.ExternalSource.RetrievalMode);
            Assert.AreEqual(30, model.SelectedItem.ExternalSource.PollIntervalMinutes);
        }

        [TestMethod]
        public void NonExternalManagedCertificateClearsSubscriptionSettings()
        {
            var item = new ManagedCertificate
            {
                ItemType = ManagedCertificateType.SSL_ACME,
                ExternalSource = new ExternalCertificateSubscription
                {
                    SourceType = ExternalCertificateSourceTypes.ManagementHub,
                    ExternalReference = "instance/cert"
                }
            };

            item.NormalizeExternalSourceSettings();

            Assert.IsNull(item.ExternalSource);
        }

        [TestMethod]
        public void DisablingSubscriptionModeDiscardsUnconfiguredExternalSource()
        {
            var model = new ManagedCertificateViewModel
            {
                SelectedItem = new ManagedCertificate
                {
                    ItemType = ManagedCertificateType.SSL_ExternalSubscription
                }
            };

            model.EnsureExternalSourceConfiguration();

            // an unconfigured subscription has nothing the user would miss, so switching it off does not prompt
            Assert.IsFalse(model.SelectedItem.ExternalSource.HasUserConfiguration);

            model.IsSubscriptionMode = false;

            Assert.AreEqual(ManagedCertificateType.SSL_ACME, model.SelectedItem.ItemType);
            Assert.IsNull(model.SelectedItem.ExternalSource, "Subscription configuration is discarded when subscription mode is disabled.");
        }

        [TestMethod]
        public void ExternallyManagedItemIsNotGivenSubscriptionConfiguration()
        {
            // an item discovered via a certificate manager provider carries no external source config, so it must not
            // be given one - that would make it present as a certificate subscription in the UI
            var model = new ManagedCertificateViewModel
            {
                SelectedItem = new ManagedCertificate
                {
                    ItemType = ManagedCertificateType.SSL_ExternallyManaged,
                    SourceId = "simple-acme"
                }
            };

            model.EnsureExternalSourceConfiguration();

            Assert.IsNull(model.SelectedItem.ExternalSource, "An externally managed item is not given subscription configuration.");
            Assert.IsFalse(model.SelectedItem.IsSubscription);
        }

        [TestMethod]
        public void EnablingSubscriptionModeNotifiesSubscriptionBindings()
        {
            // the subscription settings panel binds to IsSubscription, which is derived from the selected item rather
            // than set directly, so the toggle has to notify it or the options stay hidden until the tab is switched
            var model = new ManagedCertificateViewModel
            {
                SelectedItem = new ManagedCertificate
                {
                    ItemType = ManagedCertificateType.SSL_ACME
                }
            };

            var notifiedProperties = new List<string>();
            model.PropertyChanged += (s, e) => notifiedProperties.Add(e.PropertyName);

            model.IsSubscriptionMode = true;

            Assert.IsTrue(model.IsSubscription);
            CollectionAssert.Contains(notifiedProperties, nameof(model.IsSubscription), "Subscription settings visibility is notified when subscription mode is enabled.");
            CollectionAssert.Contains(notifiedProperties, nameof(model.IsExternalSourceItem));
            CollectionAssert.Contains(notifiedProperties, nameof(model.ShowStandardIdentifiersEditor));
        }

        [TestMethod]
        public async Task AccountTitlesShowTheCAAndDoNotChangeAccountOrder()
        {
            var client = new Mock<ICertifyClient>();
            client.Setup(c => c.GetAccounts(It.IsAny<AuthContext>())).ReturnsAsync(
            [
                new AccountDetails { ID = "1", CertificateAuthorityId = "ca-b", AccountURI = "https://b/1", Title = "Zebra" },
                new AccountDetails { ID = "2", CertificateAuthorityId = "ca-b", AccountURI = "https://b/2", Title = "Aardvark" },
                new AccountDetails { ID = "3", CertificateAuthorityId = "ca-a", AccountURI = "https://a/3", IsStagingAccount = true }
            ]);

            var model = new AppViewModel(client.Object) { IsServiceAvailable = true };
            model.CertificateAuthorities.Add(new CertificateAuthority { Id = "ca-a", Title = "CA A" });
            model.CertificateAuthorities.Add(new CertificateAuthority { Id = "ca-b", Title = "CA B" });

            await model.RefreshAccountsList();

            CollectionAssert.AreEqual(
                new[] { "CA A [Staging]", "CA B [Production] - Zebra", "CA B [Production] - Aardvark" },
                model.AccountDetails.Select(model.GetAccountDisplayTitle).ToArray());

            // a request uses the first account the service holds for the CA, whatever the accounts are called
            var requestAccounts = AccountDetails.GetRequestAccounts(model.AccountDetails, ["ca-a", "ca-b"]);
            CollectionAssert.AreEqual(new[] { "3", "1" }, requestAccounts.Select(a => a.ID).ToArray());
        }
    }
}
