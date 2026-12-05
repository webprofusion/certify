using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Certify.Core.Management.Access;
using Certify.Models;
using Certify.Models.Hub;
using Certify.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;

namespace Certify.Tests.Core.Unit.Tests
{
    /// <summary>
    /// In-memory <see cref="IConfigurationStore"/> for tests.
    ///
    /// Add and Update are both upserts here because that is what every store provider does: SQLite, Postgres and
    /// SQL Server all route Add through Update to a single INSERT OR REPLACE. An insert-only Add would make the
    /// standard access config appear never to update an existing role, which is the opposite of production.
    /// </summary>
    public class MemoryObjectStore : IConfigurationStore
    {
        private ConcurrentDictionary<string, ConfigurationStoreItem> _store = new ConcurrentDictionary<string, ConfigurationStoreItem>();

        public Task Add<T>(string itemType, ConfigurationStoreItem item)
        {
            item.ItemType = itemType;

            // clone the item to avoid reference issue mutating the same object, as we are using an in-memory store
            var clonedItem = JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(item)) as ConfigurationStoreItem;
            _store[clonedItem.Id] = clonedItem;
            return Task.CompletedTask;
        }

        public Task<bool> Delete<T>(string itemType, string id)
        {
            return Task.FromResult((_store.TryRemove(id, out _)));
        }

        public Task<List<T>> GetItems<T>(string itemType)
        {
            var items = _store.Values
                    .Where((s => s.ItemType == itemType))
                    .Select(s => Clone<T>(s));

            return Task.FromResult((items.ToList()));
        }

        public Task<T> Get<T>(string itemType, string id)
        {
            _store.TryGetValue(id, out var value);
            return Task.FromResult(Clone<T>(value));
        }

        /// <summary>
        /// A read returns a copy, matching the store providers: a caller changing what it read does not change what is stored
        /// </summary>
        private static T Clone<T>(ConfigurationStoreItem item)
        {
            return item == null ? default : JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject((T)Convert.ChangeType(item, typeof(T))));
        }

        public Task Add<T>(string itemType, T item)
        {
            var o = item as ConfigurationStoreItem;
            o.ItemType = itemType;

            var clonedItem = JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(o)) as ConfigurationStoreItem;
            _store[clonedItem.Id] = clonedItem;
            return Task.CompletedTask;
        }

        public Task Update<T>(string itemType, T item)
        {
            var o = JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(item)) as ConfigurationStoreItem;

            // an update to an item which is not there is an insert, matching the store providers
            _store.TryGetValue(o.Id, out var existing);
            o.ItemType = existing?.ItemType ?? (string.IsNullOrEmpty(itemType) ? typeof(T).Name : itemType);

            _store[o.Id] = o;
            return Task.CompletedTask;
        }

        public Task<bool> IsInitialised()
        {
            return Task.FromResult(true);
        }

        public Task<List<SerializedConfigurationItem>> GetAllSerializedItems()
        {
            var items = _store.Values.Select(item => new SerializedConfigurationItem
            {
                Id = item.Id,
                ItemType = item.ItemType,
                Config = JsonConvert.SerializeObject(item)
            }).ToList();

            return Task.FromResult(items);
        }

        public Task UpsertSerializedItem(SerializedConfigurationItem item)
        {
            var configItem = JsonConvert.DeserializeObject<ConfigurationStoreItem>(item.Config);
            if (configItem != null)
            {
                configItem.ItemType = item.ItemType;
                _store.AddOrUpdate(configItem.Id, configItem, (_, __) => configItem);
            }

            return Task.CompletedTask;
        }
    }

    public class TestAssignedRoles
    {
        public static AssignedRole TestAdmin { get; } = new AssignedRole
        {
            // test administrator
            RoleId = StandardRoles.Administrator.Id,
            SecurityPrincipalId = TestSecurityPrincipals.TestAdmin.Id
        };
        public static AssignedRole Admin { get; } = new AssignedRole
        {
            // administrator
            RoleId = StandardRoles.Administrator.Id,
            SecurityPrincipalId = TestSecurityPrincipals.Admin.Id
        };
        public static AssignedRole DevopsUserDomainConsumer { get; } = new AssignedRole
        {
            // devops user in consumer role for a specific domain
            RoleId = StandardRoles.CertificateConsumer.Id,
            SecurityPrincipalId = TestSecurityPrincipals.DevopsAppDomainConsumer.Id,
            IncludedResources = new List<Resource>{
                new Resource{ ResourceType=ResourceTypes.Domain, Identifier="www.example.com" },
            }
        };
        public static AssignedRole DevopsUserWildcardDomainConsumer { get; } = new AssignedRole
        {
            // devops user in consumer role for a wildcard domain
            RoleId = StandardRoles.CertificateConsumer.Id,
            SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
            IncludedResources = new List<Resource>{
                new Resource{ ResourceType=ResourceTypes.Domain, Identifier="*.microsoft.com" },
            }
        };
    }

    public class TestSecurityPrincipals
    {
        public static SecurityPrincipal TestAdmin => new SecurityPrincipal
        {
            Id = "[test]",
            Username = "test administrator",
            Description = "Example test administrator used as context user during test",
            Email = "test_admin@test.com",
            Password = "ABCDEFGH",
            PrincipalType = SecurityPrincipalType.User
        };
        public static SecurityPrincipal Admin => new SecurityPrincipal
        {
            Id = "admin_01",
            Username = "admin",
            Description = "Administrator account",
            Email = "info@test.com",
            Password = "ABCDEFGH",
            PrincipalType = SecurityPrincipalType.User,
        };
        public static SecurityPrincipal DomainOwner => new SecurityPrincipal
        {
            Id = "domain_owner_01",
            Username = "demo_owner",
            Description = "Example domain owner",
            Email = "domains@test.com",
            Password = "ABCDEFGH",
            PrincipalType = SecurityPrincipalType.User,
        };
        public static SecurityPrincipal DevopsUser => new SecurityPrincipal
        {
            Id = "devops_user_01",
            Username = "devops_01",
            Description = "Example devops user",
            Email = "devops01@test.com",
            Password = "ABCDEFGH",
            PrincipalType = SecurityPrincipalType.User,
        };
        public static SecurityPrincipal DevopsAppDomainConsumer => new SecurityPrincipal
        {
            Id = "devops_app_01",
            Username = "devapp_01",
            Description = "Example devops app domain consumer",
            Email = "dev_app01@test.com",
            Password = "ABCDEFGH",
            PrincipalType = SecurityPrincipalType.User,
        };
    }

    [TestClass]
    public class AccessControlTests
    {
        private Loggy loggy;
        private AccessControl access;
        private const string contextUserId = "[test]";

        [TestInitialize]
        public async Task TestInitialize()
        {
            this.loggy = new Loggy(LoggerFactory.Create(builder => builder.AddDebug()).CreateLogger<AccessControlTests>());

            this.access = new AccessControl(loggy, new MemoryObjectStore());
        }

        [TestMethod]
        public async Task TestAddGetSecurityPrincipals()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Get stored security principals
            var storedSecurityPrincipals = await access.GetSecurityPrincipals(contextUserId);

            // Validate SecurityPrincipal list returned by AccessControl.GetSecurityPrincipals()
            Assert.IsNotNull(storedSecurityPrincipals, "Expected list returned by AccessControl.GetSecurityPrincipals() to not be null");
            Assert.HasCount(2, storedSecurityPrincipals, "Expected list returned by AccessControl.GetSecurityPrincipals() to have 2 SecurityPrincipal objects");
            foreach (var passedPrincipal in adminSecurityPrincipals)
            {
                Assert.IsNotNull(storedSecurityPrincipals.Find(x => x.Id == passedPrincipal.Id), $"Expected a SecurityPrincipal returned by GetSecurityPrincipals() to match Id '{passedPrincipal.Id}' of SecurityPrincipal passed into AddSecurityPrincipal()");
            }
        }

        [TestMethod]
        public async Task TestGetSecurityPrincipalsNoRoles()
        {
            // Add test security principals
            var securityPrincipalAdded = (await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.TestAdmin)).IsSuccess;

            // Get stored security principals
            Assert.IsFalse(securityPrincipalAdded, $"Expected AddSecurityPrincipal() to be unsuccessful without roles defined for {contextUserId}");
        }

        [TestMethod]
        public async Task TestAddGetSecurityPrincipal()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            foreach (var securityPrincipal in adminSecurityPrincipals)
            {
                // Get stored security principal
                var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, securityPrincipal.Id);

                // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal()
                Assert.IsNotNull(storedSecurityPrincipal, "Expected object returned by AccessControl.GetSecurityPrincipal() to not be null");
                Assert.AreEqual(storedSecurityPrincipal.Id, securityPrincipal.Id, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Id '{securityPrincipal.Id}' of SecurityPrincipal passed into AddSecurityPrincipal()");
            }
        }

        [TestMethod]
        public async Task TestAddGetAssignedRoles()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            var addPolicy = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            Assert.IsTrue(addPolicy, "Expected to add role");

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            var addedRole = await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            Assert.IsTrue(addedRole, "Expected to add role");

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate AssignedRole list returned by AccessControl.GetAssignedRoles()
            foreach (var assignedRole in assignedRoles)
            {
                var adminAssignedRoles = await access.GetAssignedRoles(contextUserId, assignedRole.SecurityPrincipalId);
                Assert.IsNotNull(adminAssignedRoles, "Expected list returned by AccessControl.GetAssignedRoles() to not be null");
                Assert.HasCount(1, adminAssignedRoles, "Expected list returned by AccessControl.GetAssignedRoles() to have 1 AssignedRole object");
                Assert.AreEqual(assignedRole.SecurityPrincipalId, adminAssignedRoles[0].SecurityPrincipalId, "Expected AssignedRole returned by GetAssignedRoles() to match SecurityPrincipalId of AssignedRole passed into AddAssignedRole()");
            }
        }

        [TestMethod]
        public async Task TestGetAssignedRolesNoRoles()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // assigned admin role to TestAdmin (also the contextUserId) so they can check roles for the other admin user
            await access.AddAssignedRole(TestSecurityPrincipals.TestAdmin.Id, TestAssignedRoles.TestAdmin, bypassIntegrityCheck: true);

            // Validate AssignedRole list returned by AccessControl.GetAssignedRoles()
            var adminAssignedRoles = await access.GetAssignedRoles(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsNotNull(adminAssignedRoles, "Expected list returned by AccessControl.GetAssignedRoles() to not be null");
            Assert.IsEmpty(adminAssignedRoles, "Expected list returned by AccessControl.GetAssignedRoles() to have no AssignedRole objects");
        }

        [TestMethod]
        public async Task TestAddResourcePolicyNoRoles()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            var addedResourcePolicy = await access.AddResourcePolicy(contextUserId, policy);

            // Validate that AddResourcePolicy() failed when no roles are defined
            Assert.IsFalse(addedResourcePolicy, $"Unable to add a resource policy using {contextUserId} when roles are undefined");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipal()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };

            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate email of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before update
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.AreEqual(storedSecurityPrincipal.Email, adminSecurityPrincipals[0].Email, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Email '{adminSecurityPrincipals[0].Email}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Update security principal in AccessControl with a new principal object of the same Id, but different email
            var updateSecurityPrincipal = new SecurityPrincipal
            {
                Id = TestSecurityPrincipals.Admin.Id,
                Username = TestSecurityPrincipals.Admin.Username,
                Description = TestSecurityPrincipals.Admin.Description,
                Email = "new_test_email@test.com"
            };

            var securityPrincipalUpdated = (await access.UpdateSecurityPrincipal(contextUserId, updateSecurityPrincipal)).IsSuccess;
            Assert.IsTrue(securityPrincipalUpdated, $"Expected security principal update for {updateSecurityPrincipal.Id} to succeed");

            // Validate email of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after update
            storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, updateSecurityPrincipal.Id);
            Assert.AreNotEqual(storedSecurityPrincipal.Email, adminSecurityPrincipals[0].Email, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to not match previous Email '{adminSecurityPrincipals[0].Email}' of SecurityPrincipal passed into AddSecurityPrincipal()");
            Assert.AreEqual(storedSecurityPrincipal.Email, updateSecurityPrincipal.Email, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match updated Email '{updateSecurityPrincipal.Email}' of SecurityPrincipal passed into AddSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalNoRoles()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Validate email of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before update
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.AreEqual(storedSecurityPrincipal.Email, adminSecurityPrincipals[0].Email, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Email '{adminSecurityPrincipals[0].Email}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Update security principal in AccessControl with a new principal object of the same Id, but different email, with roles undefined
            var newSecurityPrincipal = TestSecurityPrincipals.Admin;
            newSecurityPrincipal.Email = "new_test_email@test.com";

            var securityPrincipalUpdated = (await access.UpdateSecurityPrincipal(contextUserId, newSecurityPrincipal)).IsSuccess;
            Assert.IsFalse(securityPrincipalUpdated, $"Expected security principal update for {newSecurityPrincipal.Id} to be unsuccessful without roles defined");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalBadUpdate()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate email of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before update
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.AreEqual(storedSecurityPrincipal.Email, adminSecurityPrincipals[0].Email, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Email '{adminSecurityPrincipals[0].Email}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Update security principal in AccessControl with a new principal object with a bad Id name and different email
            var newSecurityPrincipal = TestSecurityPrincipals.Admin;
            newSecurityPrincipal.Email = "new_test_email@test.com";
            newSecurityPrincipal.Id = "missing_username";
            var securityPrincipalUpdated = (await access.UpdateSecurityPrincipal(contextUserId, newSecurityPrincipal)).IsSuccess;

            Assert.IsFalse(securityPrincipalUpdated, $"Expected security principal update for {newSecurityPrincipal.Id} to be unsuccessful with bad update data (Id does not already exist in store)");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalPassword()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            var firstPassword = adminSecurityPrincipals[0].Password;
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate password of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before update
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id, includePassword: true);
            var firstPasswordHashed = access.HashPassword(firstPassword, storedSecurityPrincipal.Password.Split('.')[1]);
            Assert.AreEqual(storedSecurityPrincipal.Password, firstPasswordHashed, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Password '{firstPasswordHashed}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Update security principal in AccessControl with a new password
            var newPassword = "HGFEDCBA";
            var securityPrincipalUpdated = await access.UpdateSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordUpdate(adminSecurityPrincipals[0].Id, firstPassword, newPassword));
            Assert.IsTrue(securityPrincipalUpdated, $"Expected security principal password update for {adminSecurityPrincipals[0].Id} to succeed");

            // Validate password of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after update
            storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id, includePassword: true);
            var newPasswordHashed = access.HashPassword(newPassword, storedSecurityPrincipal.Password.Split('.')[1]);

            Assert.AreNotEqual(storedSecurityPrincipal.Password, firstPasswordHashed, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to not match previous Password '{firstPasswordHashed}' of SecurityPrincipal passed into AddSecurityPrincipal()");
            Assert.AreEqual(storedSecurityPrincipal.Password, newPasswordHashed, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match updated Password '{newPasswordHashed}' of SecurityPrincipal passed into AddSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestAddSecurityPrincipalRejectsTooShortSuppliedPassword()
        {
            var shortPasswordPrincipal = new SecurityPrincipal
            {
                Id = "short-pwd-user",
                Username = "shortpwd",
                Password = new string('x', AccessControl.MinimumPasswordLength - 1),
                PrincipalType = SecurityPrincipalType.User
            };

            var added = (await access.AddSecurityPrincipal(contextUserId, shortPasswordPrincipal, bypassIntegrityCheck: true)).IsSuccess;

            Assert.IsFalse(added, "A supplied password below the minimum length must be rejected.");
            Assert.IsNull(await access.GetSecurityPrincipal(contextUserId, shortPasswordPrincipal.Id), "The principal must not have been stored.");
        }

        [TestMethod]
        public async Task TestAddSecurityPrincipalAcceptsSuppliedPasswordAtMinimumLength()
        {
            var principal = new SecurityPrincipal
            {
                Id = "min-pwd-user",
                Username = "minpwd",
                Password = new string('x', AccessControl.MinimumPasswordLength),
                PrincipalType = SecurityPrincipalType.User
            };

            var suppliedPassword = principal.Password;

            var added = (await access.AddSecurityPrincipal(contextUserId, principal, bypassIntegrityCheck: true)).IsSuccess;

            Assert.IsTrue(added, $"A password of exactly {AccessControl.MinimumPasswordLength} characters should be accepted.");

            var stored = await access.GetSecurityPrincipal(contextUserId, principal.Id, includePassword: true);
            Assert.IsTrue(access.IsPasswordValid(suppliedPassword, stored.Password), "The supplied password should have been hashed and stored.");
        }

        [TestMethod]
        public async Task TestAddSecurityPrincipalStillGeneratesPasswordForAutomatedPrincipals()
        {
            // Managed instance and other automated principals are created with no password. They must keep working
            // and be given a generated one, rather than being caught by the minimum length rule.
            var automatedPrincipal = new SecurityPrincipal
            {
                Id = "automated-principal",
                Title = "Managed Instances Service Principal",
                PrincipalType = SecurityPrincipalType.Application,
                IsBuiltIn = true
            };

            var added = (await access.AddSecurityPrincipal(contextUserId, automatedPrincipal, bypassIntegrityCheck: true)).IsSuccess;

            Assert.IsTrue(added, "A principal created without a password must still be accepted.");

            var stored = await access.GetSecurityPrincipal(contextUserId, automatedPrincipal.Id, includePassword: true);
            Assert.IsFalse(string.IsNullOrWhiteSpace(stored.Password), "A generated password hash should have been stored.");
            Assert.IsFalse(access.IsPasswordValid("", stored.Password), "The generated password must not be blank.");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalPasswordRejectsTooShortPassword()
        {
            // The management UI applies its own minimum, so this covers a direct API caller or any client which
            // does not. Without a server side rule a blank or one character password can be set.
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            var firstPassword = adminSecurityPrincipals[0].Password;
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            var principalId = adminSecurityPrincipals[0].Id;

            foreach (var tooShort in new[] { null, "", "   ", "a", "abc" })
            {
                var updated = await access.UpdateSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordUpdate(principalId, firstPassword, tooShort));
                Assert.IsFalse(updated, $"A password of '{tooShort ?? "null"}' is below the minimum length and must be rejected.");
            }

            // the original password must still be the one in effect
            var stored = await access.GetSecurityPrincipal(contextUserId, principalId, includePassword: true);
            Assert.IsTrue(access.IsPasswordValid(firstPassword, stored.Password), "A rejected update must leave the existing password unchanged.");

            // a password exactly at the minimum length is accepted
            var atMinimum = new string('x', AccessControl.MinimumPasswordLength);
            var acceptedAtMinimum = await access.UpdateSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordUpdate(principalId, firstPassword, atMinimum));
            Assert.IsTrue(acceptedAtMinimum, $"A password of exactly {AccessControl.MinimumPasswordLength} characters should be accepted.");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalPasswordNoRoles()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            var firstPassword = adminSecurityPrincipals[0].Password;
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Update security principal in AccessControl with a new password
            var newPassword = "HGFEDCBA";
            var securityPrincipalUpdated = await access.UpdateSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordUpdate(adminSecurityPrincipals[0].Id, firstPassword, newPassword));
            Assert.IsFalse(securityPrincipalUpdated, $"Expected security principal password update for {adminSecurityPrincipals[0].Id} to fail without roles");

            // Validate password of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after failed update
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id, includePassword: true);
            var firstPasswordHashed = access.HashPassword(firstPassword, storedSecurityPrincipal.Password.Split('.')[1]);

            Assert.AreEqual(storedSecurityPrincipal.Password, firstPasswordHashed, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Password '{firstPasswordHashed}' of SecurityPrincipal passed into AddSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalPasswordBypass()
        {
            var principal = TestSecurityPrincipals.TestAdmin;
            var firstPassword = principal.Password;
            Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, principal, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");

            var system = StandardSecurityPrincipals.System;
            var newPassword = "break-glass-password";

            // the system holds no role, so without the bypass it may not change someone else's password
            var withoutBypass = await access.UpdateSecurityPrincipalPassword(system, new SecurityPrincipalPasswordUpdate { SecurityPrincipalId = principal.Id, NewPassword = newPassword }, requirePasswordConfirmation: false);
            Assert.IsFalse(withoutBypass, "System must not update another principal's password without the bypass.");

            // the bypass still applies the minimum length
            var tooShort = await access.UpdateSecurityPrincipalPassword(system, new SecurityPrincipalPasswordUpdate { SecurityPrincipalId = principal.Id, NewPassword = "short" }, requirePasswordConfirmation: false, bypassIntegrityCheck: true);
            Assert.IsFalse(tooShort, "The bypass must not skip the minimum password length.");

            var unknown = await access.UpdateSecurityPrincipalPassword(system, new SecurityPrincipalPasswordUpdate { SecurityPrincipalId = "no-such-principal", NewPassword = newPassword }, requirePasswordConfirmation: false, bypassIntegrityCheck: true);
            Assert.IsFalse(unknown, "Updating a principal which does not exist should fail rather than throw.");

            var updated = await access.UpdateSecurityPrincipalPassword(system, new SecurityPrincipalPasswordUpdate { SecurityPrincipalId = principal.Id, NewPassword = newPassword }, requirePasswordConfirmation: false, bypassIntegrityCheck: true);
            Assert.IsTrue(updated, "The bypass should allow a reset without the previous password.");

            var stored = await access.GetSecurityPrincipal(contextUserId, principal.Id, includePassword: true);
            Assert.IsTrue(access.IsPasswordValid(newPassword, stored.Password), "The new password should be in effect.");
            Assert.IsFalse(access.IsPasswordValid(firstPassword, stored.Password), "The previous password should no longer be valid.");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalPasswordBadPassword()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            var firstPassword = adminSecurityPrincipals[0].Password;
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Update security principal in AccessControl with a new password, but wrong original password
            var newPassword = "HGFEDCBA";
            var securityPrincipalUpdated = await access.UpdateSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordUpdate(adminSecurityPrincipals[0].Id, firstPassword.ToLower(), newPassword));
            Assert.IsFalse(securityPrincipalUpdated, $"Expected security principal password update for {adminSecurityPrincipals[0].Id} to fail with wrong password");

            // Validate password of SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after failed update
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id, includePassword: true);
            var firstPasswordHashed = access.HashPassword(firstPassword, storedSecurityPrincipal.Password.Split('.')[1]);
            Assert.AreEqual(storedSecurityPrincipal.Password, firstPasswordHashed, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Password '{firstPasswordHashed}' of SecurityPrincipal passed into AddSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestDeleteSecurityPrincipal()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before delete is not null
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsNotNull(storedSecurityPrincipal, "Expected object returned by AccessControl.GetSecurityPrincipal() to not be null");
            Assert.AreEqual(storedSecurityPrincipal.Id, adminSecurityPrincipals[0].Id, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Id '{adminSecurityPrincipals[0].Id}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Delete first security principal in adminSecurityPrincipals list from AccessControl store
            var securityPrincipalDeleted = await access.DeleteSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsTrue(securityPrincipalDeleted, $"Expected security principal deletion for {adminSecurityPrincipals[0].Id} to succeed");

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after delete is null
            storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsNull(storedSecurityPrincipal, $"Expected SecurityPrincipal for '{adminSecurityPrincipals[0].Id}' to be null from GetSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestDeleteSecurityPrincipalNoRoles()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before delete is not null
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsNotNull(storedSecurityPrincipal, "Expected object returned by AccessControl.GetSecurityPrincipal() to not be null");
            Assert.AreEqual(storedSecurityPrincipal.Id, adminSecurityPrincipals[0].Id, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Id '{adminSecurityPrincipals[0].Id}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Try to delete first security principal in adminSecurityPrincipals list from AccessControl store
            var securityPrincipalDeleted = await access.DeleteSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsFalse(securityPrincipalDeleted, $"Expected security principal deletion for {adminSecurityPrincipals[0].Id} to fail without roles defined");

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after delete is not null
            storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[0].Id);
            Assert.IsNotNull(storedSecurityPrincipal, $"Expected SecurityPrincipal for '{adminSecurityPrincipals[0].Id}' to not be null from GetSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestDeleteSecurityPrincipalSelfDeletion()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before delete is not null
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[1].Id);
            Assert.IsNotNull(storedSecurityPrincipal, "Expected object returned by AccessControl.GetSecurityPrincipal() to not be null");
            Assert.AreEqual(storedSecurityPrincipal.Id, adminSecurityPrincipals[1].Id, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Id '{adminSecurityPrincipals[1].Id}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Try to delete second security principal in adminSecurityPrincipals list from AccessControl store
            var securityPrincipalDeleted = await access.DeleteSecurityPrincipal(contextUserId, contextUserId);
            Assert.IsFalse(securityPrincipalDeleted, $"Expected security principal self deletion for {contextUserId} to fail");

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after delete is not null
            storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[1].Id);
            Assert.IsNotNull(storedSecurityPrincipal, $"Expected SecurityPrincipal for '{adminSecurityPrincipals[1].Id}' to not be null from GetSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestDeleteSecurityPrincipalBadId()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() before delete is not null
            var storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[1].Id);
            Assert.IsNotNull(storedSecurityPrincipal, "Expected object returned by AccessControl.GetSecurityPrincipal() to not be null");
            Assert.AreEqual(storedSecurityPrincipal.Id, adminSecurityPrincipals[1].Id, $"Expected SecurityPrincipal returned by GetSecurityPrincipal() to match Id '{adminSecurityPrincipals[1].Id}' of SecurityPrincipal passed into AddSecurityPrincipal()");

            // Try to delete second security principal in adminSecurityPrincipals list from AccessControl store
            var securityPrincipalDeleted = await access.DeleteSecurityPrincipal(contextUserId, contextUserId.ToUpper());
            Assert.IsFalse(securityPrincipalDeleted, $"Expected security principal deletion for {contextUserId.ToUpper()} to fail");

            // Validate SecurityPrincipal object returned by AccessControl.GetSecurityPrincipal() after delete is not null
            storedSecurityPrincipal = await access.GetSecurityPrincipal(contextUserId, adminSecurityPrincipals[1].Id);
            Assert.IsNotNull(storedSecurityPrincipal, $"Expected SecurityPrincipal for '{adminSecurityPrincipals[1].Id}' to not be null from GetSecurityPrincipal()");
        }

        [TestMethod]
        public async Task TestIsPrincipalInRole()
        {
            // Add test security principals
            var adminSecurityPrincipals = new List<SecurityPrincipal> { TestSecurityPrincipals.Admin, TestSecurityPrincipals.TestAdmin };
            foreach (var p in adminSecurityPrincipals)
            {
                Assert.IsTrue((await access.AddSecurityPrincipal(contextUserId, p, bypassIntegrityCheck: true)).IsSuccess, "test setup should succeed");
            }

            // Setup security principal actions
            var actions = Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.System);
            foreach (var a in actions)
            {
                Assert.IsTrue(await access.AddResourceAction(contextUserId, a, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.AccessAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.Administrator.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Assign security principals to roles and add roles and policy assignments to store
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.Admin, TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Validate specified admin user is a principal role
            bool hasAccess;
            foreach (var assignedRole in assignedRoles)
            {
                hasAccess = await access.IsPrincipalInRole(assignedRole.SecurityPrincipalId, StandardRoles.Administrator.Id);
                Assert.IsTrue(hasAccess, $"User '{assignedRole.SecurityPrincipalId}' should be in role");
            }

            // Validate fake admin user is not a principal role
            hasAccess = await access.IsPrincipalInRole("admin_02", StandardRoles.Administrator.Id);
            Assert.IsFalse(hasAccess, "User should not be in role");
        }

        [TestMethod]
        public async Task TestDomainAuth()
        {
            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.CertificateDownload));

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Assign security principals to roles and add roles and policy assignments to store
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.DevopsUserDomainConsumer, true); // devops user in consumer role for a specific domain

            // Validate user can consume a cert for a given domain 
            var isAuthorised = await access.IsSecurityPrincipalAuthorised(new AccessCheck(TestSecurityPrincipals.DevopsAppDomainConsumer.Id, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "www.example.com"));
            Assert.IsTrue(isAuthorised, "User should be a cert consumer for this domain");

            // Validate user can't consume a cert for a subdomain they haven't been granted
            isAuthorised = await access.IsSecurityPrincipalAuthorised(new AccessCheck(TestSecurityPrincipals.DevopsAppDomainConsumer.Id, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "secure.example.com"));
            Assert.IsFalse(isAuthorised, "User should not be a cert consumer for this domain");
        }

        [TestMethod]
        public async Task TestWildcardDomainAuth()
        {
            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.CertificateDownload));

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Assign security principals to roles and add roles and policy assignments to store
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.DevopsUserWildcardDomainConsumer, bypassIntegrityCheck: true); // devops user in consumer role for a wildcard domain

            // Validate user can consume any subdomain via a granted wildcard
            var isAuthorised = await access.IsSecurityPrincipalAuthorised(new AccessCheck(TestSecurityPrincipals.DevopsUser.Id, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.microsoft.com"));
            Assert.IsTrue(isAuthorised, "User should be a cert consumer for this subdomain via wildcard");

            // Validate user can't consume a random wildcard
            isAuthorised = await access.IsSecurityPrincipalAuthorised(new AccessCheck(TestSecurityPrincipals.DevopsUser.Id, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "*  lkjhasdf98862364"));
            Assert.IsFalse(isAuthorised, "User should not be a cert consumer for random wildcard");

            // Validate user can't consume a random wildcard
            isAuthorised = await access.IsSecurityPrincipalAuthorised(new AccessCheck(TestSecurityPrincipals.DevopsUser.Id, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "lkjhasdf98862364.*.microsoft.com"));
            Assert.IsFalse(isAuthorised, "User should not be a cert consumer for random wildcard");
        }

        [TestMethod]
        public async Task TestRandomUserAuth()
        {
            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.CertificateDownload));

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id);
            await access.AddRole(contextUserId, role);

            // Assign security principals to roles and add roles and policy assignments to store
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.DevopsUserWildcardDomainConsumer); // devops user in consumer role for a wildcard domain

            // Validate that random user should not be authorised
            var isAuthorised = await access.IsSecurityPrincipalAuthorised(new AccessCheck("randomuser", ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.microsoft.com"));
            Assert.IsFalse(isAuthorised, "Unknown user should not be a cert consumer for this subdomain via wildcard");
        }

        [TestMethod]
        public async Task TestSecurityPrincipalPwdValid()
        {
            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);
            var check = await access.CheckSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordCheck(TestSecurityPrincipals.DevopsUser.Id, TestSecurityPrincipals.DevopsUser.Password));

            Assert.IsTrue(check.IsSuccess, "Password should be valid");
        }

        [TestMethod]
        public void TestPasswordNotValidAgainstBlankStoredHash()
        {
            // A principal with no stored password hash must not be able to authenticate. Principals are written to
            // the store with no password by some paths, so this is a state which occurs in practice.
            Assert.IsFalse(access.IsPasswordValid("", null), "A blank password must not match an absent hash.");
            Assert.IsFalse(access.IsPasswordValid("", ""), "A blank password must not match a blank hash.");
            Assert.IsFalse(access.IsPasswordValid("   ", "   "), "Whitespace must not match a whitespace hash.");
            Assert.IsFalse(access.IsPasswordValid("anything", ""), "No password can match an absent hash.");
        }

        [TestMethod]
        public void TestPasswordCheckRejectsMalformedStoredHash()
        {
            // A malformed stored value should fail the login rather than throwing, which would surface as a server
            // error and previously happened when the value contained no '.' separator.
            Assert.IsFalse(access.IsPasswordValid("secret", "not-a-hash"));
            Assert.IsFalse(access.IsPasswordValid("secret", "v1.onlytwoparts"));
            Assert.IsFalse(access.IsPasswordValid("secret", "v1..missingsalt"));
            Assert.IsFalse(access.IsPasswordValid("secret", "v2.c2FsdA==.aGFzaA=="), "An unknown hash version should not be matched.");
            Assert.IsFalse(access.IsPasswordValid("secret", "v1.!!!not-base64!!!.aGFzaA=="), "A non base64 salt should fail rather than throw.");
            Assert.IsFalse(access.IsPasswordValid("secret", "v1.c2FsdA==.aGFzaA==.extra"));
        }

        [TestMethod]
        public void TestPasswordCheckStillMatchesAValidHash()
        {
            // the fail closed changes must not affect a genuine password check
            var hash = access.HashPassword("correct horse battery staple");

            Assert.IsTrue(access.IsPasswordValid("correct horse battery staple", hash));
            Assert.IsFalse(access.IsPasswordValid("wrong password", hash));
            Assert.IsFalse(access.IsPasswordValid("", hash));
            Assert.IsFalse(access.IsPasswordValid(null, hash));
        }

        [TestMethod]
        public async Task TestSecurityPrincipalPwdCheckDoesNotReturnPasswordHash()
        {
            // The principal is fetched with its password hash so the check can be performed, but the hash and salt
            // must not travel back to the caller - the login response is returned to whoever authenticated.
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            var check = await access.CheckSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordCheck(TestSecurityPrincipals.DevopsUser.Id, TestSecurityPrincipals.DevopsUser.Password));

            Assert.IsTrue(check.IsSuccess, "Password should be valid");
            Assert.IsNotNull(check.SecurityPrincipal);
            Assert.IsNull(check.SecurityPrincipal.Password, "The stored password hash must be cleared before the principal is returned.");
        }

        [TestMethod]
        public async Task TestSecurityPrincipalPwdInvalid()
        {
            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);
            var check = await access.CheckSecurityPrincipalPassword(contextUserId, new Models.Hub.SecurityPrincipalPasswordCheck(TestSecurityPrincipals.DevopsUser.Id, "INVALID_PWD"));

            Assert.IsFalse(check.IsSuccess, "Password should not be valid");
        }

        [TestMethod]
        public async Task TestUserAPIToken()
        {
            // setup a test security principal, add them to the certificate consumer role, assign an API token then test if they are authorized based on the API token

            // allow test admin to perform access checks
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.CertificateDownload));

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id);
            await access.AddRole(contextUserId, role);

            // Assign security principals to roles and add roles and policy assignments to store
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.DevopsUserWildcardDomainConsumer); // devops user in consumer role for a wildcard domain

            var assignedRolesForDevopsUser = await access.GetAssignedRoles(contextUserId, TestSecurityPrincipals.DevopsUser.Id);

            // create and assign a new API token
            var apiToken = new AccessToken { ClientId = TestSecurityPrincipals.DevopsUser.Id, Secret = Guid.NewGuid().ToString(), TokenType = AccessTokenTypes.Simple, Description = "An example API token" };
            var apiExpiredToken = new AccessToken { ClientId = TestSecurityPrincipals.DevopsUser.Id, Secret = Guid.NewGuid().ToString(), TokenType = AccessTokenTypes.Simple, Description = "An example expired API token", DateExpiry = DateTimeOffset.UtcNow.AddDays(-1) };
            var apiRevokedToken = new AccessToken { ClientId = TestSecurityPrincipals.DevopsUser.Id, Secret = Guid.NewGuid().ToString(), TokenType = AccessTokenTypes.Simple, Description = "An example revoked API token", DateRevoked = DateTimeOffset.UtcNow.AddDays(-1) };
            var apiTokenBad = new AccessToken { ClientId = TestSecurityPrincipals.DomainOwner.Id, Secret = Guid.NewGuid().ToString(), TokenType = AccessTokenTypes.Simple, Description = "An example bad API token (invalid client id)" };
            var assignedToken = new AssignedAccessToken
            {
                AccessTokens = [apiToken, apiExpiredToken, apiRevokedToken],
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "test token",
                ScopedAssignedRoles = [assignedRolesForDevopsUser.First(r => r.RoleId == StandardRoles.CertificateConsumer.Id).Id]
            };

            await access.AddAssignedAccessToken(contextUserId, assignedToken);

            var isAuthorized = await access.IsAccessTokenAuthorised(apiToken, new AccessCheck(null, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.microsoft.com"));
            Assert.IsTrue(isAuthorized.IsSuccess, "Token should have access");

            isAuthorized = await access.IsAccessTokenAuthorised(apiToken, new AccessCheck(null, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.test.com"));
            Assert.IsFalse(isAuthorized.IsSuccess, "Token should not have access (wrong domain identifier resource)");

            isAuthorized = await access.IsAccessTokenAuthorised(apiTokenBad, new AccessCheck(null, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.microsoft.com"));
            Assert.IsFalse(isAuthorized.IsSuccess, "Token should not have access (bad token)");

            isAuthorized = await access.IsAccessTokenAuthorised(apiExpiredToken, new AccessCheck(null, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.microsoft.com"));
            Assert.IsFalse(isAuthorized.IsSuccess, "Token should not have access (expired)");

            isAuthorized = await access.IsAccessTokenAuthorised(apiRevokedToken, new AccessCheck(null, ResourceTypes.Domain, StandardResourceActions.CertificateDownload, identifier: "random.microsoft.com"));
            Assert.IsFalse(isAuthorized.IsSuccess, "Token should not have access (revoked)");

        }

        [TestMethod]
        public async Task TestAccessTokenSecretIsOnlyReturnedWhenUnlocked()
        {
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.TestAdmin, bypassIntegrityCheck: true);
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            var apiToken = new AccessToken { ClientId = TestSecurityPrincipals.DevopsUser.Id, Secret = Guid.NewGuid().ToString(), TokenType = AccessTokenTypes.Simple };

            await access.AddAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                AccessTokens = [apiToken],
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "test token"
            });

            var listed = (await access.GetAssignedAccessTokens(contextUserId)).SelectMany(t => t.AccessTokens).Single(a => a.Id == apiToken.Id);
            Assert.IsNull(listed.Secret, "Listing should not include the secret");
            Assert.AreEqual(apiToken.ClientId, listed.ClientId);

            var unlocked = await access.UnlockAccessToken(contextUserId, apiToken.Id);
            Assert.IsTrue(unlocked.IsSuccess, unlocked.Message);
            Assert.AreEqual(apiToken.Secret, unlocked.Result?.Secret);

            var listedAgain = (await access.GetAssignedAccessTokens(contextUserId)).SelectMany(t => t.AccessTokens).Single(a => a.Id == apiToken.Id);
            Assert.IsNull(listedAgain.Secret, "Unlocking should not change what the listing returns");

            var notAdmin = await access.UnlockAccessToken(TestSecurityPrincipals.DevopsUser.Id, apiToken.Id);
            Assert.IsFalse(notAdmin.IsSuccess, "Only an administrator should be able to unlock a token");
            Assert.IsNull(notAdmin.Result);

            var unknown = await access.UnlockAccessToken(contextUserId, Guid.NewGuid().ToString());
            Assert.IsFalse(unknown.IsSuccess);

            var resolved = await access.ResolveAccessToken(new AccessToken { ClientId = apiToken.ClientId, Secret = apiToken.Secret });
            Assert.IsTrue(resolved.IsSuccess, resolved.Message);

            var wrongSecret = await access.ResolveAccessToken(new AccessToken { ClientId = apiToken.ClientId, Secret = apiToken.Secret.ToUpperInvariant() });
            Assert.IsFalse(wrongSecret.IsSuccess, "A secret which differs only by case should not resolve");

            var noSecret = await access.ResolveAccessToken(new AccessToken { ClientId = apiToken.ClientId, Secret = null! });
            Assert.IsFalse(noSecret.IsSuccess, "A missing secret should not resolve");
        }

        [TestMethod]
        public void TestAllStandardResourceActionsAreAllowedByAtLeastOneRole()
        {
            var actions = Policies.GetStandardResourceActions();
            var policies = Policies.GetStandardPolicies();
            var roles = Policies.GetStandardRoles();

            var policyIdToRoles = roles
                .SelectMany(role => role.Policies.Select(policyId => new { role, policyId }))
                .GroupBy(x => x.policyId, x => x.role)
                .ToDictionary(g => g.Key, g => g.ToList());

            var actionToAllowedRoles = new Dictionary<string, List<Role>>();

            foreach (var action in actions)
            {
                var allowedRoles = new List<Role>();
                foreach (var policy in policies)
                {
                    if (policy.ResourceActions.Contains(action.Id))
                    {
                        if (policyIdToRoles.TryGetValue(policy.Id, out var rolesForPolicy))
                        {
                            allowedRoles.AddRange(rolesForPolicy);
                        }
                    }
                }

                actionToAllowedRoles[action.Id] = allowedRoles.Distinct().ToList();
            }

            var actionsWithoutRoles = actionToAllowedRoles.Where(kvp => kvp.Value.Count == 0).Select(kvp => kvp.Key).ToList();

            Assert.IsEmpty(actionsWithoutRoles, $"The following {actionsWithoutRoles.Count} actions are not allowed by any role: {string.Join(", \r\n", actionsWithoutRoles)}");

            // Additional assertion: Administrator role is allowed to perform each action
            var adminRole = roles.FirstOrDefault(r => r.Id == StandardRoles.Administrator.Id);
            Assert.IsNotNull(adminRole, "Administrator role must exist in standard roles.");

            var actionsNotAllowedByAdmin = actionToAllowedRoles
                .Where(kvp => !kvp.Value.Any(r => r.Id == adminRole.Id))
                .Select(kvp => kvp.Key)
                .ToList();

            // Remove actions that are not applicable to the administrator role
            actionsNotAllowedByAdmin.RemoveAll(a => a == StandardResourceActions.StoredCredentialReadSecret);
            actionsNotAllowedByAdmin.RemoveAll(a => a == StandardResourceActions.ManagementHubInstanceJoin);
            actionsNotAllowedByAdmin.RemoveAll(a => a == StandardResourceActions.ManagedChallengeRequest);
            actionsNotAllowedByAdmin.RemoveAll(a => a == StandardResourceActions.ManagedChallengeCleanup);
            actionsNotAllowedByAdmin.RemoveAll(a => a == StandardResourceActions.ManagedAcmePerformOrder);

            Assert.IsEmpty(actionsNotAllowedByAdmin, $"Administrator role is not allowed to perform the following actions: {string.Join(", \r\n", actionsNotAllowedByAdmin)}");
        }

        #region Tag-Based Access Control Tests

        [TestMethod]
        public void TestIsResourceTagScopeMatch_NoRestrictions_ReturnsTrue()
        {
            // When no tag restrictions are defined, access should be granted
            var result = ResourceAccess.IsResourceTagScopeMatch(
                resourceTags: new List<TagSummary> { new TagSummary { CategoryKey = "environment", Value = "production" } },
                scopedTags: null,
                requireAll: false);

            Assert.IsTrue(result, "Should grant access when no tag restrictions are defined");

            result = ResourceAccess.IsResourceTagScopeMatch(
                resourceTags: new List<TagSummary> { new TagSummary { CategoryKey = "environment", Value = "production" } },
                scopedTags: new List<TagScope>(),
                requireAll: false);

            Assert.IsTrue(result, "Should grant access when tag restrictions list is empty");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_ResourceHasNoTags_ReturnsFalse()
        {
            // When resource has no tags but restrictions exist, access should be denied
            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = "production" }
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(
                resourceTags: null,
                scopedTags: scopedTags,
                requireAll: false);

            Assert.IsFalse(result, "Should deny access when resource has no tags but restrictions exist");

            result = ResourceAccess.IsResourceTagScopeMatch(
                resourceTags: new List<TagSummary>(),
                scopedTags: scopedTags,
                requireAll: false);

            Assert.IsFalse(result, "Should deny access when resource has empty tags list but restrictions exist");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_ExactMatch_ReturnsTrue()
        {
            // When resource tags exactly match the scope
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" }
                        };

            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = "production" }
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: false);
            Assert.IsTrue(result, "Should grant access when tags match exactly (OR logic)");

            result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: true);
            Assert.IsTrue(result, "Should grant access when tags match exactly (AND logic)");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_CategoryOnlyMatch_ReturnsTrue()
        {
            // When scope specifies only category (null value = any value in category)
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "staging" }
                        };

            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = null } // Any value in environment
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: false);
            Assert.IsTrue(result, "Should grant access when resource has any value in the scoped category");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_NoMatch_ReturnsFalse()
        {
            // When resource tags don't match the scope
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "development" }
                        };

            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = "production" }
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: false);
            Assert.IsFalse(result, "Should deny access when tags don't match");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_OrLogic_AnyMatch()
        {
            // OR logic: any scope match is sufficient
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "staging" },
                            new TagSummary { CategoryKey = "department", Value = "IT" }
                        };

            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = "production" }, // Doesn't match
                            new TagScope { CategoryKey = "department", Value = "IT" } // Matches
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: false);
            Assert.IsTrue(result, "Should grant access when any scope matches (OR logic)");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_AndLogic_AllMustMatch()
        {
            // AND logic: all scopes must match
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" },
                            new TagSummary { CategoryKey = "department", Value = "IT" }
                        };

            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = "production" },
                            new TagScope { CategoryKey = "department", Value = "IT" }
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: true);
            Assert.IsTrue(result, "Should grant access when all scopes match (AND logic)");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_AndLogic_PartialMatch_ReturnsFalse()
        {
            // AND logic: partial match should fail
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" },
                            new TagSummary { CategoryKey = "department", Value = "Finance" } // Different value
                        };

            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = "production" }, // Matches
                            new TagScope { CategoryKey = "department", Value = "IT" } // Doesn't match
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: true);
            Assert.IsFalse(result, "Should deny access when not all scopes match (AND logic)");
        }

        [TestMethod]
        public async Task TestTagScopedRoleAuthorization()
        {
            // Test that tag-scoped roles properly restrict access

            // Setup admin roles for context user
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions for managed items
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedItemUpdate), bypassIntegrityCheck: true);

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedItemAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateManager.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Create a tag-scoped assigned role (only for resources tagged with environment:production)
            var tagScopedRole = new AssignedRole
            {
                RoleId = StandardRoles.CertificateManager.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = new List<TagScope>
                            {
                                new TagScope { CategoryKey = "environment", Value = "production" }
                            },
                RequireAllScopedTags = false
            };

            await access.AddAssignedRole(contextUserId, tagScopedRole, bypassIntegrityCheck: true);

            // Test 1: Resource with matching tag - should be authorized
            var productionResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" }
                        };

            var check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = productionResourceTags
            };

            var isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsTrue(isAuthorised, "User should have access to resources tagged with environment:production");

            // Test 2: Resource with non-matching tag - should NOT be authorized
            var developmentResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "development" }
                        };

            check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = developmentResourceTags
            };

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "User should NOT have access to resources tagged with environment:development");

            // Test 3: Resource with no tags - should NOT be authorized (role requires tags)
            check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = new List<TagSummary>()
            };

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "User should NOT have access to resources with no tags when role requires specific tags");
        }

        [TestMethod]
        public async Task TestTagScopedRoleWithMultipleTags()
        {
            // Test AND logic for tag scopes (require all tags)

            // Setup admin roles for context user
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedItemUpdate), bypassIntegrityCheck: true);

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedItemAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateManager.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Create a tag-scoped assigned role requiring ALL tags (AND logic)
            var tagScopedRole = new AssignedRole
            {
                RoleId = StandardRoles.CertificateManager.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = new List<TagScope>
                            {
                                new TagScope { CategoryKey = "environment", Value = "production" },
                                new TagScope { CategoryKey = "department", Value = "IT" }
                            },
                RequireAllScopedTags = true // AND logic
            };

            await access.AddAssignedRole(contextUserId, tagScopedRole, bypassIntegrityCheck: true);

            // Test 1: Resource with ALL matching tags - should be authorized
            var matchingResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" },
                            new TagSummary { CategoryKey = "department", Value = "IT" }
                        };

            var check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = matchingResourceTags
            };

            var isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsTrue(isAuthorised, "User should have access when ALL required tags match");

            // Test 2: Resource with only ONE matching tag - should NOT be authorized (AND logic)
            var partialMatchResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" },
                            new TagSummary { CategoryKey = "department", Value = "Finance" } // Wrong department
                        };

            check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = partialMatchResourceTags
            };

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "User should NOT have access when only some tags match (AND logic)");
        }

        [TestMethod]
        public async Task TestNonTagScopedRoleGrantsFullAccess()
        {
            // Test that a user with a non-tag-scoped role can access any resource

            // Setup admin roles for context user
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedItemUpdate), bypassIntegrityCheck: true);

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedItemAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateManager.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Create a non-tag-scoped assigned role (full access)
            var nonTagScopedRole = new AssignedRole
            {
                RoleId = StandardRoles.CertificateManager.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = null // No tag restrictions
            };

            await access.AddAssignedRole(contextUserId, nonTagScopedRole, bypassIntegrityCheck: true);

            // User should be able to access any resource regardless of tags
            var anyResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "any-value" },
                            new TagSummary { CategoryKey = "random-category", Value = "random-value" }
                        };

            var check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = anyResourceTags
            };

            var isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsTrue(isAuthorised, "User with non-tag-scoped role should have access to any resource");
        }

        [TestMethod]
        public async Task TestTagScopedCertificateConsumerRoleOnlyAuthorizesMatchingTaggedCertificates()
        {
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.CertificateDownload), bypassIntegrityCheck: true);

            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            var taggedConsumerRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.CertificateConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = new List<TagScope>
                {
                    new TagScope { CategoryKey = "environment", Value = "Development" }
                }
            };

            await access.AddAssignedRole(contextUserId, taggedConsumerRole, bypassIntegrityCheck: true);

            var check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.Certificate,
                ResourceActionId = StandardResourceActions.CertificateDownload,
                ScopedAssignedRoles = new List<string> { taggedConsumerRole.Id },
                ResourceTags = new List<TagSummary>
                {
                    new TagSummary { CategoryKey = "environment", Value = "Development" }
                }
            };

            var isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsTrue(isAuthorised, "User should have access to certificates tagged with environment:Development");

            check.ResourceTags = new List<TagSummary>
            {
                new TagSummary { CategoryKey = "environment", Value = "Production" }
            };

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "User should not have access to certificates tagged with environment:Production");

            check.ResourceTags = new List<TagSummary>();

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "User should not have access to untagged certificates when the assigned consumer role is tag-scoped");
        }

        [TestMethod]
        public async Task TestTagScopedCertificateConsumerRoleIsNotBypassedByUnrelatedUnscopedRole()
        {
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.CertificateDownload), bypassIntegrityCheck: true);
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagementHubInstancesList), bypassIntegrityCheck: true);

            var consumerPolicy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer);
            _ = await access.AddResourcePolicy(contextUserId, consumerPolicy, bypassIntegrityCheck: true);

            var readerPolicy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagementHubReader);
            _ = await access.AddResourcePolicy(contextUserId, readerPolicy, bypassIntegrityCheck: true);

            var certificateConsumerRole = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id);
            await access.AddRole(contextUserId, certificateConsumerRole, bypassIntegrityCheck: true);

            var hubViewerRole = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.HubViewer.Id);
            await access.AddRole(contextUserId, hubViewerRole, bypassIntegrityCheck: true);

            var taggedConsumerRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.CertificateConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = new List<TagScope>
                {
                    new TagScope { CategoryKey = "environment", Value = "Development" }
                }
            };

            var unrelatedUnscopedRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.HubViewer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(contextUserId, taggedConsumerRole, bypassIntegrityCheck: true);
            await access.AddAssignedRole(contextUserId, unrelatedUnscopedRole, bypassIntegrityCheck: true);

            var check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.Certificate,
                ResourceActionId = StandardResourceActions.CertificateDownload,
                ResourceTags = new List<TagSummary>
                {
                    new TagSummary { CategoryKey = "environment", Value = "Development" }
                }
            };

            var isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsTrue(isAuthorised, "Matching certificate tags should authorize access via the tag-scoped consumer role");

            check.ResourceTags = new List<TagSummary>
            {
                new TagSummary { CategoryKey = "environment", Value = "Production" }
            };

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "An unrelated unscoped role should not bypass tag restrictions for certificate download");

            check.ResourceTags = new List<TagSummary>();

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "An unrelated unscoped role should not grant access to untagged certificates when the consumer role is tag-scoped");
        }

        [TestMethod]
        public async Task TestTagScopedManagedChallengeConsumerRoleIsNotBypassedByUnrelatedUnscopedRole()
        {
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedChallengeRequest), bypassIntegrityCheck: true);
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagementHubInstancesList), bypassIntegrityCheck: true);

            var challengeConsumerPolicy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedChallengeConsumer);
            _ = await access.AddResourcePolicy(contextUserId, challengeConsumerPolicy, bypassIntegrityCheck: true);

            var readerPolicy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagementHubReader);
            _ = await access.AddResourcePolicy(contextUserId, readerPolicy, bypassIntegrityCheck: true);

            var managedChallengeConsumerRole = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedChallengeConsumer.Id);
            await access.AddRole(contextUserId, managedChallengeConsumerRole, bypassIntegrityCheck: true);

            var hubViewerRole = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.HubViewer.Id);
            await access.AddRole(contextUserId, hubViewerRole, bypassIntegrityCheck: true);

            var taggedChallengeConsumerRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = new List<TagScope>
                {
                    new TagScope { CategoryKey = "environment", Value = "Development" }
                }
            };

            var unrelatedUnscopedRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.HubViewer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(contextUserId, taggedChallengeConsumerRole, bypassIntegrityCheck: true);
            await access.AddAssignedRole(contextUserId, unrelatedUnscopedRole, bypassIntegrityCheck: true);

            var check = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedChallenge,
                ResourceActionId = StandardResourceActions.ManagedChallengeRequest,
                ResourceTags = new List<TagSummary>
                {
                    new TagSummary { CategoryKey = "environment", Value = "Development" }
                }
            };

            var isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsTrue(isAuthorised, "Matching managed challenge tags should authorize access via the tag-scoped consumer role");

            check.ResourceTags = new List<TagSummary>
            {
                new TagSummary { CategoryKey = "environment", Value = "Production" }
            };

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "An unrelated unscoped role should not bypass tag restrictions for managed challenge access");

            check.ResourceTags = new List<TagSummary>();

            isAuthorised = await access.IsSecurityPrincipalAuthorised(check);
            Assert.IsFalse(isAuthorised, "An unrelated unscoped role should not grant access to untagged managed challenges when the consumer role is tag-scoped");
        }

        [TestMethod]
        public async Task TestApiTokenWithTagScopedRole()
        {
            // Test that API tokens respect tag scopes on their assigned roles

            // Setup admin roles for context user
            var assignedRoles = new List<AssignedRole> { TestAssignedRoles.TestAdmin };
            foreach (var r in assignedRoles)
            {
                Assert.IsTrue(await access.AddAssignedRole(contextUserId, r, bypassIntegrityCheck: true), "test setup should succeed");
            }

            // Add test devops user security principal
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            // Setup security principal actions
            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedItemUpdate), bypassIntegrityCheck: true);

            // Setup policy with actions and add policy to store
            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedItemAdmin);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            // Setup and add roles and policy assignments to store
            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateManager.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // Create a tag-scoped assigned role
            var tagScopedRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.CertificateManager.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags = new List<TagScope>
                            {
                                new TagScope { CategoryKey = "environment", Value = "production" }
                            },
                RequireAllScopedTags = false
            };

            await access.AddAssignedRole(contextUserId, tagScopedRole, bypassIntegrityCheck: true);

            // Create and assign an API token scoped to the tag-scoped role
            var apiToken = new AccessToken
            {
                ClientId = TestSecurityPrincipals.DevopsUser.Id,
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple,
                Description = "Tag-scoped API token"
            };

            var assignedToken = new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                AccessTokens = new List<AccessToken> { apiToken },
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Production API Token",
                ScopedAssignedRoles = new List<string> { tagScopedRole.Id }
            };

            await access.AddAssignedAccessToken(contextUserId, assignedToken);

            // Test 1: API token accessing resource with matching tag - should be authorized
            var productionResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "production" }
                        };

            var check = new AccessCheck
            {
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = productionResourceTags
            };

            var isAuthorized = await access.IsAccessTokenAuthorised(apiToken, check);
            Assert.IsTrue(isAuthorized.IsSuccess, "API token should have access to production resources");

            // Test 2: API token accessing resource with non-matching tag - should NOT be authorized
            var developmentResourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "development" }
                        };

            check = new AccessCheck
            {
                ResourceType = ResourceTypes.ManagedItem,
                ResourceActionId = StandardResourceActions.ManagedItemUpdate,
                ResourceTags = developmentResourceTags
            };

            isAuthorized = await access.IsAccessTokenAuthorised(apiToken, check);
            Assert.IsFalse(isAuthorized.IsSuccess, "API token should NOT have access to development resources");
        }

        /// <summary>
        /// An access token holds AssignedRole ids, not role ids. Removing and re-assigning a role gives it a new
        /// AssignedRole id, leaving the token scoped to an assignment which no longer exists. The scope filter then
        /// reduces the principal's roles to nothing, which denies everything the token could previously do - so the
        /// denial has to say that, rather than reading as though the role was never assigned.
        /// </summary>
        [TestMethod]
        public async Task TestAccessTokenScopedToRemovedRoleAssignmentReportsStaleScope()
        {
            // adding assigned access tokens requires the context user to be an admin
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.TestAdmin, bypassIntegrityCheck: true);

            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedChallengeRequest), bypassIntegrityCheck: true);

            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedChallengeConsumer);
            _ = await access.AddResourcePolicy(contextUserId, policy, bypassIntegrityCheck: true);

            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedChallengeConsumer.Id);
            await access.AddRole(contextUserId, role, bypassIntegrityCheck: true);

            // the role assignment which exists now, after the role was removed and re-assigned
            var currentAssignment = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(contextUserId, currentAssignment, bypassIntegrityCheck: true);

            var apiToken = new AccessToken
            {
                ClientId = TestSecurityPrincipals.DevopsUser.Id,
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple,
                Description = "Managed challenge API token"
            };

            var staleAssignedRoleId = Guid.NewGuid().ToString();

            await access.AddAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                AccessTokens = new List<AccessToken> { apiToken },
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Managed Challenge Token",

                // still scoped to the assignment id the role had before it was re-assigned
                ScopedAssignedRoles = new List<string> { staleAssignedRoleId }
            });

            var check = new AccessCheck
            {
                ResourceType = ResourceTypes.ManagedChallenge,
                ResourceActionId = StandardResourceActions.ManagedChallengeRequest
            };

            var isAuthorized = await access.IsAccessTokenAuthorised(apiToken, check);

            Assert.IsFalse(isAuthorized.IsSuccess, "A token scoped only to a removed role assignment cannot authorize anything");
            StringAssert.Contains(isAuthorized.Message, staleAssignedRoleId, "The denial must name the stale role assignment the token is scoped to");
            StringAssert.Contains(isAuthorized.Message, "no longer exist");

            // the same principal and action are authorized when the token is not scoped to the removed assignment
            var unscopedToken = new AccessToken
            {
                ClientId = TestSecurityPrincipals.DevopsUser.Id + "-unscoped",
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple
            };

            await access.AddAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                AccessTokens = new List<AccessToken> { unscopedToken },
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Unscoped Token"
            });

            var unscopedResult = await access.IsAccessTokenAuthorised(unscopedToken, check);
            Assert.IsTrue(unscopedResult.IsSuccess, unscopedResult.Message);
        }

        /// <summary>
        /// Assigned role ids are guids whose casing carries no meaning, and they are deduplicated case insensitively
        /// elsewhere. A casing difference between a token's scope and the stored assignment must not reduce the
        /// scope to nothing, which would deny everything the token can do.
        /// </summary>
        [TestMethod]
        public async Task TestAccessTokenScopeMatchesAssignedRoleIdCaseInsensitively()
        {
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.TestAdmin, bypassIntegrityCheck: true);
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedChallengeRequest), bypassIntegrityCheck: true);
            _ = await access.AddResourcePolicy(contextUserId, Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedChallengeConsumer), bypassIntegrityCheck: true);
            await access.AddRole(contextUserId, Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedChallengeConsumer.Id), bypassIntegrityCheck: true);

            var assignment = new AssignedRole
            {
                Id = Guid.NewGuid().ToString().ToLowerInvariant(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(contextUserId, assignment, bypassIntegrityCheck: true);

            var apiToken = new AccessToken
            {
                ClientId = TestSecurityPrincipals.DevopsUser.Id,
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple
            };

            await access.AddAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                AccessTokens = new List<AccessToken> { apiToken },
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Managed Challenge Token",

                // same assignment, different casing
                ScopedAssignedRoles = new List<string> { assignment.Id.ToUpperInvariant() }
            });

            var result = await access.IsAccessTokenAuthorised(apiToken, new AccessCheck
            {
                ResourceType = ResourceTypes.ManagedChallenge,
                ResourceActionId = StandardResourceActions.ManagedChallengeRequest
            });

            Assert.IsTrue(result.IsSuccess, result.Message);
        }

        /// <summary>
        /// Removing a role from a principal and assigning it again only breaks a token scoped to it when the removal
        /// is saved first. Removing and re-adding in one update keeps the assignment id, because an add for a role
        /// the principal still holds is applied to the existing assignment. Saving the removal deletes the
        /// assignment, so the later add creates a new one and any token still scoped to the old id grants nothing.
        /// </summary>
        [TestMethod]
        public async Task TestRemovingAndReassigningARoleOnlyBreaksATokenScopeWhenSavedSeparately()
        {
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.TestAdmin, bypassIntegrityCheck: true);
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedChallengeRequest), bypassIntegrityCheck: true);
            _ = await access.AddResourcePolicy(contextUserId, Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedChallengeConsumer), bypassIntegrityCheck: true);
            await access.AddRole(contextUserId, Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedChallengeConsumer.Id), bypassIntegrityCheck: true);

            var originalAssignment = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(contextUserId, originalAssignment, bypassIntegrityCheck: true);

            var apiToken = new AccessToken
            {
                ClientId = TestSecurityPrincipals.DevopsUser.Id,
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple
            };

            await access.AddAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                AccessTokens = new List<AccessToken> { apiToken },
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Managed Challenge Token",
                ScopedAssignedRoles = new List<string> { originalAssignment.Id }
            });

            var check = new AccessCheck
            {
                ResourceType = ResourceTypes.ManagedChallenge,
                ResourceActionId = StandardResourceActions.ManagedChallengeRequest
            };

            Assert.IsTrue((await access.IsAccessTokenAuthorised(apiToken, check)).IsSuccess, "Precondition: the token authorizes via its scoped assignment");

            AssignedRole NewAssignmentForSameRole() => new()
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            // removed then re-added before saving: the roles dialog cancels the pending removal, so the update only
            // carries the add, which lands on the assignment for that role which is still there
            await access.UpdateAssignedRoles(contextUserId, new SecurityPrincipalAssignedRoleUpdate
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                AddedAssignedRoles = [NewAssignmentForSameRole()],
                RemovedAssignedRoles = []
            });

            var assignmentsAfterSingleSave = await access.GetAssignedRoles(contextUserId, TestSecurityPrincipals.DevopsUser.Id);
            Assert.AreEqual(originalAssignment.Id, assignmentsAfterSingleSave.Single(a => a.RoleId == StandardRoles.ManagedChallengeConsumer.Id).Id, "The existing assignment should be left as it is");
            Assert.IsTrue((await access.IsAccessTokenAuthorised(apiToken, check)).IsSuccess, "The token should still authorize after a remove and re-add in one save");

            // removal saved on its own, then the role assigned again: a new assignment id, and the token still points
            // at the old one
            await access.UpdateAssignedRoles(contextUserId, new SecurityPrincipalAssignedRoleUpdate
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                AddedAssignedRoles = [],
                RemovedAssignedRoles = [NewAssignmentForSameRole()]
            });

            await access.UpdateAssignedRoles(contextUserId, new SecurityPrincipalAssignedRoleUpdate
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                AddedAssignedRoles = [NewAssignmentForSameRole()],
                RemovedAssignedRoles = []
            });

            var assignmentsAfterTwoSaves = await access.GetAssignedRoles(contextUserId, TestSecurityPrincipals.DevopsUser.Id);
            var reassigned = assignmentsAfterTwoSaves.Single(a => a.RoleId == StandardRoles.ManagedChallengeConsumer.Id);

            Assert.AreNotEqual(originalAssignment.Id, reassigned.Id, "Re-assigning after a saved removal creates a new role assignment");

            var denied = await access.IsAccessTokenAuthorised(apiToken, check);

            Assert.IsFalse(denied.IsSuccess, "The token is still scoped to the assignment which was removed");
            StringAssert.Contains(denied.Message, originalAssignment.Id);
            StringAssert.Contains(denied.Message, "no longer exist");
        }

        /// <summary>
        /// The recovery path for a token scoped to a removed role assignment: re-scope it to the current assignment
        /// and it works again, with the same client id and secret, so nothing using the token has to be reconfigured.
        /// </summary>
        [TestMethod]
        public async Task TestUpdateAssignedAccessTokenRescopesWithoutChangingTheToken()
        {
            await access.AddAssignedRole(contextUserId, TestAssignedRoles.TestAdmin, bypassIntegrityCheck: true);
            _ = await access.AddSecurityPrincipal(contextUserId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(contextUserId, Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedChallengeRequest), bypassIntegrityCheck: true);
            _ = await access.AddResourcePolicy(contextUserId, Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedChallengeConsumer), bypassIntegrityCheck: true);
            await access.AddRole(contextUserId, Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedChallengeConsumer.Id), bypassIntegrityCheck: true);

            var currentAssignment = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(contextUserId, currentAssignment, bypassIntegrityCheck: true);

            var apiToken = new AccessToken
            {
                ClientId = TestSecurityPrincipals.DevopsUser.Id,
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple
            };

            var assignedTokenId = Guid.NewGuid().ToString();

            await access.AddAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = assignedTokenId,
                AccessTokens = new List<AccessToken> { apiToken },
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Managed Challenge Token",
                ScopedAssignedRoles = new List<string> { Guid.NewGuid().ToString() }
            });

            var check = new AccessCheck
            {
                ResourceType = ResourceTypes.ManagedChallenge,
                ResourceActionId = StandardResourceActions.ManagedChallengeRequest
            };

            Assert.IsFalse((await access.IsAccessTokenAuthorised(apiToken, check)).IsSuccess, "Precondition: the token is scoped to a removed assignment");

            // a scope which does not resolve is refused rather than stored
            var badUpdate = await access.UpdateAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = assignedTokenId,
                Title = "Managed Challenge Token",
                ScopedAssignedRoles = new List<string> { "not-an-assignment-for-this-principal" }
            });

            Assert.IsFalse(badUpdate.IsSuccess);
            StringAssert.Contains(badUpdate.Message, "not assigned to this token's security principal");

            // the token cannot be moved to another identity
            var movedUpdate = await access.UpdateAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = assignedTokenId,
                SecurityPrincipalId = "some-other-principal",
                ScopedAssignedRoles = new List<string> { currentAssignment.Id }
            });

            Assert.IsFalse(movedUpdate.IsSuccess);
            StringAssert.Contains(movedUpdate.Message, "cannot be changed");

            // re-scope to the assignment which exists now
            var update = await access.UpdateAssignedAccessToken(contextUserId, new AssignedAccessToken
            {
                Id = assignedTokenId,
                Title = "Managed Challenge Token (rescoped)",
                Description = "Re-scoped after the role was re-assigned",
                ScopedAssignedRoles = new List<string> { currentAssignment.Id }
            });

            Assert.IsTrue(update.IsSuccess, update.Message);

            // the original credentials still authorize, so nothing using the token needs reconfiguring
            var authorized = await access.IsAccessTokenAuthorised(apiToken, check);
            Assert.IsTrue(authorized.IsSuccess, authorized.Message);

            var stored = (await access.GetAssignedAccessTokens(contextUserId, includeSecrets: true)).Single(t => t.Id == assignedTokenId);

            Assert.AreEqual("Managed Challenge Token (rescoped)", stored.Title);
            CollectionAssert.AreEquivalent(new[] { currentAssignment.Id }, stored.ScopedAssignedRoles);
            Assert.AreEqual(apiToken.ClientId, stored.AccessTokens.Single().ClientId, "The client id must be unchanged by an edit");
            Assert.AreEqual(apiToken.Secret, stored.AccessTokens.Single().Secret, "The secret must be unchanged by an edit");
        }

        [TestMethod]
        public void TestIsResourceTagScopeMatch_MixedCategoryAndValueScopes()
        {
            // Test mixed scopes: some with specific values, some with any value in category
            var resourceTags = new List<TagSummary>
                        {
                            new TagSummary { CategoryKey = "environment", Value = "staging" },
                            new TagSummary { CategoryKey = "department", Value = "IT" },
                            new TagSummary { CategoryKey = "region", Value = "us-east" }
                        };

            // Scope: environment:* (any) AND department:IT (specific)
            var scopedTags = new List<TagScope>
                        {
                            new TagScope { CategoryKey = "environment", Value = null }, // Any value
                            new TagScope { CategoryKey = "department", Value = "IT" } // Specific value
                        };

            var result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: true);
            Assert.IsTrue(result, "Should match when resource has any environment tag and department:IT");

            // Change department to Finance - should NOT match
            resourceTags[1] = new TagSummary { CategoryKey = "department", Value = "Finance" };
            result = ResourceAccess.IsResourceTagScopeMatch(resourceTags, scopedTags, requireAll: true);
            Assert.IsFalse(result, "Should NOT match when department doesn't match specific value");
        }

        [TestMethod]
        [Description("System context evaluates target principal access instead of auto-allowing")]
        public async Task TestSystemContext_EvaluatesTargetPrincipalScopedAccess()
        {
            var store = new MemoryObjectStore();
            var access = new AccessControl(null, store);
            var adminId = TestSecurityPrincipals.Admin.Id;

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.Admin, bypassIntegrityCheck: true);
            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            var managedAcmeAction = Policies.GetStandardResourceActions().Find(r => r.Id == StandardResourceActions.ManagedAcmePerformOrder);
            await access.AddResourceAction(adminId, managedAcmeAction, bypassIntegrityCheck: true);

            var policy = Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.ManagedAcmeConsumer);
            await access.AddResourcePolicy(adminId, policy, bypassIntegrityCheck: true);

            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedAcmeConsumer.Id);
            await access.AddRole(adminId, role, bypassIntegrityCheck: true);

            var scopedAssignedRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedAcmeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ScopedTags =
                [
                    new TagScope { CategoryKey = "environment", Value = "production" }
                ]
            };

            await access.AddAssignedRole(adminId, scopedAssignedRole, bypassIntegrityCheck: true);

            var actionCheck = new AccessCheck
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                ResourceType = ResourceTypes.ManagedAcme,
                ResourceActionId = StandardResourceActions.ManagedAcmePerformOrder,
                ScopedAssignedRoles = [scopedAssignedRole.Id]
            };

            // System context must evaluate the target principal (not blanket allow / not fail role reads).
            Assert.IsTrue(await access.IsSecurityPrincipalAuthorised(actionCheck));

            var scope = await access.EvaluateAccessScope(actionCheck);
            Assert.IsTrue(scope.HasAccess);
            Assert.IsFalse(scope.IsUnrestricted);
            Assert.HasCount(1, scope.AuthorizingRoles);
            Assert.AreEqual(scopedAssignedRole.Id, scope.AuthorizingRoles[0].Id);

            Assert.IsTrue(access.IsResourceInScope(scope, [new TagSummary { CategoryKey = "environment", Value = "production" }]));
            Assert.IsFalse(access.IsResourceInScope(scope, [new TagSummary { CategoryKey = "environment", Value = "development" }]));
            Assert.IsFalse(access.IsResourceInScope(scope, Array.Empty<TagSummary>()));

            scope.AllowUnscopedResources = true;
            Assert.IsTrue(access.IsResourceInScope(scope, Array.Empty<TagSummary>()));

            // Wrong scoped assigned role id should deny
            actionCheck.ScopedAssignedRoles = [Guid.NewGuid().ToString()];
            Assert.IsFalse(await access.IsSecurityPrincipalAuthorised(actionCheck));
        }

        [TestMethod]
        [Description("System context can read role status used by internal service evaluation")]
        public async Task TestSystemContext_CanReadRoleStatus()
        {
            var store = new MemoryObjectStore();
            var access = new AccessControl(null, store);
            var adminId = TestSecurityPrincipals.Admin.Id;

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.Admin, bypassIntegrityCheck: true);
            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            var role = Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedAcmeConsumer.Id);
            await access.AddRole(adminId, role, bypassIntegrityCheck: true);

            var assigned = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedAcmeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(adminId, assigned, bypassIntegrityCheck: true);

            var status = await access.GetSecurityPrincipalRoleStatus(StandardSecurityPrincipals.System, TestSecurityPrincipals.DevopsUser.Id);
            Assert.IsNotNull(status);
            Assert.IsTrue(status.AssignedRoles.Any(r => r.Id == assigned.Id));
        }

        #endregion

        #region Security Principal And Role Assignment Integrity

        /// <summary>
        /// Set up the admin principal holding the administrator role, so operations gated on it can be exercised.
        /// </summary>
        private async Task<string> SetupAdminPrincipal()
        {
            var adminId = TestSecurityPrincipals.Admin.Id;

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.Admin, bypassIntegrityCheck: true);
            await access.AddAssignedRole(adminId, new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.Administrator.Id,
                SecurityPrincipalId = adminId
            }, bypassIntegrityCheck: true);

            return adminId;
        }

        [TestMethod]
        public async Task TestDeleteSecurityPrincipalRefusesABuiltInPrincipal()
        {
            var adminId = await SetupAdminPrincipal();

            var builtIn = new SecurityPrincipal
            {
                Id = "builtin_sp_01",
                Username = "builtin_service",
                PrincipalType = SecurityPrincipalType.Application,
                Provider = StandardIdentityProviders.INTERNAL,
                IsBuiltIn = true
            };

            Assert.IsTrue((await access.AddSecurityPrincipal(adminId, builtIn, bypassIntegrityCheck: true)).IsSuccess);

            Assert.IsFalse(await access.DeleteSecurityPrincipal(adminId, builtIn.Id), "a built-in security principal should not be deletable");
            Assert.IsNotNull(await access.GetSecurityPrincipal(adminId, builtIn.Id), "the built-in principal should still be in the store");
        }

        [TestMethod]
        public async Task TestDeleteSecurityPrincipalRejectsAnUnknownId()
        {
            var adminId = await SetupAdminPrincipal();

            Assert.IsFalse(
                await access.DeleteSecurityPrincipal(adminId, "no_such_principal"),
                "deleting a security principal which is not there should fail rather than throw");
        }

        [TestMethod]
        public async Task TestUpdateSecurityPrincipalChangesTheUsername()
        {
            var adminId = await SetupAdminPrincipal();

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            var update = TestSecurityPrincipals.DevopsUser;
            update.Username = "devops_renamed";

            Assert.IsTrue((await access.UpdateSecurityPrincipal(adminId, update)).IsSuccess);
            Assert.AreEqual("devops_renamed", (await access.GetSecurityPrincipal(adminId, update.Id)).Username);
        }

        /// <summary>
        /// Password sign in looks a user up by username, so a second principal with the same one would break it for both.
        /// </summary>
        [TestMethod]
        public async Task TestUpdateSecurityPrincipalRefusesAUsernameInUse()
        {
            var adminId = await SetupAdminPrincipal();

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            var update = TestSecurityPrincipals.DevopsUser;
            update.Username = TestSecurityPrincipals.Admin.Username.ToUpperInvariant();

            var result = await access.UpdateSecurityPrincipal(adminId, update);

            Assert.IsFalse(result.IsSuccess);
            Assert.Contains("already in use", result.Message, "the reason should be reported to the caller");
            Assert.AreEqual(TestSecurityPrincipals.DevopsUser.Username, (await access.GetSecurityPrincipal(adminId, update.Id)).Username);
        }

        /// <summary>
        /// Adding a principal is held to the same rule as updating one, so a second user cannot be given a username in use
        /// </summary>
        [TestMethod]
        public async Task TestAddSecurityPrincipalRefusesAUsernameInUse()
        {
            var adminId = await SetupAdminPrincipal();

            var duplicate = TestSecurityPrincipals.DevopsUser;
            duplicate.Username = " " + TestSecurityPrincipals.Admin.Username.ToUpperInvariant();

            var result = await access.AddSecurityPrincipal(adminId, duplicate, bypassIntegrityCheck: true);

            Assert.IsFalse(result.IsSuccess);
            Assert.Contains("already in use", result.Message, "the reason should be reported to the caller");
            Assert.IsNull(await access.GetSecurityPrincipal(adminId, duplicate.Id));

            Assert.IsTrue((await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true)).IsSuccess, "A username not in use is accepted.");
        }

        /// <summary>
        /// The hub refreshes the details of a user it added via OIDC when they sign in, using the system context.
        /// That does not extend to other principals.
        /// </summary>
        [TestMethod]
        public async Task TestUpdateSecurityPrincipalAsSystemIsLimitedToExternalUsers()
        {
            var adminId = await SetupAdminPrincipal();
            var system = StandardSecurityPrincipals.System;

            var oidcUser = new SecurityPrincipal
            {
                Id = "oidc_user_01",
                Username = "provider_01:subject_01",
                ExternalIdentifier = "provider_01:subject_01",
                Provider = "provider_01",
                PrincipalType = SecurityPrincipalType.User
            };

            Assert.IsTrue((await access.AddSecurityPrincipal(system, oidcUser)).IsSuccess, "test setup should succeed");

            oidcUser.Username = "user@example.com";
            Assert.IsTrue((await access.UpdateSecurityPrincipal(system, oidcUser)).IsSuccess);
            Assert.AreEqual("user@example.com", (await access.GetSecurityPrincipal(adminId, oidcUser.Id)).Username);

            var admin = TestSecurityPrincipals.Admin;
            admin.Username = "admin_renamed";
            Assert.IsFalse((await access.UpdateSecurityPrincipal(system, admin)).IsSuccess);
            Assert.AreEqual(TestSecurityPrincipals.Admin.Username, (await access.GetSecurityPrincipal(adminId, admin.Id)).Username);
        }

        /// <summary>
        /// Setting the scope of a role a principal already holds has to land on the existing assignment. The
        /// assignment id is what an access token is scoped by, so it must survive, and the change must not be
        /// dropped while the call still reports success.
        /// </summary>
        [TestMethod]
        public async Task TestUpdateAssignedRolesAppliesAScopeChangeToTheExistingAssignment()
        {
            var adminId = await SetupAdminPrincipal();

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);
            await access.AddRole(adminId, Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.ManagedChallengeConsumer.Id), bypassIntegrityCheck: true);

            var assignment = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(adminId, assignment, bypassIntegrityCheck: true);

            // a caller which sends only the add, carrying its own id, as the API allows
            Assert.IsTrue(await access.UpdateAssignedRoles(adminId, new SecurityPrincipalAssignedRoleUpdate
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                AddedAssignedRoles = [
                    new AssignedRole
                    {
                        Id = Guid.NewGuid().ToString(),
                        RoleId = StandardRoles.ManagedChallengeConsumer.Id,
                        SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                        ScopedTags = [new TagScope { CategoryKey = "environment", Value = "production" }]
                    }
                ],
                RemovedAssignedRoles = []
            }));

            var stored = (await access.GetAssignedRoles(adminId, TestSecurityPrincipals.DevopsUser.Id))
                .Single(a => a.RoleId == StandardRoles.ManagedChallengeConsumer.Id);

            Assert.AreEqual(assignment.Id, stored.Id, "the existing assignment id must be kept, an access token is scoped by it");
            Assert.HasCount(1, stored.ScopedTags, "the tag scope change should be applied rather than silently discarded");
            Assert.AreEqual("production", stored.ScopedTags[0].Value);
        }

        /// <summary>
        /// Administration is authorized by holding the Administrator role, so a tag scope or domain restriction on
        /// that assignment would read as limiting the principal while limiting nothing. It is refused.
        /// </summary>
        [TestMethod]
        public async Task TestUpdateAssignedRolesRefusesARestrictedAdministratorAssignment()
        {
            var adminId = await SetupAdminPrincipal();

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            Assert.IsFalse(await access.UpdateAssignedRoles(adminId, new SecurityPrincipalAssignedRoleUpdate
            {
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                AddedAssignedRoles = [
                    new AssignedRole
                    {
                        Id = Guid.NewGuid().ToString(),
                        RoleId = StandardRoles.Administrator.Id,
                        SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                        ScopedTags = [new TagScope { CategoryKey = "environment", Value = "production" }]
                    }
                ],
                RemovedAssignedRoles = []
            }));

            Assert.IsFalse(await access.IsPrincipalInRole(TestSecurityPrincipals.DevopsUser.Id, StandardRoles.Administrator.Id));
        }

        /// <summary>
        /// A resource is reached through a single role assignment: its tags and its identifiers must both be
        /// permitted by the same one. One assignment's tag scope must not be combined with another's domains.
        /// </summary>
        [TestMethod]
        public async Task TestIsSecurityPrincipalAuthorisedPairsTagsAndDomainsWithinOneAssignment()
        {
            await AccessControlConfig.UpdateStandardAccessConfig(access);

            const string principalId = "sp-paired";

            AssignedRole Assignment(string environment, string domain) => new()
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.CertificateConsumer.Id,
                SecurityPrincipalId = principalId,
                ScopedTags = [new TagScope { CategoryKey = "environment", Value = environment }],
                IncludedResources = [new Resource { ResourceType = ResourceTypes.Domain, Identifier = domain }]
            };

            await access.AddAssignedRole(contextUserId, Assignment("production", "*.a.example.com"), bypassIntegrityCheck: true);
            await access.AddAssignedRole(contextUserId, Assignment("development", "*.b.example.com"), bypassIntegrityCheck: true);

            Task<bool> CanDownload(string environment, string identifier) => access.IsSecurityPrincipalAuthorised(new AccessCheck
            {
                SecurityPrincipalId = principalId,
                ResourceType = ResourceTypes.Certificate,
                ResourceActionId = StandardResourceActions.CertificateDownload,
                ResourceTags = [new TagSummary { CategoryKey = "environment", Value = environment }],
                ResourceIdentifiers = [identifier]
            });

            Assert.IsTrue(await CanDownload("production", "www.a.example.com"));
            Assert.IsTrue(await CanDownload("development", "www.b.example.com"));
            Assert.IsFalse(await CanDownload("production", "www.b.example.com"), "production is only reached through the assignment restricted to a.example.com");
            Assert.IsFalse(await CanDownload("development", "www.a.example.com"), "development is only reached through the assignment restricted to b.example.com");
        }

        /// <summary>
        /// Role status is a read of stored config, which an import can leave holding a policy with no action list.
        /// </summary>
        [TestMethod]
        public async Task TestGetSecurityPrincipalRoleStatusToleratesAPolicyWithNoActions()
        {
            var adminId = await SetupAdminPrincipal();

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            await access.AddResourceAction(adminId, Policies.GetStandardResourceActions().Find(a => a.Id == StandardResourceActions.ManagedChallengeRequest), bypassIntegrityCheck: true);

            _ = await access.AddResourcePolicy(adminId, new ResourcePolicy
            {
                Id = "policy_with_no_actions",
                Title = "Policy with no actions",
                SecurityPermissionType = SecurityPermissionType.ALLOW,
                ResourceActions = null
            }, bypassIntegrityCheck: true);

            await access.AddRole(adminId, new Role("legacy_role", "Legacy Role", "Left over from a previous version", ["policy_with_no_actions"]), bypassIntegrityCheck: true);

            await access.AddAssignedRole(adminId, new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = "legacy_role",
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            }, bypassIntegrityCheck: true);

            var status = await access.GetSecurityPrincipalRoleStatus(adminId, TestSecurityPrincipals.DevopsUser.Id);

            Assert.IsNotNull(status, "role status should be returned rather than failing on a policy with no action list");
            Assert.IsEmpty(status.Action, "a policy with no actions should contribute none");
        }

        /// <summary>
        /// Resolving an access token is authentication: it asks whether the token is valid, not what its principal
        /// may do. It has to succeed for a role which grants no general access, otherwise holding one particular
        /// action becomes an invisible prerequisite for using an API token at all.
        /// </summary>
        [TestMethod]
        public async Task TestResolveAccessTokenAuthenticatesWithoutAuthorizingAnAction()
        {
            var adminId = await SetupAdminPrincipal();

            await access.AddSecurityPrincipal(adminId, TestSecurityPrincipals.DevopsUser, bypassIntegrityCheck: true);

            foreach (var action in Policies.GetStandardResourceActions().FindAll(a => a.ResourceType == ResourceTypes.Certificate))
            {
                Assert.IsTrue(await access.AddResourceAction(adminId, action, bypassIntegrityCheck: true), "test setup should succeed");
            }

            _ = await access.AddResourcePolicy(adminId, Policies.GetStandardPolicies().Find(p => p.Id == StandardPolicies.CertificateConsumer), bypassIntegrityCheck: true);
            await access.AddRole(adminId, Policies.GetStandardRoles().Find(r => r.Id == StandardRoles.CertificateConsumer.Id), bypassIntegrityCheck: true);

            var assignment = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.CertificateConsumer.Id,
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id
            };

            await access.AddAssignedRole(adminId, assignment, bypassIntegrityCheck: true);

            var token = new AccessToken
            {
                ClientId = "consumer_client_01",
                Secret = Guid.NewGuid().ToString(),
                TokenType = AccessTokenTypes.Simple
            };

            Assert.IsTrue(await access.AddAssignedAccessToken(adminId, new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                SecurityPrincipalId = TestSecurityPrincipals.DevopsUser.Id,
                Title = "Certificate consumer integration",
                AccessTokens = [token],
                ScopedAssignedRoles = [assignment.Id]
            }));

            var resolved = await access.ResolveAccessToken(token);

            Assert.IsTrue(resolved.IsSuccess, "a valid token should resolve whatever its roles happen to grant");

            var tokenContext = resolved.Result as AccessTokenAuthorizationContext;
            Assert.IsNotNull(tokenContext);
            Assert.AreEqual(TestSecurityPrincipals.DevopsUser.Id, tokenContext.SecurityPrincipalId);
            CollectionAssert.AreEquivalent(new[] { assignment.Id }, tokenContext.ScopedAssignedRoles);

            // the role's own action is authorized
            Assert.IsTrue(
                (await access.IsAccessTokenAuthorised(token, new AccessCheck(null, ResourceTypes.Certificate, StandardResourceActions.CertificateDownload))).IsSuccess);

            // but resolving the token did not by itself grant anything else
            Assert.IsFalse(
                (await access.IsAccessTokenAuthorised(token, new AccessCheck(null, ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalCheckAccess))).IsSuccess,
                "authenticating a token must not authorize an action the principal's roles do not grant");
        }

        [TestMethod]
        public async Task TestResolveAccessTokenRejectsAnUnknownToken()
        {
            var adminId = await SetupAdminPrincipal();

            var resolved = await access.ResolveAccessToken(new AccessToken { ClientId = "nobody", Secret = "wrong" });

            Assert.IsFalse(resolved.IsSuccess, "an unknown token should not authenticate");
        }

        #endregion
    }
}
