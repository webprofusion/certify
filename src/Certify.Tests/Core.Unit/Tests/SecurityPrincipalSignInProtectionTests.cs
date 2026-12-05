using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Certify.Core.Management.Access;
using Certify.Management;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// A configuration store whose reads of one item type can be made to fail, as a store does when its database
    /// cannot be reached or queried.
    /// </summary>
    public class ReadFailingStore : IConfigurationStore
    {
        private readonly IConfigurationStore _inner;

        public ReadFailingStore(IConfigurationStore inner)
        {
            _inner = inner;
        }

        /// <summary>
        /// Reads of this item type throw while it is set
        /// </summary>
        public string? FailReadsOfItemType { get; set; }

        private void ThrowIfFailing(string itemType)
        {
            if (FailReadsOfItemType != null && string.Equals(FailReadsOfItemType, itemType, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Simulated failure reading {itemType}");
            }
        }

        public Task<T> Get<T>(string itemType, string id)
        {
            ThrowIfFailing(itemType);
            return _inner.Get<T>(itemType, id);
        }

        public Task<List<T>> GetItems<T>(string itemType)
        {
            ThrowIfFailing(itemType);
            return _inner.GetItems<T>(itemType);
        }

        public Task Add<T>(string itemType, T item) => _inner.Add(itemType, item);
        public Task Update<T>(string itemType, T item) => _inner.Update(itemType, item);
        public Task<bool> Delete<T>(string itemType, string id) => _inner.Delete<T>(itemType, id);
        public Task<bool> IsInitialised() => _inner.IsInitialised();
        public Task<List<SerializedConfigurationItem>> GetAllSerializedItems() => _inner.GetAllSerializedItems();
        public Task UpsertSerializedItem(SerializedConfigurationItem item) => _inner.UpsertSerializedItem(item);
    }

    /// <summary>
    /// Cover disabling a security principal and the handling of the default password, which between them decide who
    /// can sign in to a hub and act on it.
    /// </summary>
    [TestClass]
    public class SecurityPrincipalSignInProtectionTests
    {
        private const string AdminId = "signintests_admin";
        private const string UserId = "signintests_user";
        private const string UserPassword = "a-long-enough-password";
        private const string System = StandardSecurityPrincipals.System;

        private AccessControl _access = default!;
        private ReadFailingStore _store = default!;

        [TestInitialize]
        public async Task TestInitialize()
        {
            var log = new Loggy(LoggerFactory.Create(builder => builder.AddDebug()).CreateLogger<SecurityPrincipalSignInProtectionTests>());

            _store = new ReadFailingStore(new MemoryObjectStore());
            _access = new AccessControl(log, _store);

            await AccessControlConfig.UpdateStandardAccessConfig(_access);

            await AddUser(AdminId, UserPassword, StandardRoles.Administrator);
            await AddUser(UserId, UserPassword, StandardRoles.CertificateManager);
        }

        private async Task<AssignedRole> AddUser(string id, string password, Role role)
        {
            var added = await _access.AddSecurityPrincipal(System, new SecurityPrincipal { Id = id, Username = id, Password = password, PrincipalType = SecurityPrincipalType.User }, bypassIntegrityCheck: true);
            Assert.IsTrue(added.IsSuccess, "test setup should succeed");

            var assignment = new AssignedRole { Id = Guid.NewGuid().ToString(), RoleId = role.Id, SecurityPrincipalId = id };
            Assert.IsTrue(await _access.AddAssignedRole(System, assignment, bypassIntegrityCheck: true), "test setup should succeed");

            return assignment;
        }

        private async Task<Certify.Models.Config.ActionResult> SetDisabled(string contextUserId, string id, bool isDisabled)
        {
            var principal = await _access.GetSecurityPrincipal(System, id);
            principal.IsDisabled = isDisabled;

            return await _access.UpdateSecurityPrincipal(contextUserId, principal);
        }

        private Task<SecurityPrincipalCheckResponse> CheckPassword(string id, string password)
            => _access.CheckSecurityPrincipalPassword(System, new SecurityPrincipalPasswordCheck(id, password));

        private static AccessCheck ManageCertificatesCheck(string id)
            => new AccessCheck(id, ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemAdd);

        #region disabled principals

        [TestMethod]
        public async Task DisabledUserCannotSignIn()
        {
            Assert.IsTrue((await CheckPassword(UserId, UserPassword)).IsSuccess, "precondition: the user can sign in");

            Assert.IsTrue((await SetDisabled(AdminId, UserId, true)).IsSuccess);

            var check = await CheckPassword(UserId, UserPassword);

            Assert.IsFalse(check.IsSuccess, "a disabled user must not pass the password check with the correct password");
            Assert.IsNull(check.SecurityPrincipal);
        }

        [TestMethod]
        public async Task DisabledPrincipalIsRefusedItsActionsUntilEnabled()
        {
            Assert.IsTrue(await _access.IsSecurityPrincipalAuthorised(ManageCertificatesCheck(UserId)), "precondition: the role grants the action");

            Assert.IsTrue((await SetDisabled(AdminId, UserId, true)).IsSuccess);

            Assert.IsFalse(await _access.IsSecurityPrincipalAuthorised(ManageCertificatesCheck(UserId)), "a disabled principal must be refused, including one still holding a sign in");
            Assert.IsFalse((await _access.EvaluateAccessScope(ManageCertificatesCheck(UserId))).HasAccess);
            Assert.IsNull(await _access.GetAssignedRoles(UserId, UserId), "a disabled principal must not be able to read its own roles");

            Assert.IsTrue((await SetDisabled(AdminId, UserId, false)).IsSuccess);

            Assert.IsTrue(await _access.IsSecurityPrincipalAuthorised(ManageCertificatesCheck(UserId)), "the roles it kept should apply again once enabled");
            Assert.IsTrue((await CheckPassword(UserId, UserPassword)).IsSuccess);
        }

        [TestMethod]
        public async Task DisabledAdministratorCannotAdminister()
        {
            const string secondAdminId = "signintests_admin2";
            await AddUser(secondAdminId, UserPassword, StandardRoles.Administrator);

            Assert.IsTrue((await SetDisabled(AdminId, secondAdminId, true)).IsSuccess);

            Assert.IsFalse(await _access.IsPrincipalInRole(secondAdminId, StandardRoles.Administrator.Id));
            Assert.IsFalse((await SetDisabled(secondAdminId, UserId, true)).IsSuccess, "a disabled administrator must not be able to change another principal");
            Assert.IsFalse((await SetDisabled(secondAdminId, secondAdminId, false)).IsSuccess, "a disabled administrator must not be able to enable themselves");
        }

        [TestMethod]
        public async Task DisabledPrincipalAccessTokenDoesNotResolve()
        {
            var assignment = (await _access.GetAssignedRoles(System, UserId)).Single();

            var token = new AccessToken
            {
                Id = Guid.NewGuid().ToString(),
                ClientId = UserId,
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple,
                DateCreated = DateTimeOffset.UtcNow
            };

            Assert.IsTrue(await _access.AddAssignedAccessToken(System, new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                SecurityPrincipalId = UserId,
                Title = "test token",
                AccessTokens = [token],
                ScopedAssignedRoles = [assignment.Id]
            }, bypassIntegrityCheck: true));

            Assert.IsTrue((await _access.ResolveAccessToken(token)).IsSuccess, "precondition: the token resolves");

            Assert.IsTrue((await SetDisabled(AdminId, UserId, true)).IsSuccess);

            Assert.IsFalse((await _access.ResolveAccessToken(token)).IsSuccess, "an access token must not authenticate as a disabled principal");
            Assert.IsFalse((await _access.IsAccessTokenAuthorised(token, ManageCertificatesCheck(UserId))).IsSuccess);

            Assert.IsTrue((await SetDisabled(AdminId, UserId, false)).IsSuccess);

            Assert.IsTrue((await _access.ResolveAccessToken(token)).IsSuccess, "the token it kept should work again once enabled");
        }

        [TestMethod]
        public async Task AdministratorCannotDisableThemselves()
        {
            var result = await SetDisabled(AdminId, AdminId, true);

            Assert.IsFalse(result.IsSuccess, "disabling your own account could leave a hub with no administrator");
            Assert.IsFalse((await _access.GetSecurityPrincipal(System, AdminId)).IsDisabled);
        }

        [TestMethod]
        public async Task OnlyAnAdministratorCanDisable()
        {
            var result = await SetDisabled(UserId, AdminId, true);

            Assert.IsFalse(result.IsSuccess);
            Assert.IsFalse((await _access.GetSecurityPrincipal(System, AdminId)).IsDisabled);
        }

        [TestMethod]
        public async Task BuiltInManagedInstancePrincipalCannotBeDisabled()
        {
            Assert.IsTrue((await _access.AddSecurityPrincipal(System, new SecurityPrincipal
            {
                Id = AccessControlConfig.ManagedInstanceSecurityPrincipalId,
                Title = "Managed Instances Service Principal",
                PrincipalType = SecurityPrincipalType.Application,
                IsBuiltIn = true
            }, bypassIntegrityCheck: true)).IsSuccess);

            var result = await SetDisabled(AdminId, AccessControlConfig.ManagedInstanceSecurityPrincipalId, true);

            Assert.IsFalse(result.IsSuccess, "the hub joins its own instance as this principal");
        }

        [TestMethod]
        public async Task EditingADisabledPrincipalKeepsItDisabled()
        {
            Assert.IsTrue((await SetDisabled(AdminId, UserId, true)).IsSuccess);

            var principal = await _access.GetSecurityPrincipal(System, UserId);
            principal.Description = "updated";

            Assert.IsTrue((await _access.UpdateSecurityPrincipal(AdminId, principal)).IsSuccess);

            var stored = await _access.GetSecurityPrincipal(System, UserId);
            Assert.IsTrue(stored.IsDisabled);
            Assert.AreEqual("updated", stored.Description);
        }

        #endregion

        #region default password

        [TestMethod]
        public async Task SignInWithTheDefaultPasswordRequiresAChange()
        {
            const string defaultPasswordUserId = "signintests_default";
            await AddUser(defaultPasswordUserId, AccessControlConfig.DefaultAdminPassword, StandardRoles.Administrator);

            var check = await CheckPassword(defaultPasswordUserId, AccessControlConfig.DefaultAdminPassword);

            Assert.IsTrue(check.IsSuccess, "the password is correct");
            Assert.IsTrue(check.IsPasswordChangeRequired, "the default password has to be changed before it can be used to sign in");
        }

        [TestMethod]
        public async Task SignInWithAnotherPasswordRequiresNoChange()
        {
            var check = await CheckPassword(UserId, UserPassword);

            Assert.IsTrue(check.IsSuccess);
            Assert.IsFalse(check.IsPasswordChangeRequired);
        }

        [TestMethod]
        public async Task DefaultPasswordCannotBeSetAsANewPassword()
        {
            var selfUpdate = await _access.UpdateSecurityPrincipalPassword(UserId, new SecurityPrincipalPasswordUpdate(UserId, UserPassword, AccessControlConfig.DefaultAdminPassword));

            Assert.IsFalse(selfUpdate, "a required change must not be satisfied by setting the default password again");
            Assert.IsTrue((await CheckPassword(UserId, UserPassword)).IsSuccess, "the existing password should still be in effect");
        }

        [TestMethod]
        public async Task ChangingTheDefaultPasswordClearsTheRequirement()
        {
            const string defaultPasswordUserId = "signintests_default";
            const string newPassword = "a-replacement-password";

            await AddUser(defaultPasswordUserId, AccessControlConfig.DefaultAdminPassword, StandardRoles.Administrator);

            Assert.IsTrue(await _access.UpdateSecurityPrincipalPassword(defaultPasswordUserId, new SecurityPrincipalPasswordUpdate(defaultPasswordUserId, AccessControlConfig.DefaultAdminPassword, newPassword)));

            Assert.IsFalse((await CheckPassword(defaultPasswordUserId, AccessControlConfig.DefaultAdminPassword)).IsSuccess, "the default password should no longer work");

            var check = await CheckPassword(defaultPasswordUserId, newPassword);
            Assert.IsTrue(check.IsSuccess);
            Assert.IsFalse(check.IsPasswordChangeRequired);
        }

        #endregion

        #region failed store reads

        [TestMethod]
        public async Task AddingAPrincipalDoesNotReplaceOneWhichCouldNotBeRead()
        {
            _store.FailReadsOfItemType = nameof(SecurityPrincipal);

            // adding is an upsert in the store, so an existence check which swallowed the failure would replace the
            // stored principal, and its password, with the one being added
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _access.AddSecurityPrincipal(System, new SecurityPrincipal
            {
                Id = AdminId,
                Username = "replacement",
                Password = "a-replacement-password",
                PrincipalType = SecurityPrincipalType.User
            }, bypassIntegrityCheck: true));

            _store.FailReadsOfItemType = null;

            Assert.IsTrue((await CheckPassword(AdminId, UserPassword)).IsSuccess, "the stored principal should be unchanged");
        }

        #endregion
    }
}
