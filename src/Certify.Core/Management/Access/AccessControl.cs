using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Certify.Models.Config;
using Certify.Models.Hub;
using Certify.Models.Providers;
using Certify.Providers;

namespace Certify.Core.Management.Access
{

    public class AccessControl : IAccessControl
    {
        private IConfigurationStore _store;
        private ILog _log;

        public AccessControl(ILog log, IConfigurationStore store)
        {
            _store = store;
            _log = log;
        }

        public async Task AuditWarning(string template, params object[] propertyvalues)
        {
            _log?.Warning(template, propertyvalues);
            await Task.CompletedTask;
        }

        public async Task AuditError(string template, params object[] propertyvalues)
        {
            _log?.Error(template, propertyvalues);
            await Task.CompletedTask;
        }

        public async Task AuditInformation(string template, params object[] propertyvalues)
        {
            _log?.Information(template, propertyvalues);
            await Task.CompletedTask;
        }

        /// <summary>
        /// Check if the system has been initialized with a security principal
        /// </summary>
        /// <returns></returns>
        public async Task<bool> IsInitialized()
        {
            var list = await GetSecurityPrincipals(StandardSecurityPrincipals.System);
            if (list.Count != 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        public async Task<List<Role>> GetRoles(string contextUserId)
        {
            return await _store.GetItems<Role>(nameof(Role));
        }

        public async Task<List<ResourcePolicy>> GetResourcePolicies(string contextUserId)
        {
            return await _store.GetItems<ResourcePolicy>(nameof(ResourcePolicy));
        }

        public async Task<List<ResourceAction>> GetResourceActions(string contextUserId)
        {
            return await _store.GetItems<ResourceAction>(nameof(ResourceAction));
        }

        public async Task<List<SecurityPrincipal>> GetSecurityPrincipals(string contextUserId, bool includePassword = false)
        {
            var results = await _store.GetItems<SecurityPrincipal>(nameof(SecurityPrincipal));

            if (!includePassword)
            {
                // remove password hash from results
                results.ForEach(sp => sp.Password = null);
            }

            return results;
        }

        public async Task<ActionResult> AddSecurityPrincipal(string contextUserId, SecurityPrincipal principal, bool bypassIntegrityCheck = false)
        {
            if (contextUserId == StandardSecurityPrincipals.System && !string.IsNullOrEmpty(principal.ExternalIdentifier))
            {
                // special case for auto added users via OIDC
                bypassIntegrityCheck = true;
            }

            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to use AddSecurityPrincipal [{principalId}] without being in required role.", contextUserId, principal?.Id);
                return new ActionResult("Not authorized to add security principals.", false);
            }

            // adding is an upsert in the store, so this check is all that stops an existing principal being replaced
            var existing = await _store.Get<SecurityPrincipal>(nameof(SecurityPrincipal), principal.Id);
            if (existing != null)
            {
                await AuditWarning("User {contextUserId} attempted to use AddSecurityPrincipal [{principalId}] which already exists.", contextUserId, principal?.Id);
                return new ActionResult("A security principal with this id already exists.", false);
            }

            var username = principal.Username?.Trim();
            if (!string.IsNullOrEmpty(username) && await IsUsernameInUse(username, exceptPrincipalId: null))
            {
                await AuditWarning("User {contextUserId} attempted to use AddSecurityPrincipal [{principalId}] with username {username} which is already in use.", contextUserId, principal.Id, username);
                return new ActionResult($"The username '{username}' is already in use.", false);
            }

            if (!string.IsNullOrWhiteSpace(principal.Password))
            {
                // a caller supplied password has to meet the minimum length
                if (principal.Password.Length < MinimumPasswordLength)
                {
                    await AuditWarning("User {contextUserId} attempted to use AddSecurityPrincipal [{principalId}] with a password shorter than the minimum length.", contextUserId, principal?.Id);
                    return new ActionResult($"The password must be at least {MinimumPasswordLength} characters.", false);
                }

                principal.Password = HashPassword(principal.Password);
            }
            else
            {
                // no password was supplied, which is the normal case for managed instance and other automated
                // principals. They are given a generated password rather than being rejected, as they never
                // authenticate with one.
                principal.Password = HashPassword(Guid.NewGuid().ToString());
            }

            principal.AvatarUrl = GetAvatarUrlForPrincipal(principal);

            await _store.Add<SecurityPrincipal>(nameof(SecurityPrincipal), principal);

            await AuditInformation("User {contextUserId} added security principal [{principalId}] {username}", contextUserId, principal?.Id, principal?.Username);
            return new ActionResult("Added", true);
        }

        public string GetAvatarUrlForPrincipal(SecurityPrincipal principal)
        {
            return string.IsNullOrWhiteSpace(principal.Email) ? "https://gravatar.com/avatar/00000000000000000000000000000000" : $"https://gravatar.com/avatar/{GetSHA256Hash(principal.Email.Trim().ToLower())}";
        }

        public async Task<ActionResult> UpdateSecurityPrincipal(string contextUserId, SecurityPrincipal principal)
        {
            // special case for the hub refreshing the details of a user auto added via OIDC when they sign in
            var isExternalUserRefresh = contextUserId == StandardSecurityPrincipals.System
                && await GetSecurityPrincipal(contextUserId, principal.Id) is { PrincipalType: SecurityPrincipalType.User } existing
                && !string.IsNullOrEmpty(existing.ExternalIdentifier);

            if (!isExternalUserRefresh && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to use UpdateSecurityPrincipal [{principalId}] without being in required role.", contextUserId, principal?.Id);
                return new ActionResult("Not authorized to update security principals.", false);
            }

            try
            {
                var updateSp = await _store.Get<SecurityPrincipal>(nameof(SecurityPrincipal), principal.Id);

                var username = principal.Username?.Trim();
                if (!string.IsNullOrEmpty(username) && username != updateSp.Username)
                {
                    if (await IsUsernameInUse(username, exceptPrincipalId: updateSp.Id))
                    {
                        await AuditWarning("User {contextUserId} attempted to use UpdateSecurityPrincipal [{principalId}] with username {username} which is already in use.", contextUserId, principal.Id, username);
                        return new ActionResult($"The username '{username}' is already in use.", false);
                    }

                    updateSp.Username = username;
                }

                // an OIDC sign in refreshes a user's details as the system and has no say in whether they are disabled
                if (!isExternalUserRefresh && principal.IsDisabled != updateSp.IsDisabled)
                {
                    if (principal.IsDisabled && updateSp.Id == contextUserId)
                    {
                        await AuditWarning("User {contextUserId} tried to disable themselves.", contextUserId);
                        return new ActionResult("You cannot disable your own account.", false);
                    }

                    if (principal.IsDisabled && updateSp.Id == AccessControlConfig.ManagedInstanceSecurityPrincipalId)
                    {
                        await AuditWarning("User {contextUserId} tried to disable the built-in managed instance security principal [{principalId}].", contextUserId, updateSp.Id);
                        return new ActionResult("The built-in managed instance service principal cannot be disabled, the hub uses it to connect its own instance.", false);
                    }

                    updateSp.IsDisabled = principal.IsDisabled;

                    await AuditInformation("User {contextUserId} {change} security principal [{principalId}] {principalUsername}", contextUserId, principal.IsDisabled ? "disabled" : "enabled", updateSp.Id, updateSp.Username);
                }

                updateSp.Email = principal.Email;
                updateSp.Description = principal.Description;
                updateSp.Title = principal.Title;

                updateSp.AvatarUrl = GetAvatarUrlForPrincipal(principal);

                await _store.Update<SecurityPrincipal>(nameof(SecurityPrincipal), updateSp);
            }
            catch
            {
                await AuditWarning("User {contextUserId} attempted to use UpdateSecurityPrincipal [{principalId}], but was not successful", contextUserId, principal?.Id);
                return new ActionResult("Failed to update security principal.", false);
            }

            await AuditInformation("User {contextUserId} updated security principal [{principalId}] {principalUsername}", contextUserId, principal?.Id, principal?.Username);
            return new ActionResult("Updated", true);
        }

        /// <summary>
        /// delete a single security principal
        /// </summary>
        /// <param name="contextUserId"></param>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<bool> DeleteSecurityPrincipal(string contextUserId, string id, bool allowSelfDelete = false)
        {
            if (!await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to use DeleteSecurityPrincipal [{id}] without being in required role.", contextUserId, id);
                return false;
            }

            if (!allowSelfDelete && id == contextUserId)
            {
                await AuditWarning("User {contextUserId} tried to delete themselves.", contextUserId);
                return false;
            }

            var existing = await GetSecurityPrincipal(contextUserId, id);

            if (existing == null)
            {
                await AuditWarning("User {contextUserId} attempted to delete security principal [{id}] which does not exist.", contextUserId, id);
                return false;
            }

            // Built-in principals are part of the system's own configuration rather than ordinary accounts: the
            // managed instance principal owns the hub joining token. The check which used to be here could never be
            // true, because the self-delete case it repeated has already returned above, so a built-in principal was
            // in practice deletable.
            if (existing.IsBuiltIn)
            {
                await AuditWarning("User {contextUserId} tried to delete built-in security principal [{id}].", contextUserId, id);
                return false;
            }

            var deleted = await _store.Delete<SecurityPrincipal>(nameof(SecurityPrincipal), id);

            if (deleted != true)
            {
                await AuditWarning("User {contextUserId} attempted to delete security principal [{id}] {existingUsername}, but was not successful", contextUserId, id, existing?.Username);
                return false;
            }

            var assignedRoles = await GetAssignedRoles(contextUserId, id);
            foreach (var a in assignedRoles)
            {
                await _store.Delete<AssignedRole>(nameof(AssignedRole), a.Id);
            }

            await AuditInformation("User {contextUserId} deleted security principal [{id}] {existingUsername}", contextUserId, id, existing?.Username);

            return true;
        }

        public async Task<SecurityPrincipal> GetSecurityPrincipal(string contextUserId, string id, bool includePassword = false)
        {
            // a failed read is thrown rather than returned as null, which callers take to mean there is no such principal
            var result = await _store.Get<SecurityPrincipal>(nameof(SecurityPrincipal), id);

            if (!includePassword && result != null)
            {
                result.Password = null;
            }

            return result;
        }

        /// <summary>
        /// A disabled principal keeps its roles and access tokens but is refused everything until it is enabled again
        /// </summary>
        private async Task<bool> IsPrincipalDisabled(string securityPrincipalId)
        {
            if (string.IsNullOrWhiteSpace(securityPrincipalId))
            {
                return false;
            }

            var principal = await _store.Get<SecurityPrincipal>(nameof(SecurityPrincipal), securityPrincipalId);

            return principal?.IsDisabled == true;
        }

        public async Task<SecurityPrincipal> GetSecurityPrincipalByUsername(string contextUserId, string username, bool includePassword = false)
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                return default;
            }

            var list = await GetSecurityPrincipals(contextUserId, includePassword);

            var result = list?.SingleOrDefault(sp => sp.Username?.ToLowerInvariant() == username.ToLowerInvariant());

            if (!includePassword && result != null)
            {
                result.Password = null;
            }

            return result;
        }

        /// <summary>
        /// Check if a security principal has access to the given resource action.
        /// System context may evaluate another principal's access but does not auto-allow.
        /// </summary>
        public async Task<bool> IsSecurityPrincipalAuthorised(AccessCheck check)
        {
            if (!IsEvaluableAccessCheck(check))
            {
                return false;
            }

            var scope = await EvaluateAccessScopeInternal(check);

            // Action-level checks without concrete resource tags succeed when any authorizing role grants the action,
            // including tag-scoped roles. A check naming a resource's tags, domain or identifiers is answered per
            // authorizing role, so the tags and the domains are both satisfied by the same role assignment.
            IEnumerable<string?>? identifiers = check.ResourceType == ResourceTypes.Domain
                ? new[] { check.Identifier }
                : check.ResourceIdentifiers;

            return ResourceAccess.IsResourcePermitted(scope, check.ResourceTags, identifiers, check.ResourceType, check.Identifier);
        }

        /// <summary>
        /// Evaluate authorizing roles and unrestricted/scoped state for a principal and action.
        /// </summary>
        public async Task<ResourceAccessScope> EvaluateAccessScope(AccessCheck check)
        {
            if (!IsEvaluableAccessCheck(check))
            {
                return new ResourceAccessScope
                {
                    AllowUnscopedResources = check?.AllowUnscopedResources == true
                };
            }

            return await EvaluateAccessScopeInternal(check);
        }

        /// <summary>
        /// True when a concrete resource (via tags) is within the resolved access scope.
        /// </summary>
        public bool IsResourceInScope(ResourceAccessScope scope, IEnumerable<TagSummary>? resourceTags)
            => ResourceAccess.IsResourceInScope(scope, resourceTags);

        /// <summary>
        /// Whether a check names both a principal and an action, and so can be answered at all. An incomplete check
        /// is refused rather than evaluated, because an empty principal or action would otherwise match nothing and
        /// read as a legitimate denial.
        ///
        /// This used to be called CanEvaluateAccessCheck and took the acting principal, which it ignored - the name
        /// said it was an authorization gate when it was a well-formedness test.
        /// </summary>
        private static bool IsEvaluableAccessCheck(AccessCheck? check)
        {
            return check != null
                && !string.IsNullOrWhiteSpace(check.SecurityPrincipalId)
                && !string.IsNullOrWhiteSpace(check.ResourceActionId);
        }

        private async Task<bool> CanReadPrincipalAccess(string contextUserId, string principalId)
        {
            if (string.IsNullOrWhiteSpace(principalId))
            {
                return false;
            }

            if (contextUserId == StandardSecurityPrincipals.System)
            {
                return true;
            }

            if (contextUserId == principalId)
            {
                // a disabled principal still holding a sign in is refused its own roles as well, which is what the
                // API layer reads to decide whether a caller is an administrator
                return !await IsPrincipalDisabled(principalId);
            }

            return await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id);
        }

        private async Task<ResourceAccessScope> EvaluateAccessScopeInternal(AccessCheck check)
        {
            var result = new ResourceAccessScope
            {
                AllowUnscopedResources = check.AllowUnscopedResources
            };

            if (await IsPrincipalDisabled(check.SecurityPrincipalId))
            {
                return result;
            }

            // TODO: cache results for performance based on last update of access control config, which will be largely static

            var allAssignedRoles = await _store.GetItems<AssignedRole>(nameof(AssignedRole));
            var allRoles = await _store.GetItems<Role>(nameof(Role));
            var allPolicies = await _store.GetItems<ResourcePolicy>(nameof(ResourcePolicy));

            // if scoped AssignedRole.ID (not just the roleID) specified (access token check etc), reduce scope of assigned roles to check
            var spAssignedRoles = ResourceAccess.FilterToScopedAssignments(
                allAssignedRoles.Where(a => a.SecurityPrincipalId == check.SecurityPrincipalId),
                check.ScopedAssignedRoles);

            var spAssignedRoleDefinitions = allRoles.Where(r => spAssignedRoles.Any(t => t.RoleId == r.Id)).ToList();

            var roleDefinitionsGrantingAction = spAssignedRoleDefinitions
                .Where(r => r.Policies != null && r.Policies.Any(policyId =>
                    allPolicies.Any(p => p.Id == policyId
                        && p.ResourceActions != null
                        && p.ResourceActions.Contains(check.ResourceActionId))))
                .ToList();

            var authorizingRoles = spAssignedRoles
                .Where(a => roleDefinitionsGrantingAction.Any(r => r.Id == a.RoleId))
                .ToList();

            result.AuthorizingRoles = authorizingRoles;
            result.HasAccess = authorizingRoles.Count > 0;
            result.IsUnrestricted = authorizingRoles.Any(a => a.ScopedTags == null || a.ScopedTags.Count == 0);

            return result;
        }

        /// <summary>
        /// The assigned role ids a token is scoped to which are not currently assigned to the token's security
        /// principal. An empty result means the token's scope resolves, including when the token is unscoped.
        /// </summary>
        private async Task<List<string>> GetStaleScopedAssignedRoles(string securityPrincipalId, ICollection<string>? scopedAssignedRoles)
        {
            if (!(scopedAssignedRoles?.Count > 0))
            {
                return [];
            }

            var assignedRoles = await _store.GetItems<AssignedRole>(nameof(AssignedRole));

            var principalAssignmentIds = assignedRoles
                .Where(a => a.SecurityPrincipalId == securityPrincipalId)
                .Select(a => a.Id)
                .ToList();

            // must match how EvaluateAccessScopeInternal filters, otherwise a token could be reported as stale
            // while still authorizing, or the reverse
            return scopedAssignedRoles
                .Where(id => !principalAssignmentIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Resolve an access token to the security principal and role scope it authenticates as, without deciding
        /// whether that principal may perform any particular action.
        ///
        /// This is authentication: the token exists, has not expired or been revoked, and its role scope still
        /// resolves to assignments the principal holds. What the resulting principal may then do is a separate
        /// question, answered per operation by the caller, because a token's roles vary by what it is for.
        /// </summary>
        public async Task<ActionResult<AccessTokenAuthorizationContext>> ResolveAccessToken(AccessToken accessToken)
        {
            // resolve security principal from access token

            var assignedTokens = await _store.GetItems<AssignedAccessToken>(nameof(AssignedAccessToken));

            // check if a non-expired/non-revoked access token exists matching the given client ID
            var knownAssignedToken = assignedTokens.SingleOrDefault(t => t.AccessTokens.Any(a => a.ClientId == accessToken.ClientId && IsMatchingSecret(a.Secret, accessToken.Secret) && a.DateRevoked == null && (a.DateExpiry == null || a.DateExpiry >= DateTimeOffset.UtcNow)));

            if (knownAssignedToken == null)
            {
                return new ActionResult<AccessTokenAuthorizationContext>("Access token unknown, expired or revoked.", false);
            }

            if (await IsPrincipalDisabled(knownAssignedToken.SecurityPrincipalId))
            {
                await AuditWarning("Access token presented for disabled security principal [{securityPrincipalId}].", knownAssignedToken.SecurityPrincipalId);
                return new ActionResult<AccessTokenAuthorizationContext>("Access token belongs to a disabled security principal.", false);
            }

            // A token is scoped to AssignedRole ids, not role ids, so removing and re-assigning a role leaves the
            // token pointing at an assignment which no longer exists. The scope filter then reduces the principal's
            // roles to an empty set and every check fails, which is otherwise indistinguishable from the role never
            // having been assigned. Report it instead, as the token has to be re-scoped to the current assignment.
            var staleScopedAssignedRoles = await GetStaleScopedAssignedRoles(knownAssignedToken.SecurityPrincipalId, knownAssignedToken.ScopedAssignedRoles);

            if (staleScopedAssignedRoles.Count > 0)
            {
                await AuditWarning(
                    "Access token for principal [{securityPrincipalId}] is scoped to role assignment(s) which no longer exist: {staleAssignedRoles}",
                    knownAssignedToken.SecurityPrincipalId,
                    string.Join(", ", staleScopedAssignedRoles));

                if (staleScopedAssignedRoles.Count == knownAssignedToken.ScopedAssignedRoles.Count)
                {
                    return new ActionResult<AccessTokenAuthorizationContext>(
                        $"Access token is scoped to role assignment(s) which no longer exist ({string.Join(", ", staleScopedAssignedRoles)}), so it grants no access. "
                        + "Re-assigning a role creates a new role assignment, so the token needs to be scoped to the current assignment for this security principal.",
                        false);
                }
            }

            return new ActionResult<AccessTokenAuthorizationContext>("OK", true)
            {
                Result = new AccessTokenAuthorizationContext
                {
                    SecurityPrincipalId = knownAssignedToken.SecurityPrincipalId,
                    ScopedAssignedRoles = knownAssignedToken.ScopedAssignedRoles ?? []
                }
            };
        }

        public async Task<ActionResult<AccessTokenAuthorizationContext>> IsAccessTokenAuthorised(AccessToken accessToken, AccessCheck check)
        {
            var resolved = await ResolveAccessToken(accessToken);

            if (!resolved.IsSuccess || resolved.Result == null)
            {
                return resolved;
            }

            var tokenContext = resolved.Result;

            // check related principal has access

            var scopedCheck = new AccessCheck
            {
                SecurityPrincipalId = tokenContext.SecurityPrincipalId,
                ResourceActionId = check.ResourceActionId,
                Identifier = check.Identifier,
                ResourceType = check.ResourceType,
                ScopedAssignedRoles = tokenContext.ScopedAssignedRoles,
                ResourceTags = check.ResourceTags // Pass resource tags for tag-based access control
            };

            var isAuthorised = await IsSecurityPrincipalAuthorised(scopedCheck);

            if (isAuthorised)
            {
                // TODO: check token scope restrictions
                return resolved;
            }
            else
            {
                return new ActionResult<AccessTokenAuthorizationContext>("Access token not authorized or invalid for action, resource or identifier", false);
            }
        }

        /// <summary>
        /// Check security principal is in a given role at the system level
        /// </summary>
        /// <param name="contextUserId"></param>
        /// <param name="id"></param>
        /// <param name="roleId"></param>
        /// <returns></returns>
        public async Task<bool> IsPrincipalInRole(string securityPrincipalId, string roleId)
        {
            var assignedRoles = await _store.GetItems<AssignedRole>(nameof(AssignedRole));

            if (!assignedRoles.Any(a => a.RoleId == roleId && a.SecurityPrincipalId == securityPrincipalId))
            {
                return false;
            }

            // the role stays assigned while a principal is disabled, but does not count
            return !await IsPrincipalDisabled(securityPrincipalId);
        }

        public async Task<bool> AddResourcePolicy(string contextUserId, ResourcePolicy resourcePolicy, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to use AddResourcePolicy [{resourcePolicyId}] without being in required role.", contextUserId, resourcePolicy?.Id);
                return false;
            }

            await _store.Add(nameof(ResourcePolicy), resourcePolicy);

            await AuditInformation("User {contextUserId} added resource policy [{resourcePolicy.Id}]", contextUserId, resourcePolicy?.Id);
            return true;
        }

        /// <summary>
        /// Shortest password accepted when setting or changing a password. Enforced server side, so that a client
        /// which does not apply its own rule (or a direct API caller) cannot set a blank or trivially short password.
        ///
        /// This applies only to a password supplied by a caller. Principals created without one, such as managed
        /// instance and other automated principals, are still given a generated password instead.
        /// </summary>
        public const int MinimumPasswordLength = AccessControlConfig.MinimumPasswordLength;

        /// <param name="bypassIntegrityCheck">
        /// Skips the self-or-administrator check. Only for callers which establish their authority some other way, such
        /// as the hub's local admin channel acting for an operating system administrator on the hub machine.
        /// </param>
        public async Task<bool> UpdateSecurityPrincipalPassword(string contextUserId, SecurityPrincipalPasswordUpdate passwordUpdate, bool requirePasswordConfirmation = true, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && passwordUpdate.SecurityPrincipalId != contextUserId && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to use updated password for [{id}] without being in required role.", contextUserId, passwordUpdate.SecurityPrincipalId);
                return false;
            }

            if (string.IsNullOrWhiteSpace(passwordUpdate.NewPassword) || passwordUpdate.NewPassword.Length < MinimumPasswordLength)
            {
                await AuditWarning("User {contextUserId} attempted to set a password for [{id}] which is shorter than the minimum length.", contextUserId, passwordUpdate.SecurityPrincipalId);
                return false;
            }

            if (passwordUpdate.NewPassword == AccessControlConfig.DefaultAdminPassword)
            {
                await AuditWarning("User {contextUserId} attempted to set the default password for [{id}].", contextUserId, passwordUpdate.SecurityPrincipalId);
                return false;
            }

            var updated = false;

            var principal = await GetSecurityPrincipal(contextUserId, passwordUpdate.SecurityPrincipalId, includePassword: true);

            if (principal == null)
            {
                await AuditWarning("User {contextUserId} attempted to update the password for [{id}], which does not exist.", contextUserId, passwordUpdate.SecurityPrincipalId);
                return false;
            }

            if (!requirePasswordConfirmation || (requirePasswordConfirmation && IsPasswordValid(passwordUpdate.Password, principal.Password)))
            {
                try
                {
                    var updateSp = await _store.Get<SecurityPrincipal>(nameof(SecurityPrincipal), principal.Id);
                    updateSp.Password = HashPassword(passwordUpdate.NewPassword);
                    await _store.Update<SecurityPrincipal>(nameof(SecurityPrincipal), updateSp);
                    updated = true;
                }
                catch (Exception exp)
                {
                    await AuditError("User {contextUserId} attempted to use UpdateSecurityPrincipal password [{principalId}], but was not successful : {exp}", contextUserId, principal?.Id, exp);
                    updated = false;
                }
            }
            else
            {
                await AuditInformation("Previous password did not match while updating security principal password", contextUserId, principal.Username, principal.Id);
            }

            if (updated)
            {
                await AuditInformation("User {contextUserId} updated password for [{username} - {id}]", contextUserId, principal.Username, principal.Id);
            }
            else
            {

                await AuditWarning("User {contextUserId} failed to update password for [{username} - {id}]", contextUserId, principal.Username, principal.Id);
            }

            return updated;
        }

        /// <summary>
        /// Expected number of components in a stored password hash, in the form v1.{salt}.{hash}
        /// </summary>
        private const int PasswordHashComponentCount = 3;

        private const string PasswordHashVersionPrefix = "v1";

        public bool IsPasswordValid(string password, string currentHash)
        {
            // Fail closed when there is no stored hash. This previously returned true for a blank hash and a blank
            // password, which meant a principal holding no password could authenticate by supplying none. Principals
            // are written to the store without a password by some paths (managed instance principals, for example),
            // so this state does occur.
            if (string.IsNullOrWhiteSpace(currentHash) || password == null)
            {
                return false;
            }

            var components = currentHash.Split('.');

            // A stored value which is not in the expected format cannot be matched against. Checking this before
            // indexing also avoids throwing on a malformed hash, which would surface as a server error rather than
            // as a failed login.
            if (components.Length != PasswordHashComponentCount
                || components[0] != PasswordHashVersionPrefix
                || string.IsNullOrWhiteSpace(components[1]))
            {
                return false;
            }

            string hashedPassword;

            try
            {
                // hash provided password with same salt to compare result
                hashedPassword = HashPassword(password, components[1]);
            }
            catch (FormatException)
            {
                // the stored salt is not valid base64
                return false;
            }

            return FixedTimeEquals(currentHash, hashedPassword);
        }

        /// <summary>
        /// Compare two password hashes without leaking, through timing, how much of a candidate hash matched.
        /// </summary>
        private static bool FixedTimeEquals(string left, string right)
        {
            var leftBytes = Encoding.UTF8.GetBytes(left);
            var rightBytes = Encoding.UTF8.GetBytes(right);

            if (leftBytes.Length != rightBytes.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
        }

        /// <summary>
        /// Hash password, optionally using the provided salt or generating new salt
        /// </summary>
        /// <param name="password"></param>
        /// <param name="saltString"></param>
        /// <returns></returns>
        public string HashPassword(string password, string saltString = null)
        {
            var iterations = 600000;
            var salt = new byte[24];

            if (saltString == null)
            {
                RandomNumberGenerator.Create().GetBytes(salt);
            }
            else
            {
                salt = Convert.FromBase64String(saltString);
            }
#if NET8_0_OR_GREATER
            var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, 24);
#else
            using var pbkdf2 = new Rfc2898DeriveBytes(password, salt, iterations);
            var hash = pbkdf2.GetBytes(24);
#endif

            var hashed = $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";

            return hashed;
        }

        public async Task<bool> AddRole(string contextUserId, Role r, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to add an role action without being in required role.", contextUserId);
                return false;
            }

            await _store.Add(nameof(Role), r);
            return true;
        }

        public async Task<bool> AddAssignedRole(string contextUserId, AssignedRole r, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to add an assigned role without being in required role.", contextUserId);
                return false;
            }

            if (IsRestrictedAdministratorAssignment(r))
            {
                await AuditWarning("User {contextUserId} attempted to add an Administrator role assignment with tag or resource restrictions, which cannot be enforced.", contextUserId);
                return false;
            }

            await _store.Add(nameof(AssignedRole), r);
            return true;
        }

        /// <summary>
        /// Whether an assignment restricts the Administrator role to tags or resources. Administration is authorized by
        /// role membership alone, and an administrator can change their own assignments, so such a restriction would
        /// read as limiting the principal while limiting nothing. It is refused rather than stored.
        /// </summary>
        public static bool IsRestrictedAdministratorAssignment(AssignedRole? assignment)
        {
            return assignment?.RoleId == StandardRoles.Administrator.Id
                && (assignment.ScopedTags?.Count > 0 || assignment.IncludedResources?.Count > 0);
        }

        public async Task<bool> AddResourceAction(string contextUserId, ResourceAction action, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to add a resource action without being in required role.", contextUserId);
                return false;
            }

            await _store.Add(nameof(ResourceAction), action);
            return true;
        }

        public async Task<List<AssignedRole>> GetAssignedRoles(string contextUserId, string id)
        {
            if (!await CanReadPrincipalAccess(contextUserId, id))
            {
                await AuditWarning("User {contextUserId} attempted to read assigned role for [{id}] without being in required role.", contextUserId, id);
                return null;
            }

            var assignedRoles = await _store.GetItems<AssignedRole>(nameof(AssignedRole));

            return assignedRoles.Where(r => r.SecurityPrincipalId == id).ToList();
        }

        public async Task<RoleStatus> GetSecurityPrincipalRoleStatus(string contextUserId, string id)
        {
            if (!await CanReadPrincipalAccess(contextUserId, id))
            {
                await AuditWarning("User {contextUserId} attempted to read role status role for [{id}] without being in required role.", contextUserId, id);
                return null;
            }

            var allAssignedRoles = await _store.GetItems<AssignedRole>(nameof(AssignedRole));
            var allRoles = await _store.GetItems<Role>(nameof(Role));
            var allPolicies = await _store.GetItems<ResourcePolicy>(nameof(ResourcePolicy));
            var allActions = await _store.GetItems<ResourceAction>(nameof(ResourceAction));

            // a stored role or policy can carry an empty list, so resolve defensively rather than letting a role
            // status request fail outright on config which authorization itself tolerates
            var spAssignedRoles = allAssignedRoles.Where(a => a.SecurityPrincipalId == id).ToList();
            var spRoles = allRoles.Where(r => spAssignedRoles.Any(t => t.RoleId == r.Id)).ToList();
            var spPolicies = allPolicies.Where(r => spRoles.Any(p => p.Policies?.Contains(r.Id) == true)).ToList();
            var spActions = allActions.Where(r => spPolicies.Any(p => p.ResourceActions?.Contains(r.Id) == true)).ToList();

            var roleStatus = new RoleStatus
            {
                AssignedRoles = spAssignedRoles,
                Roles = spRoles,
                Policies = spPolicies,
                Action = spActions
            };

            return roleStatus;
        }

        public async Task<bool> UpdateAssignedRoles(string contextUserId, SecurityPrincipalAssignedRoleUpdate update)
        {
            if (!await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to update assigned role for [{id}] without being in required role.", contextUserId, update.SecurityPrincipalId);
                return false;
            }

            if (update.AddedAssignedRoles.Any(IsRestrictedAdministratorAssignment))
            {
                await AuditWarning("User {contextUserId} attempted to restrict the Administrator role for [{id}] to tags or resources, which cannot be enforced.", contextUserId, update.SecurityPrincipalId);
                return false;
            }

            // remove items from assigned roles
            var existing = await GetAssignedRoles(contextUserId, update.SecurityPrincipalId);
            foreach (var deleted in update.RemovedAssignedRoles)
            {
                var e = existing.FirstOrDefault(r => r.RoleId == deleted.RoleId);
                if (e != null)
                {
                    await _store.Delete<AssignedRole>(nameof(AssignedRole), e.Id);
                }
            }

            // add items to assigned roles, or apply the update to an assignment for a role the principal already holds
            existing = await GetAssignedRoles(contextUserId, update.SecurityPrincipalId);

            foreach (var added in update.AddedAssignedRoles)
            {
                var current = existing.FirstOrDefault(r => r.RoleId == added.RoleId);

                if (current == null)
                {
                    await _store.Add<AssignedRole>(nameof(AssignedRole), added);
                    continue;
                }

                // The role is already assigned, so this is a change to the scope of that assignment rather than a
                // new one. It is applied to the existing assignment id, which keeps any access token scoped to that
                // id working. Skipping it, as this used to, discarded the change while still reporting success.
                current.ScopedTags = added.ScopedTags;
                current.RequireAllScopedTags = added.RequireAllScopedTags;
                current.IncludedResources = added.IncludedResources;

                await _store.Update<AssignedRole>(nameof(AssignedRole), current);
            }

            await AuditInformation(
                "User {contextUserId} updated assigned roles for [{id}], added/updated [{added}], removed [{removed}]",
                contextUserId,
                update.SecurityPrincipalId,
                string.Join(", ", update.AddedAssignedRoles.Select(r => r.RoleId)),
                string.Join(", ", update.RemovedAssignedRoles.Select(r => r.RoleId)));

            return true;
        }

        public async Task<SecurityPrincipalCheckResponse> CheckSecurityPrincipalPassword(string contextUserId, SecurityPrincipalPasswordCheck passwordCheck)
        {
            var principal = string.IsNullOrWhiteSpace(passwordCheck.SecurityPrincipalId) ?
                                await GetSecurityPrincipalByUsername(contextUserId, passwordCheck.Username, includePassword: true) :
                                await GetSecurityPrincipal(contextUserId, passwordCheck.SecurityPrincipalId, includePassword: true);

            if (principal != null && principal.PrincipalType == SecurityPrincipalType.User && !principal.IsDisabled && IsPasswordValid(passwordCheck.Password, principal.Password))
            {
                // The principal was fetched with includePassword so the hash could be checked. Clear it before returning
                principal.Password = null;

                return new SecurityPrincipalCheckResponse
                {
                    IsSuccess = true,
                    SecurityPrincipal = principal,

                    // the default password is public knowledge, so whoever holds it has to replace it before they are signed in
                    IsPasswordChangeRequired = passwordCheck.Password == AccessControlConfig.DefaultAdminPassword
                };
            }
            else
            {
                if (principal == null)
                {
                    return new SecurityPrincipalCheckResponse { IsSuccess = false, Message = "Invalid security principal" };
                }
                else if (principal.PrincipalType != SecurityPrincipalType.User)
                {
                    return new SecurityPrincipalCheckResponse { IsSuccess = false, Message = "Invalid security principal for password based login" };
                }
                else if (principal.IsDisabled)
                {
                    return new SecurityPrincipalCheckResponse { IsSuccess = false, Message = "Security principal is disabled" };
                }
                else
                {
                    return new SecurityPrincipalCheckResponse { IsSuccess = false, Message = "Invalid password" };
                }
            }
        }

        /// <summary>
        /// True if a principal other than the given one has the username, ignoring case. The username identifies a user at
        /// password sign in, so two principals cannot share one.
        /// </summary>
        private async Task<bool> IsUsernameInUse(string username, string exceptPrincipalId)
        {
            var principals = await _store.GetItems<SecurityPrincipal>(nameof(SecurityPrincipal));

            return principals.Any(p => p.Id != exceptPrincipalId && string.Equals(p.Username?.Trim(), username, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Compare a stored access token secret with a presented one in constant time
        /// </summary>
        private static bool IsMatchingSecret(string? storedSecret, string? presentedSecret)
        {
            if (string.IsNullOrEmpty(storedSecret) || string.IsNullOrEmpty(presentedSecret))
            {
                return false;
            }

            // hashing first gives equal length inputs, so the comparison time does not depend on the secret length either
            return CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(storedSecret)),
                SHA256.HashData(Encoding.UTF8.GetBytes(presentedSecret)));
        }

        private static AccessToken WithoutSecret(AccessToken token) => new()
        {
            Id = token.Id,
            Title = token.Title,
            Description = token.Description,
            ItemType = token.ItemType,
            TokenType = token.TokenType,
            ClientId = token.ClientId,
            DateCreated = token.DateCreated,
            DateExpiry = token.DateExpiry,
            DateRevoked = token.DateRevoked,
            Secret = null!
        };

        private static AssignedAccessToken WithoutSecrets(AssignedAccessToken assigned) => new()
        {
            Id = assigned.Id,
            Title = assigned.Title,
            Description = assigned.Description,
            ItemType = assigned.ItemType,
            SecurityPrincipalId = assigned.SecurityPrincipalId,
            ScopedAssignedRoles = assigned.ScopedAssignedRoles?.ToList() ?? [],
            AccessTokens = assigned.AccessTokens?.Select(WithoutSecret).ToList() ?? []
        };

        public async Task<List<AssignedAccessToken>> GetAssignedAccessTokens(string contextUserId, bool includeSecrets = false)
        {
            // if not system user, must be in administrator role to list assigned access tokens
            // this system user is a special case because our ACME endpoints do not use the standard security principal model and have no associated user in most cases

            if (contextUserId != StandardSecurityPrincipals.System && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to list assigned access tokens without being in required role.", contextUserId);
                return null;
            }

            var assignedTokens = await _store.GetItems<AssignedAccessToken>(nameof(AssignedAccessToken));

            return includeSecrets ? assignedTokens : assignedTokens.Select(WithoutSecrets).ToList();
        }

        public async Task<AccessTokenUnlockResult> UnlockAccessToken(string contextUserId, string accessTokenId)
        {
            if (contextUserId != StandardSecurityPrincipals.System && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to unlock access token [{accessTokenId}] without being in required role.", contextUserId, accessTokenId);
                return new AccessTokenUnlockResult { IsSuccess = false, Message = "Not authorized to unlock access tokens." };
            }

            var assignedTokens = await _store.GetItems<AssignedAccessToken>(nameof(AssignedAccessToken));

            var matches = assignedTokens
                .SelectMany(t => t.AccessTokens ?? [])
                .Where(a => !string.IsNullOrWhiteSpace(accessTokenId) && a.Id == accessTokenId)
                .ToList();

            if (matches.Count != 1)
            {
                return new AccessTokenUnlockResult { IsSuccess = false, Message = "Access token not found." };
            }

            if (contextUserId != StandardSecurityPrincipals.System)
            {
                await AuditInformation("User {contextUserId} unlocked the secret of access token [{accessTokenId}]", contextUserId, accessTokenId);
            }

            return new AccessTokenUnlockResult { IsSuccess = true, Message = "OK", Result = matches[0] };
        }

        public async Task<bool> AddAssignedAccessToken(string contextUserId, AssignedAccessToken a, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to add an assigned access token without being in required role.", contextUserId);
                return false;
            }

            await _store.Add(nameof(AssignedAccessToken), a);

            return true;
        }

        /// <summary>
        /// Issue a joining key on a security principal of its own, holding only the managed instance role.
        ///
        /// This is the only route to a key for a non-administrator, which is why the request carries no principal or
        /// role scope: AddAssignedAccessToken takes both from the caller and returns the secret, so opening that to
        /// anyone else would let them issue themselves a key for an administrator.
        /// </summary>
        public async Task<AssignedAccessTokenAddResult> AddManagedInstanceJoiningKey(string contextUserId, ManagedInstanceJoiningKeyRequest request)
        {
            var check = new AccessCheck(contextUserId, ResourceTypes.AccessToken, StandardResourceActions.ManagedInstanceJoiningKeyAdd);

            if (!await IsSecurityPrincipalAuthorised(check))
            {
                await AuditWarning("User {contextUserId} attempted to add a managed instance joining key without being in required role.", contextUserId);
                return new AssignedAccessTokenAddResult { IsSuccess = false, Message = "Not authorized to add joining keys." };
            }

            var title = request?.Title?.Trim();

            if (string.IsNullOrWhiteSpace(title))
            {
                return new AssignedAccessTokenAddResult { IsSuccess = false, Message = "A title is required to identify the joining key." };
            }

            // the shared key is found by this title, so a key using it would be sent to instances on a rejoin
            if (string.Equals(title, AccessControlConfig.ManagedInstanceJoiningTokenTitle, StringComparison.OrdinalIgnoreCase))
            {
                return new AssignedAccessTokenAddResult { IsSuccess = false, Message = "This title is reserved for the hub's shared joining key." };
            }

            var principal = new SecurityPrincipal
            {
                Id = Guid.NewGuid().ToString(),
                Title = title,
                Description = request.Description?.Trim(),
                PrincipalType = SecurityPrincipalType.Application,
                Provider = StandardIdentityProviders.INTERNAL
            };

            var principalAdded = await AddSecurityPrincipal(contextUserId, principal, bypassIntegrityCheck: true);

            if (!principalAdded.IsSuccess)
            {
                return new AssignedAccessTokenAddResult { IsSuccess = false, Message = principalAdded.Message };
            }

            var assignedRole = new AssignedRole
            {
                Id = Guid.NewGuid().ToString(),
                RoleId = StandardRoles.ManagedInstance.Id,
                SecurityPrincipalId = principal.Id
            };

            await AddAssignedRole(contextUserId, assignedRole, bypassIntegrityCheck: true);

            var joiningKey = new AssignedAccessToken
            {
                Id = Guid.NewGuid().ToString(),
                SecurityPrincipalId = principal.Id,
                Title = title,
                Description = principal.Description,
                ScopedAssignedRoles = [assignedRole.Id],
                AccessTokens = [
                    new AccessToken
                    {
                        Id = Guid.NewGuid().ToString(),
                        ClientId = principal.Id,
                        Description = principal.Description,
                        Secret = Guid.NewGuid().ToString().ToLowerInvariant(),
                        TokenType = AccessTokenTypes.Simple,
                        DateCreated = DateTime.UtcNow
                    }
                ]
            };

            await AddAssignedAccessToken(contextUserId, joiningKey, bypassIntegrityCheck: true);

            await AuditInformation("User {contextUserId} added managed instance joining key [{tokenId}] {title}", contextUserId, joiningKey.Id, title);

            return new AssignedAccessTokenAddResult { IsSuccess = true, Message = "Added", Result = joiningKey };
        }

        /// <summary>
        /// Find the key to send an instance on a rejoin. A principal which is not the built-in one only yields keys
        /// scoped to nothing but its managed instance role: the principal is whichever one the instance joined with,
        /// so it need not be a dedicated one, and a rejoin must not hand an instance a key which can do more than join.
        /// A principal with no such key yields nothing rather than the shared key, as that would undo revoking it.
        /// </summary>
        public async Task<AccessToken?> GetLatestManagedInstanceJoiningKey(string contextUserId, string? joiningPrincipalId)
        {
            var assignedTokens = await GetAssignedAccessTokens(contextUserId, includeSecrets: true);

            if (assignedTokens == null)
            {
                return null;
            }

            IEnumerable<AssignedAccessToken> candidates;

            if (string.IsNullOrWhiteSpace(joiningPrincipalId) || joiningPrincipalId == AccessControlConfig.ManagedInstanceSecurityPrincipalId)
            {
                candidates = assignedTokens.Where(t => string.Equals(t.Title, AccessControlConfig.ManagedInstanceJoiningTokenTitle, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                var assignedRoles = await _store.GetItems<AssignedRole>(nameof(AssignedRole));

                var joinOnlyAssignments = assignedRoles
                    .Where(a => a.SecurityPrincipalId == joiningPrincipalId && a.RoleId == StandardRoles.ManagedInstance.Id)
                    .Select(a => a.Id)
                    .ToList();

                candidates = assignedTokens.Where(t => t.SecurityPrincipalId == joiningPrincipalId
                    && t.ScopedAssignedRoles?.Count > 0
                    && t.ScopedAssignedRoles.All(joinOnlyAssignments.Contains));
            }

            return candidates
                .SelectMany(t => t.AccessTokens ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t.ClientId) && !string.IsNullOrWhiteSpace(t.Secret))
                .Where(t => !t.DateExpiry.HasValue || t.DateExpiry > DateTimeOffset.UtcNow)
                .Where(t => !t.DateRevoked.HasValue)
                .OrderByDescending(t => t.DateCreated ?? DateTimeOffset.MinValue)
                .FirstOrDefault();
        }

        /// <summary>
        /// Update the title, description and role scope of an assigned access token, keeping the token itself.
        /// The access tokens and the owning security principal are deliberately not updatable here: re-issuing a
        /// secret or moving a live credential to another identity are separate operations, and the whole point of
        /// this one is that an integration's credentials keep working while its scope is corrected.
        /// </summary>
        public async Task<ActionResult> UpdateAssignedAccessToken(string contextUserId, AssignedAccessToken token, bool bypassIntegrityCheck = false)
        {
            if (!bypassIntegrityCheck && !await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to update an assigned access token without being in required role.", contextUserId);
                return new ActionResult("Not authorized to update assigned access tokens.", false);
            }

            if (string.IsNullOrWhiteSpace(token?.Id))
            {
                return new ActionResult("An assigned access token id is required.", false);
            }

            var existing = await _store.Get<AssignedAccessToken>(nameof(AssignedAccessToken), token.Id);

            if (existing == null)
            {
                return new ActionResult("Assigned access token not found.", false);
            }

            if (!string.IsNullOrWhiteSpace(token.SecurityPrincipalId) && token.SecurityPrincipalId != existing.SecurityPrincipalId)
            {
                await AuditWarning(
                    "User {contextUserId} attempted to move assigned access token [{tokenId}] to a different security principal.",
                    contextUserId,
                    token.Id);

                return new ActionResult("The security principal of an existing access token cannot be changed. Remove the token and assign a new one instead.", false);
            }

            var scopedAssignedRoles = token.ScopedAssignedRoles?.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToList() ?? [];

            // Reject a scope which does not resolve, rather than storing a token that silently grants nothing.
            var staleScopedAssignedRoles = await GetStaleScopedAssignedRoles(existing.SecurityPrincipalId, scopedAssignedRoles);

            if (staleScopedAssignedRoles.Count > 0)
            {
                return new ActionResult(
                    $"Role assignment(s) {string.Join(", ", staleScopedAssignedRoles)} are not assigned to this token's security principal, so scoping the token to them would grant no access.",
                    false);
            }

            existing.Title = token.Title;
            existing.Description = token.Description;
            existing.ScopedAssignedRoles = scopedAssignedRoles;

            await _store.Update(nameof(AssignedAccessToken), existing);

            await AuditInformation(
                "User {contextUserId} updated assigned access token [{tokenId}], role scope is now [{scopedAssignedRoles}]",
                contextUserId,
                token.Id,
                scopedAssignedRoles.Count > 0 ? string.Join(", ", scopedAssignedRoles) : "(unscoped)");

            return new ActionResult("Updated", true);
        }

        public async Task<bool> DeleteAssignedAccessToken(string contextUserId, string id)
        {
            if (!await IsPrincipalInRole(contextUserId, StandardRoles.Administrator.Id))
            {
                await AuditWarning("User {contextUserId} attempted to delete an assigned access token without being in required role.", contextUserId);
                return false;
            }

            return await _store.Delete<AssignedAccessToken>(nameof(AssignedAccessToken), id);
        }

        public string GetSHA256Hash(string val)
        {
            using (var sha256Hash = SHA256.Create())
            {
                var data = sha256Hash.ComputeHash(Encoding.UTF8.GetBytes(val));
                var sBuilder = new StringBuilder();

                // Loop through each byte of the hashed data
                // and format each one as a hexadecimal string.
                for (var i = 0; i < data.Length; i++)
                {
                    sBuilder.Append(data[i].ToString("x2"));
                }

                // Return the hexadecimal string.
                return sBuilder.ToString();
            }
        }
    }
}
