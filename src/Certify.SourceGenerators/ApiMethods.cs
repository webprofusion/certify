using System;
using System.Collections.Generic;
using System.Linq;
using Certify.Models;
using Certify.Models.Hub;
using SourceGenerator;

namespace Certify.SourceGenerators
{
    // ApiMethods is a static class that provides a central registry of API endpoint definitions.
    //
    // Purpose:
    //   - Used by source generators to automatically create API endpoints, map calls between public and internal APIs, and generate API clients.
    //
    // Key Features:
    //   - Defines HTTP method constants (HttpGet, HttpPost, HttpDelete) for standardized usage.
    //   - Provides GetFormattedTypeName(Type type) to return a formatted string for .NET types, including generics.
    //   - The GetApiDefinitions() method returns a list of GeneratedAPI objects, each describing an API operation:
    //       * OperationName: Name of the API operation.
    //       * OperationMethod: HTTP method (GET, POST, DELETE).
    //       * Comment: Description of the operation.
    //       * PublicAPIController/PublicAPIRoute: Controller and route for the public API.
    //       * ServiceAPIRoute: Route for the internal service API.
    //       * ReturnType: The return type of the operation.
    //       * Params: Dictionary of parameter names and types.
    //       * RequiredPermissions: List of permissions required to access the endpoint.
    //       * Other flags like UseManagementAPI for special routing.
    //
    // Usage:
    //   - This list is consumed by source generators to:
    //       * Generate controller methods for the public API.
    //       * Map public API calls to internal service methods.
    //       * Generate client code for consuming the API.
    //
    // Summary:
    //   ApiMethods enables automated code generation for API endpoints, permissions, and client libraries in the Certify system, reducing manual coding and ensuring consistency across the API surface.
    public class ApiMethods
    {
        public static string HttpGet = "HttpGet";
        public static string HttpPost = "HttpPost";
        public static string HttpDelete = "HttpDelete";

        public static string GetFormattedTypeName(Type type)
        {
            if (type.IsGenericType)
            {
                var genericArguments = type.GetGenericArguments()
                                    .Select(x => x.FullName)
                                    .Aggregate((x1, x2) => $"{x1}, {x2}");
                return $"{type.FullName.Substring(0, type.FullName.IndexOf("`"))}"
                     + $"<{genericArguments}>";
            }

            return type.FullName;
        }

        public static List<GeneratedAPI> GetApiDefinitions()
        {
            // declaring an API definition here is then used by the source generators to:
            // - create the public API endpoint
            // - map the call from the public API to the background service API in the service API Client (interface and implementation)
            // - to then generate the public API clients, run nswag when the public API is running.

            var actionResultTypeName = "Certify.Models.Config.ActionResult";

            return new List<GeneratedAPI>
            {

                new()
                {
                    OperationName = "CheckSecurityPrincipalHasAccess",
                    OperationMethod = HttpPost,
                    Comment = "Check a given security principal has permissions to perform a specific action for a specific resource action",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal/allowedaction",
                    ServiceAPIRoute = "access/securityprincipal/allowedaction",
                    ReturnType = "bool",
                    Params = new Dictionary<string, string> { { "check", nameof(Certify.Models.Hub.AccessCheck) } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalCheckAccess)],
                    ScopeCheck = "CheckPrincipalEvaluationAllowed(_client, check?.SecurityPrincipalId)"
                },
                new()
                {
                    OperationName = "EvaluateAccessScope",
                    OperationMethod = HttpPost,
                    Comment = "Evaluate authorizing roles and unrestricted/scoped state for a security principal and resource action",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal/accessscope",
                    ServiceAPIRoute = "access/securityprincipal/accessscope",
                    ReturnType = nameof(ResourceAccessScope),
                    Params = new Dictionary<string, string> { { "check", nameof(Certify.Models.Hub.AccessCheck) } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalCheckAccess)],
                    ScopeCheck = "CheckPrincipalEvaluationAllowed(_client, check?.SecurityPrincipalId)"
                },
                new()
                {
                    OperationName = "GetSecurityPrincipalAssignedRoles",
                    OperationMethod = HttpGet,
                    Comment = "Get list of Assigned Roles for a given security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal/{id}/assignedroles",
                    ServiceAPIRoute = "access/securityprincipal/{id}/assignedroles",
                    ReturnType = $"ICollection<{nameof(AssignedRole)}>",
                    Params = new Dictionary<string, string> { { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalCheckAccess)]
                },
                new()
                {
                    OperationName = "GetSecurityPrincipalRoleStatus",
                    OperationMethod = HttpGet,
                    Comment = "Get list of Assigned Roles etc for a given security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal/{id}/rolestatus",
                    ServiceAPIRoute = "access/securityprincipal/{id}/rolestatus",
                    ReturnType = nameof(RoleStatus),
                    Params = new Dictionary<string, string> { { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalCheckAccess)]
                },
                new()
                {
                    OperationName = "GetAccessRoles",
                    OperationMethod = HttpGet,
                    Comment = "Get list of available security Roles",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "roles",
                    ServiceAPIRoute = "access/roles",
                    ReturnType = $"ICollection<{nameof(Role)}>",
                    RequiredPermissions = [new(ResourceTypes.Role, StandardResourceActions.RoleList)]
                },
                new()
                {
                    OperationName = "GetAssignedAccessTokens",
                    OperationMethod = HttpGet,
                    Comment = "Get list of API assigned access tokens, without their secrets",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "assignedtoken",
                    ServiceAPIRoute = "access/assignedtoken/list",
                    ReturnType = $"ICollection<{nameof(AssignedAccessToken)}>",
                    RequiredPermissions = [new(ResourceTypes.AccessToken, StandardResourceActions.AccessTokenList)]
                },
                new()
                {
                    OperationName = "UnlockAccessToken",
                    OperationMethod = HttpPost,
                    Comment = "Get an access token including its secret",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "assignedtoken/{accessTokenId}/unlock",
                    ServiceAPIRoute = "access/assignedtoken/{accessTokenId}/unlock",
                    ReturnType = nameof(AccessTokenUnlockResult),
                    Params = new Dictionary<string, string> { { "accessTokenId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.AccessToken, StandardResourceActions.AccessTokenReadSecret)]
                },
                new()
                {
                    OperationName = "AddAssignedAccessToken",
                    OperationMethod = HttpPost,
                    Comment = "Add new assigned access token, the result includes the generated secrets",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "assignedtoken",
                    ServiceAPIRoute = "access/assignedtoken",
                    ReturnType = nameof(AssignedAccessTokenAddResult),
                    Params = new Dictionary<string, string> { { "token", "Certify.Models.Hub.AssignedAccessToken" } },
                    RequiredPermissions = [new(ResourceTypes.AccessToken, StandardResourceActions.AccessTokenAdd)]
                },
                new()
                {
                    OperationName = "AddManagedInstanceJoiningKey",
                    OperationMethod = HttpPost,
                    Comment = "Add a joining key for a set of managed instances, the result includes the generated secret",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "joiningkey",
                    ServiceAPIRoute = "access/joiningkey",
                    ReturnType = nameof(AssignedAccessTokenAddResult),
                    Params = new Dictionary<string, string> { { "request", "Certify.Models.Hub.ManagedInstanceJoiningKeyRequest" } },
                    RequiredPermissions = [new(ResourceTypes.AccessToken, StandardResourceActions.ManagedInstanceJoiningKeyAdd)]
                },
                new()
                {
                    OperationName = "UpdateAssignedAccessToken",
                    OperationMethod = HttpPost,
                    Comment = "Update the title, description and role scope of an assigned access token, keeping the issued token",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "assignedtoken/update",
                    ServiceAPIRoute = "access/assignedtoken/update",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "token", "Certify.Models.Hub.AssignedAccessToken" } },
                    RequiredPermissions = [new(ResourceTypes.AccessToken, StandardResourceActions.AccessTokenUpdate)]
                },
                new()
                {
                    OperationName = "RemoveAssignedAccessToken",
                    OperationMethod = HttpDelete,
                    Comment = "Remove assigned access token",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "assignedtoken",
                    ServiceAPIRoute = "access/assignedtoken/{id}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.AccessToken, StandardResourceActions.AccessTokenDelete)]
                },
                new()
                {

                    OperationName = "GetSecurityPrincipals",
                    OperationMethod = HttpGet,
                    Comment = "Get list of available security principals",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipals",
                    ServiceAPIRoute = "access/securityprincipals",
                    ReturnType = "ICollection<SecurityPrincipal>",
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalList)]
                },
                new()
                {
                    OperationName = "ValidateSecurityPrincipalPassword",
                    OperationMethod = HttpPost,
                    Comment = "Check password valid for security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "validate",
                    ServiceAPIRoute = "access/validate",
                    ReturnType = "Certify.Models.Hub.SecurityPrincipalCheckResponse",
                    Params = new Dictionary<string, string> { { "passwordCheck", GetFormattedTypeName(typeof(Certify.Models.Hub.SecurityPrincipalPasswordCheck)) } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalPasswordValidate)]
                },
                new()
                {

                    OperationName = "UpdateSecurityPrincipalPassword",
                    OperationMethod = HttpPost,
                    Comment = "Update password for security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "updatepassword",
                    ServiceAPIRoute = "access/updatepassword",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "passwordUpdate", "Certify.Models.Hub.SecurityPrincipalPasswordUpdate" } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalPasswordUpdate)]
                },
                new()
                {

                    OperationName = "AddSecurityPrincipal",
                    OperationMethod = HttpPost,
                    Comment = "Add new security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal",
                    ServiceAPIRoute = "access/securityprincipal",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "principal", "Certify.Models.Hub.SecurityPrincipal" } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalAdd)]
                },
                new()
                {

                    OperationName = "UpdateSecurityPrincipal",
                    OperationMethod = HttpPost,
                    Comment = "Update existing security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal/update",
                    ServiceAPIRoute = "access/securityprincipal/update",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "principal", "Certify.Models.Hub.SecurityPrincipal" }
                    },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalUpdate)]
                },
                new()
                {
                    OperationName = "UpdateSecurityPrincipalAssignedRoles",
                    OperationMethod = HttpPost,
                    Comment = "Update assigned roles for a security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal/roles/update",
                    ServiceAPIRoute = "access/securityprincipal/roles/update",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "update", "Certify.Models.Hub.SecurityPrincipalAssignedRoleUpdate" }
                    },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalUpdateAssignedRoles)]
                },
                new()
                {
                    OperationName = "RemoveSecurityPrincipal",
                    OperationMethod = HttpDelete,
                    Comment = "Remove security principal",
                    PublicAPIController = "Access",
                    PublicAPIRoute = "securityprincipal",
                    ServiceAPIRoute = "access/securityprincipal/{id}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalDelete)]
                },
                new()
                {
                    OperationName = "AddHubManagedInstance",
                    OperationMethod = HttpPost,
                    Comment = "Add new managed instance to the hub",
                    ServiceAPIRoute = "managedinstance",
                    ReturnType = $"Models.Config.ActionResult<{nameof(Models.Hub.ManagedInstanceInfo)}>",
                    Params = new Dictionary<string, string> { { "item", nameof(Models.Hub.ManagedInstanceInfo) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceAdd)]
                },
                new()
                {
                    OperationName = "UpdateHubManagedInstance",
                    OperationMethod = HttpPost,
                    Comment = "Update existing managed instance in the hub",
                    ServiceAPIRoute = "managedinstance/update",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "item", nameof(Models.Hub.ManagedInstanceInfo) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceUpdate)]
                },
                new()
                {
                    OperationName = "RemoveHubManagedInstance",
                    OperationMethod = HttpDelete,
                    Comment = "Remove existing managed instance in the hub",
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{id}",
                    ServiceAPIRoute = "managedinstance/delete/{id}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceDelete)],
                    InstanceIdParam = "id"
                },
                new()
                {
                    OperationName = "GetHubManagedInstance",
                    OperationMethod = HttpGet,
                    Comment = "Get managed instance info",
                    ServiceAPIRoute = "managedinstance/{id}",
                    ReturnType = nameof(Models.Hub.ManagedInstanceInfo),
                    Params = new Dictionary<string, string> { { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList)]
                },
                new()
                {
                    OperationName = "GetHubManagedInstances",
                    OperationMethod = HttpGet,
                    Comment = "Get managed instances",
                    ServiceAPIRoute = "managedinstance/list",
                    ReturnType = $"ICollection<{nameof(Models.Hub.ManagedInstanceInfo)}>",
                    Params = new Dictionary<string, string> { },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList)]
                },
                new()
                {
                    OperationName = "GetPublicManagedInstances",
                    OperationMethod = HttpGet,
                    Comment = "Get managed instance summaries for public API consumers",
                    PublicAPIController = null, // implemented manually in SystemController to shape response
                    ReturnType = $"ICollection<{nameof(ManagedInstanceSummary)}>",
                    Params = new Dictionary<string, string> { },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList)]
                },
                new()
                {
                    OperationName = "RegisterManagedInstanceWithDashboard",
                    OperationMethod = HttpPost,
                    Comment = "Register a managed instance with the Certify The Web dashboard",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/dashboard/register",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceUpdate)]
                },
                new()
                {
                    OperationName = "RemoveManagedInstanceFromDashboard",
                    OperationMethod = HttpPost,
                    Comment = "Remove a managed instance from the Certify The Web dashboard",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/dashboard/remove",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceUpdate)]
                },
                new()
                {
                    OperationName = "RejoinManagedInstance",
                    OperationMethod = HttpPost,
                    Comment = "Command a managed instance to rejoin the management hub using the latest joining key",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/rejoin",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceUpdate)]
                },
                new()
                {
                    OperationName = "RefreshExternalManagedCertificates",
                    OperationMethod = HttpPost,
                    Comment = "Command a managed instance to refresh its externally managed certificates",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/externalcertificates/refresh",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceUpdate)]
                },
                new()
                {
                    OperationName = "PreviewExternalItemMigration",
                    OperationMethod = HttpPost,
                    Comment = "Preview migrating an externally managed certificate (win-acme etc) into a managed certificate on the same instance. Writes nothing",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/externalcertificates/{managedCertId}/migration/preview",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationPlan)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" }, { "request", GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)],
                    ManagedItemIdParam = "managedCertId"
                },
                new()
                {
                    OperationName = "PerformExternalItemImport",
                    OperationMethod = HttpPost,
                    Comment = "Import an externally managed certificate as a managed certificate with auto renewal off. The source is left as it is",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/externalcertificates/{managedCertId}/migration/import",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationResult)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" }, { "request", GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)],
                    ScopeCheck = "CheckExternalItemImport(_client, _mgmtAPI, \"{action}\", instanceId, managedCertId, request)"
                },
                new()
                {
                    OperationName = "TestExternalItemMigration",
                    OperationMethod = HttpPost,
                    Comment = "Test a managed certificate imported from an external certificate manager, before cut over",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/certificates/{managedCertId}/migration/test",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationResult)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)],
                    ManagedItemIdParam = "managedCertId"
                },
                new()
                {
                    OperationName = "CutOverExternalItemMigration",
                    OperationMethod = HttpPost,
                    Comment = "Disable the source of a migrated managed certificate and enable its auto renewal here",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/certificates/{managedCertId}/migration/cutover",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationResult)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)],
                    ManagedItemIdParam = "managedCertId"
                },
                new()
                {
                    OperationName = "RollbackExternalItemMigration",
                    OperationMethod = HttpPost,
                    Comment = "Restore the source of a migrated managed certificate and turn off its auto renewal here",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/certificates/{managedCertId}/migration/rollback",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationResult)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)],
                    ManagedItemIdParam = "managedCertId"
                },
                new()
                {
                    OperationName = "RemoveExternalItemSource",
                    OperationMethod = HttpPost,
                    Comment = "Delete the disabled source of a migrated managed certificate. Cannot be undone",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/{instanceId}/certificates/{managedCertId}/migration/removesource",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationResult)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" }, { "request", GetFormattedTypeName(typeof(Models.Config.Migration.ExternalMigrationActionRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemDelete)],
                    ManagedItemIdParam = "managedCertId"
                },
                new()
                {
                    OperationName = "RejoinAllManagedInstances",
                    OperationMethod = HttpPost,
                    Comment = "Command all connected managed instances to rejoin the management hub using the latest joining key",
                    UseManagementAPI = true,
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "instances/rejoin",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceUpdate)]
                },
                new()
                {
                    OperationName = "GetManagedChallenges",
                    OperationMethod = HttpGet,
                    Comment = "Get list of available managed challenges (DNS challenge delegation etc)",
                    PublicAPIController = "ManagedChallenge",
                    PublicAPIRoute = "list",
                    ServiceAPIRoute = "managedchallenge",
                    ReturnType = "ICollection<ManagedChallenge>",
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeList)],
                    ResultFilter = "FilterManagedChallengesInScope(_client, \"{action}\", result)"
                },
                new()
                {
                    OperationName = "UpdateManagedChallenge",
                    OperationMethod = HttpPost,
                    Comment = "Add/update a managed challenge (DNS challenge delegation etc)",
                    PublicAPIController = "ManagedChallenge",
                    PublicAPIRoute = "update",
                    ServiceAPIRoute = "managedchallenge",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "update", "Certify.Models.Hub.ManagedChallenge" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeUpdate)],
                    ScopeCheck = "CheckSubmittedManagedChallenge(_client, \"{action}\", update)"
                },
                new()
                {
                    OperationName = "RemoveManagedChallenge",
                    OperationMethod = HttpDelete,
                    Comment = "Delete a managed challenge (DNS challenge delegation etc)",
                    PublicAPIController = "ManagedChallenge",
                    PublicAPIRoute = "remove",
                    ServiceAPIRoute = "managedchallenge/{id}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "id", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeDelete)],
                    ScopeCheck = "CheckManagedChallengeInScope(_client, \"{action}\", id, allowNew: false)"
                },
                new()
                {
                    OperationName = "AuthorizeManagedChallengeIdentifiers",
                    OperationMethod = HttpPost,
                    Comment = "Check whether a security principal may use managed challenges for a set of identifiers",
                    PublicAPIController = null, // internal use only, this is how the hub asks the access question
                    ServiceAPIRoute = "managedchallenge/authorize",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "check", "Certify.Models.Hub.ManagedChallengeAuthorizationCheck" }
                    },

                    // asking whether some principal may do something is the same question as CheckSecurityPrincipalHasAccess,
                    // so it carries the same requirement rather than being readable by any authenticated caller
                    RequiredPermissions = [new(ResourceTypes.SecurityPrincipal, StandardResourceActions.SecurityPrincipalCheckAccess)]
                },
                new()
                {
                    OperationName = "PerformManagedChallenge",
                    OperationMethod = HttpPost,
                    Comment = "Perform a managed challenge (DNS challenge delegation etc)",
                    PublicAPIController = null, // skip public controller implementation
                    ServiceAPIRoute = "managedchallenge/request",
                    ReturnType = nameof(ManagedChallengeResult),
                    Params = new Dictionary<string, string>
                    {
                        { "authorized", "Certify.Models.Hub.AuthorizedManagedChallengeRequest" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeRequest)]
                },
                new()
                {
                    OperationName = "BeginManagedChallenge",
                    OperationMethod = HttpPost,
                    Comment = "Begin a managed challenge and return an operation id for polling",
                    PublicAPIController = null, // skip public controller implementation
                    ServiceAPIRoute = "managedchallenge/requestbegin",
                    ReturnType = nameof(ManagedChallengeOperation),
                    Params = new Dictionary<string, string>
                    {
                        { "authorized", nameof(AuthorizedManagedChallengeRequest) }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeRequest)]
                },
                new()
                {
                    OperationName = "GetManagedChallengeOperation",
                    OperationMethod = HttpGet,
                    Comment = "Get the status of a previously started managed challenge",
                    PublicAPIController = null, // skip public controller implementation
                    ServiceAPIRoute = "managedchallenge/requeststatus/{operationId}",
                    ReturnType = nameof(ManagedChallengeOperation),
                    Params = new Dictionary<string, string>
                    {
                        { "operationId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeRequest)]
                },
                new()
                {
                    OperationName = "CleanupManagedChallenge",
                    OperationMethod = HttpPost,
                    Comment = "Perform cleanup for a previously managed challenge (DNS challenge delegation etc)",
                    PublicAPIController = null, // skip public controller implementation
                    ServiceAPIRoute = "managedchallenge/cleanup",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "authorized", GetFormattedTypeName(typeof(Certify.Models.Hub.AuthorizedManagedChallengeRequest)) }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedChallenge, StandardResourceActions.ManagedChallengeCleanup)]
                },
                new()
                {
                    OperationName = "GetHubSettings",
                    OperationMethod = HttpGet,
                    Comment = "Get hub feature settings (managed challenges, managed ACME etc)",
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "settings",
                    ServiceAPIRoute = "hubsettings",
                    ReturnType = nameof(HubSettings),
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemCoreSettingsList)]
                },
                new()
                {
                    OperationName = "UpdateHubSettings",
                    OperationMethod = HttpPost,
                    Comment = "Update hub feature settings (managed challenges, managed ACME etc)",
                    PublicAPIController = "Hub",
                    PublicAPIRoute = "settings",
                    ServiceAPIRoute = "hubsettings",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "settings", GetFormattedTypeName(typeof(Certify.Models.Hub.HubSettings)) }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemCoreSettingsUpdate)]
                },
                new()
                 {
                     OperationName = "GetManagedLicenses",
                     OperationMethod = HttpGet,
                     Comment = "Get list of managed product license keys for instance license management",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "list",
                     ServiceAPIRoute = "managedlicense",
                     ReturnType = "ICollection<ManagedLicense>",
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseList)]
                 },
                new()
                 {
                     OperationName = "AddManagedLicense",
                     OperationMethod = HttpPost,
                     Comment = "Add a managed license",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "add",
                     ServiceAPIRoute = "managedlicense",
                     ReturnType = actionResultTypeName,
                     Params = new Dictionary<string, string>
                     {
                         { "item", "Certify.Models.Hub.ManagedLicense" }
                     },
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseUpdate)]
                 },
                 new()
                 {
                     OperationName = "UpdateManagedLicense",
                     OperationMethod = HttpPost,
                     Comment = "Update a managed license",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "update",
                     ServiceAPIRoute = "managedlicense",
                     ReturnType = actionResultTypeName,
                     Params = new Dictionary<string, string>
                     {
                         { "item", "Certify.Models.Hub.ManagedLicense" }
                     },
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseUpdate)]
                 },
                 new()
                 {
                     OperationName = "RemoveManagedLicense",
                     OperationMethod = HttpDelete,
                     Comment = "Delete a managed license",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "remove",
                     ServiceAPIRoute = "managedlicense/{id}",
                     ReturnType = actionResultTypeName,
                     Params = new Dictionary<string, string>
                     {
                         { "id", "string" }
                     },
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseDelete)]
                 },
                  new()
                 {
                     OperationName = "ActivateManagedLicense",
                     OperationMethod = HttpPost,
                     Comment = "Activate a managed license for an instance",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "activate/{licenseId}/{instanceId}",
                     UseManagementAPI = true,
                     ReturnType = actionResultTypeName,
                     Params = new Dictionary<string, string>
                     {
                         { "instanceId", "string" },
                         { "licenseId", "string" }
                     },
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseActivate)]
                 },
                    new()
                 {
                     OperationName = "DeactivateManagedLicense",
                     OperationMethod = HttpPost,
                     Comment = "Deactivate a managed license for an instance",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "deactivate",
                     UseManagementAPI = true,
                     ReturnType = actionResultTypeName,
                     Params = new Dictionary<string, string>
                     {
                         { "instanceId", "string" }
                     },
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseDeactivate)]
                 },
                     new()
                 {
                     OperationName = "GetManagedLicenseStatus",
                     OperationMethod = HttpPost,
                     Comment = "Get status for a managed license",
                     PublicAPIController = "ManagedLicense",
                     PublicAPIRoute = "status",
                     UseManagementAPI = true,
                     ReturnType = GetFormattedTypeName(typeof(Registration.Core.Models.Shared.LicenseCheckResult)),
                     Params = new Dictionary<string, string>
                     {
                         { "id", "string" }
                     },
                     RequiredPermissions = [new(ResourceTypes.ManagedLicense, StandardResourceActions.ManagedLicenseStatus)]
                 },
                 new()
                 {
                      OperationName = "GetOidcProviders",
                      OperationMethod = HttpGet,
                      Comment = "Get list of oidc providers",
                      PublicAPIController = "OidcProvider",
                      PublicAPIRoute = "list",
                      ServiceAPIRoute = "oidcprovider/list",
                      ReturnType = $"ICollection<{nameof(OidcProviderConfig)}>",
                      RequiredPermissions = [new(ResourceTypes.OidcProvider, StandardResourceActions.OidcProviderList)]
                  },

                 new()
                  {
                      OperationName = "AddOidcProvider",
                      OperationMethod = HttpPost,
                      Comment = "Add an Oidc Provider",
                      PublicAPIController = "OidcProvider",
                      PublicAPIRoute = "add",
                      ServiceAPIRoute = "oidcprovider",
                      ReturnType = actionResultTypeName,
                      Params = new Dictionary<string, string>
                      {
                          { "item", nameof(OidcProviderConfig)}
                      },
                      RequiredPermissions = [new(ResourceTypes.OidcProvider, StandardResourceActions.OidcProviderAdd)]
                  },
                  new()
                  {
                      OperationName = "UpdateOidcProvider",
                      OperationMethod = HttpPost,
                      Comment = "Update a Oidc Provider",
                      PublicAPIController = "OidcProvider",
                      PublicAPIRoute = "update",
                      ServiceAPIRoute = "oidcprovider/update/",
                      ReturnType = actionResultTypeName,
                      Params = new Dictionary<string, string>
                      {
                          { "item", nameof(OidcProviderConfig) }
                      },
                      RequiredPermissions = [new(ResourceTypes.OidcProvider, StandardResourceActions.OidcProviderUpdate)]
                  },
                  new()
                  {
                      OperationName = "RemoveOidcProvider",
                      OperationMethod = HttpDelete,
                      Comment = "Delete an Oidc Provider",
                      PublicAPIController = "OidcProvider",
                      PublicAPIRoute = "remove",
                      ServiceAPIRoute = "oidcprovider/{id}",
                      ReturnType = actionResultTypeName,
                      Params = new Dictionary<string, string>
                      {
                          { "id", "string" }
                      },
                      RequiredPermissions = [new(ResourceTypes.OidcProvider, StandardResourceActions.OidcProviderDelete)]
                  },
                new()
                {
                    OperationName = "PerformExport",
                    OperationMethod = HttpPost,
                    Comment = "Perform an export of all settings for an instance",
                    ServiceAPIRoute = "system/migration/export",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.Migration.ImportExportPackage)),
                    Params = new Dictionary<string, string> { { "exportRequest", GetFormattedTypeName(typeof(Certify.Models.Config.Migration.ExportRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceExport)]
                },
                new()
                {
                    OperationName = "PerformImport",
                    OperationMethod = HttpPost,
                    Comment = "Perform an import of all settings for an instance",
                    ServiceAPIRoute = "system/migration/import",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string> { { "importRequest", GetFormattedTypeName(typeof(Certify.Models.Config.Migration.ImportRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceImport)]
                },
                /* per instance API, via management hub */
                new()
                 {
                     OperationName = "GetManagedInstanceInfo",
                     OperationMethod = HttpGet,
                     Comment = "Get current info for the instance",
                     PublicAPIController = "System",
                     PublicAPIRoute = "instance/{instanceId}",
                     UseManagementAPI = true,
                     ReturnType = nameof(ManagedInstanceInfo),
                     Params = new Dictionary<string, string> { { "instanceId", "string" } },
                     RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList)]
                 },
                new()
                {
                    OperationName = "GetAcmeAccounts",
                    OperationMethod = HttpGet,
                    Comment = "Get All Acme Accounts",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/accounts/",
                    ReturnType = "ICollection<Certify.Models.AccountDetails>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountList)]
                },
                new()
                {
                    OperationName = "GetDnsPersistDirectoryInfo",
                    OperationMethod = HttpGet,
                    Comment = "Get the dns-persist-01 values each ACME account's CA publishes in its directory",
                    UseManagementAPI = true,
                    ManagementHubCommandType = Models.Hub.ManagementHubCommands.GetDnsPersistDirectoryInfo,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/accounts/dnspersist",
                    ReturnType = "ICollection<Certify.Models.Shared.Validation.DnsPersistDirectoryInfo>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountList)]
                },
                new()
                {
                    OperationName = "AddAcmeAccount",
                    OperationMethod = HttpPost,
                    Comment = "Add New Acme Account",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/account/",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "registration", "Certify.Models.ContactRegistration" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountAdd)]
                },
                new()
                {
                    OperationName = "UpdateAcmeAccount",
                    OperationMethod = HttpPost,
                    Comment = "Update an existing ACME Account (title, contact email)",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/accounts/{storageKey}/update",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "storageKey", "string" }, { "registration", "Certify.Models.ContactRegistration" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountUpdate)]
                },
                new()
                {
                    OperationName = "ChangeAcmeAccountKey",
                    OperationMethod = HttpPost,
                    Comment = "Roll over an ACME Account key to a new key or custom PEM key",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/accounts/{storageKey}/changekey",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "storageKey", "string" }, { "request", "Certify.Models.AccountKeyChangeRequest" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountUpdate)]
                },
                new()
                {
                    OperationName = "GetCertificateAuthorities",
                    OperationMethod = HttpGet,
                    Comment = "Get list of defined Certificate Authorities",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/authority",
                    ReturnType = "ICollection<Certify.Models.CertificateAuthority>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.CertificateAuthority, StandardResourceActions.CertificateAuthorityList)]
                },
                new()
                {
                    OperationName = "UpdateCertificateAuthority",
                    OperationMethod = HttpPost,
                    Comment = "Add/Update Certificate Authority",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/authority",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "ca", "Certify.Models.CertificateAuthority" } },
                    RequiredPermissions = [new(ResourceTypes.CertificateAuthority, StandardResourceActions.CertificateAuthorityUpdate)]
                },
                new()
                {
                    OperationName = "RemoveCertificateAuthority",
                    OperationMethod = HttpDelete,
                    Comment = "Remove Certificate Authority",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/authority/{id}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "id", "string" } },
                    RequiredPermissions = [new(ResourceTypes.CertificateAuthority, StandardResourceActions.CertificateAuthorityDelete)]
                },
                new()
                {
                    OperationName = "RemoveAcmeAccount",
                    OperationMethod = HttpDelete,
                    Comment = "Remove ACME Account",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/accounts/{storageKey}/{deactivate}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "storageKey", "string" }, { "deactivate", "bool" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountDelete)]
                },
                new()
                {
                    OperationName = "ExportAcmeAccount",
                    OperationMethod = HttpPost,
                    Comment = "Export ACME Account with its account key",
                    UseManagementAPI = true,
                    PublicAPIController = "CertificateAuthority",
                    PublicAPIRoute = "{instanceId}/accounts/{storageKey}/export",
                    ReturnType = "Certify.Models.AcmeAccountExportResult",
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "storageKey", "string" } },
                    RequiredPermissions = [new(ResourceTypes.AcmeAccount, StandardResourceActions.AcmeAccountExport)]
                },
                new()
                {
                    OperationName = "GetStoredCredentials",
                    OperationMethod = HttpGet,
                    Comment = "Get List of Stored Credentials",
                    UseManagementAPI = true,
                    PublicAPIController = "StoredCredential",
                    PublicAPIRoute = "{instanceId}",
                    ReturnType = "ICollection<Certify.Models.Config.StoredCredential>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.StoredCredential, StandardResourceActions.StoredCredentialList)],
                    ResultFilter = "FilterStoredCredentialsInScope(_client, \"{action}\", instanceId, result)"
                },
                new()
                {
                    OperationName = "UpdateStoredCredential",
                    OperationMethod = HttpPost,
                    Comment = "Add/Update Stored Credential",
                    PublicAPIController = "StoredCredential",
                    PublicAPIRoute = "{instanceId}",
                    ReturnType = actionResultTypeName,
                    UseManagementAPI = true,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "item", GetFormattedTypeName(typeof(Certify.Models.Config.StoredCredential)) } },
                    RequiredPermissions = [new(ResourceTypes.StoredCredential, StandardResourceActions.StoredCredentialUpdate)],
                    ScopeCheck = "CheckSubmittedStoredCredential(_client, _mgmtAPI, \"{action}\", instanceId, item)"
                },
                new()
                {
                    OperationName = "RemoveStoredCredential",
                    OperationMethod = HttpDelete,
                    Comment = "Remove Stored Credential",
                    UseManagementAPI = true,
                    PublicAPIController = "StoredCredential",
                    PublicAPIRoute = "{instanceId}/{storageKey}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "storageKey", "string" } },
                    RequiredPermissions = [new(ResourceTypes.StoredCredential, StandardResourceActions.StoredCredentialDelete)],
                    ScopeCheck = "CheckStoredCredentialInScope(_client, _mgmtAPI, \"{action}\", instanceId, storageKey, allowNew: false)"
                },
                new()
                {
                    OperationName = "UnlockStoredCredential",
                    OperationMethod = HttpPost,
                    Comment = "Unlock Stored Credential",
                    UseManagementAPI = true,
                    PublicAPIController = "StoredCredential",
                    PublicAPIRoute = "/api/v1/storedcredential/{instanceId}/{storageKey}/unlock",
                    ReturnType = GetFormattedTypeName(typeof(Models.Config.StoredCredentialUnlockResult)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "storageKey", "string" } },
                    RequiredPermissions = [new(ResourceTypes.StoredCredential, StandardResourceActions.StoredCredentialReadSecret)],
                    ScopeCheck = "CheckUnlockStoredCredential(_client, _mgmtAPI, \"{action}\", instanceId, storageKey)"
                },
                new()
                {
                    OperationName = "GetDeploymentProviders",
                    OperationMethod = HttpGet,
                    Comment = "Get Deployment Task Providers",
                    UseManagementAPI = true,
                    PublicAPIController = "DeploymentTask",
                    PublicAPIRoute = "{instanceId}",
                    ReturnType = "ICollection<Certify.Models.Config.DeploymentProviderDefinition>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.DeploymentTask, StandardResourceActions.DeploymentTaskListProviders)]
                },
                new()
                {
                    OperationName = "GetDeploymentProviderDefinition",
                    OperationMethod = HttpPost,
                    Comment = "Get Deployment Task Provider Definition",
                    UseManagementAPI = true,
                    PublicAPIController = "DeploymentTask",
                    PublicAPIRoute = "{instanceId}/{id}",
                    ReturnType = nameof(Certify.Models.Config.DeploymentProviderDefinition),
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "id", "string" },
                        { "config", GetFormattedTypeName(typeof(Certify.Config.DeploymentTaskConfig)) }
                    },
                    RequiredPermissions = [new(ResourceTypes.DeploymentTask, StandardResourceActions.DeploymentTaskListProviders)]
                },
                new()
                 {
                     OperationName = "GetTargetIPAddresses",
                     OperationMethod = HttpGet,
                     Comment = "Get list of IP addresses available on the target for service binding (IIS, nginx etc)",
                     UseManagementAPI = true,
                     ManagementHubCommandType = Models.Hub.ManagementHubCommands.GetTargetIPAddresses,
                     PublicAPIController = "Target",
                     PublicAPIRoute = "{instanceId}/ipaddresses",
                     ReturnType = "ICollection<IPAddressOption>",
                     Params = new Dictionary<string, string>
                     {
                         { "instanceId", "string" }
                     },
                     RequiredPermissions = [new(ResourceTypes.Target, StandardResourceActions.TargetIPAddressesList)]
                 },
                new()
                {
                    OperationName = "GetTargetServiceTypes",
                    OperationMethod = HttpGet,
                    Comment = "Get Service Types present on instance (IIS, nginx etc)",
                    UseManagementAPI = true,
                    ManagementHubCommandType = Models.Hub.ManagementHubCommands.GetTargetServiceTypes,
                    PublicAPIController = "Target",
                    PublicAPIRoute = "{instanceId}/types",
                    ReturnType = "ICollection<string>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.Target, StandardResourceActions.TargetTypesList)]
                },
                new()
                {
                    OperationName = "GetTargetServiceItems",
                    OperationMethod = HttpGet,
                    Comment = "Get Service items (sites) present on instance (IIS, nginx etc).",
                    UseManagementAPI = true,
                    ManagementHubCommandType = Models.Hub.ManagementHubCommands.GetTargetServiceItems,
                    PublicAPIController = "Target",
                    PublicAPIRoute = "{instanceId}/{serviceType}/items",
                    ReturnType = "ICollection<SiteInfo>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "serviceType", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.Target, StandardResourceActions.TargetServiceItemsList)]
                },
                new()
                {
                    OperationName = "GetTargetServiceItemIdentifiers",
                    OperationMethod = HttpGet,
                    Comment = "Get Service item identifiers (domains on a website etc) present on instance (IIS, nginx etc)",
                    UseManagementAPI = true,
                    ManagementHubCommandType = Models.Hub.ManagementHubCommands.GetTargetServiceItemIdentifiers,
                    PublicAPIController = "Target",
                    PublicAPIRoute = "{instanceId}/{serviceType}/item/{itemId}/identifiers",
                    ReturnType = "ICollection<DomainOption>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "serviceType", "string" },
                        { "itemId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.Target, StandardResourceActions.TargetServiceItemIdentifiersList)]
                },
                new()
                {
                    OperationName = "GetChallengeProviders",
                    OperationMethod = HttpGet,
                    Comment = "Get Dns Challenge Providers",
                    UseManagementAPI = true,
                    PublicAPIController = "ChallengeProvider",
                    PublicAPIRoute = "{instanceId}",
                    ReturnType = "ICollection<Certify.Models.Config.ChallengeProviderDefinition>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ChallengeProvider, StandardResourceActions.ChallengeProviderList)]
                },
                new()
                {
                    OperationName = "GetDnsZones",
                    OperationMethod = HttpGet,
                    Comment = "Get List of Zones with the current DNS provider and credential",
                    UseManagementAPI = true,
                    PublicAPIController = "ChallengeProvider",
                    PublicAPIRoute = "{instanceId}/dnszones/{providerTypeId}/{credentialId}",
                    ReturnType = "Certify.Models.Providers.DnsZoneQueryResult",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "providerTypeId", "string" },
                        { "credentialId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ChallengeProvider, StandardResourceActions.ChallengeProviderDnsZonesList)]
                },
                new()
                {
                    OperationName = "ExecuteDeploymentTask",
                    OperationMethod = HttpGet,
                    Comment = "Execute Deployment Task",
                    UseManagementAPI = true,
                    PublicAPIController = "DeploymentTask",
                    PublicAPIRoute = "{instanceId}/execute/{managedCertificateId}/{taskId}",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "managedCertificateId", "string" },
                        { "taskId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.DeploymentTask, StandardResourceActions.DeploymentTaskExecute)],
                    ManagedItemIdParam = "managedCertificateId"
                },
                new()
                {
                    OperationName = "ValidateDeploymentTask",
                    OperationMethod = HttpPost,
                    Comment = "Validate a deployment task configuration for a managed certificate, which may not be saved yet, using the task provider's own checks",
                    UseManagementAPI = true,
                    PublicAPIController = "DeploymentTask",
                    PublicAPIRoute = "{instanceId}/validate",
                    ReturnType = "ICollection<Certify.Models.Config.ActionResult>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "info", GetFormattedTypeName(typeof(Certify.Models.Utils.DeploymentTaskValidationInfo)) }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)],
                    ScopeCheck = "CheckSubmittedDeploymentTask(_client, _mgmtAPI, \"{action}\", instanceId, info)"
                },
                new()
                {
                    OperationName = "AddManagedCertificate",
                    OperationMethod = HttpPost,
                    Comment = "Add or update a managed certificate using a simplified public request model",
                    UseManagementAPI = true,
                    PublicAPIController = null, // implemented manually in CertificateController to support custom request mapping
                    ReturnType = nameof(ManagedCertificateSummary),
                    Params = new Dictionary<string, string>
                    {
                        { "request", nameof(ManagedCertificateAddRequest) }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemUpdate)]
                },
                new()
                {
                    OperationName = "RemoveManagedCertificate",
                    OperationMethod = HttpDelete,
                    Comment = "Remove Managed Certificate",
                    UseManagementAPI = true,
                    PublicAPIController = "Certificate",
                    PublicAPIRoute = "{instanceId}/settings/{managedCertId}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "managedCertId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemDelete)],
                    ManagedItemIdParam = "managedCertId"
                },
                new()
                {
                    OperationName = "PerformInstanceExport",
                    OperationMethod = HttpPost,
                    Comment = "Perform an export of all settings",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "api/v1/{instanceId}/migration/export",
                    ReturnType =  GetFormattedTypeName(typeof(Models.Config.Migration.ImportExportPackage)),
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "exportRequest",  GetFormattedTypeName(typeof(Certify.Models.Config.Migration.ExportRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceExport)]
                },
                new()
                {
                    OperationName = "PerformInstanceImport",
                    OperationMethod = HttpPost,
                    Comment = "Perform an import of all settings",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "api/v1/{instanceId}/migration/import",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "importRequest",  GetFormattedTypeName(typeof(Certify.Models.Config.Migration.ImportRequest)) } },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstanceImport)],
                    ScopeCheck = "CheckInstanceImport(_client, _mgmtAPI, \"{resourceType}\", \"{action}\", instanceId, importRequest)"
                },
                new()
                {
                    OperationName = "GetInstanceStatusItems",
                    OperationMethod = HttpGet,
                    Comment = "Get instance status items",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/status",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemStatusList)]
                },
                new()
                {
                    OperationName = "GetDataStoreProviders",
                    OperationMethod = HttpGet,
                    Comment = "Get datastore providers for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore/providers",
                    ReturnType = "ICollection<ProviderDefinition>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigList)]
                },
                new()
                {
                    OperationName = "GetDataStores",
                    OperationMethod = HttpGet,
                    Comment = "Get datastore connections for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore",
                    ReturnType = "ICollection<Certify.Shared.DataStoreConnection>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigList)]
                },
                new()
                {
                    OperationName = "TestDataStore",
                    OperationMethod = HttpPost,
                    Comment = "Test datastore connection and schema for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore/test",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "dataStore", "Certify.Shared.DataStoreConnection" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigList)]
                },
                new()
                {
                    OperationName = "ApplyDataStoreSchemaMigrations",
                    OperationMethod = HttpPost,
                    Comment = "Create or upgrade the datastore database schema for a managed instance. Requires a connection whose credentials have schema modification rights.",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore/schema/migrate",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "dataStore", "Certify.Shared.DataStoreConnection" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigUpdate)]
                },
                new()
                {
                    OperationName = "UpdateDataStore",
                    OperationMethod = HttpPost,
                    Comment = "Add or update datastore connection for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "dataStore", "Certify.Shared.DataStoreConnection" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigUpdate)]
                },
                new()
                {
                    OperationName = "SetDefaultDataStore",
                    OperationMethod = HttpPost,
                    Comment = "Set default datastore for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore/default/{dataStoreId}",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "dataStoreId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigUpdate)]
                },
                new()
                {
                    OperationName = "CopyDataStoreToTarget",
                    OperationMethod = HttpPost,
                    Comment = "Copy datastore contents from source to target for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore/migrate/{sourceId}/{destId}",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "sourceId", "string" },
                        { "destId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigUpdate)]
                },
                new()
                {
                    OperationName = "RemoveDataStore",
                    OperationMethod = HttpPost,
                    Comment = "Remove datastore connection for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/datastore/delete/{dataStoreId}",
                    ReturnType = "ICollection<ActionStep>",
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "dataStoreId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigUpdate)]
                },
                new()
                {
                    OperationName = "GetSystemLogFiles",
                    OperationMethod = HttpGet,
                    Comment = "Get recent system log files for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/logs",
                    ReturnType = $"ICollection<{nameof(SystemLogFileInfo)}>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemLogList)]
                },
                new()
                {
                    OperationName = "GetSystemLog",
                    OperationMethod = HttpGet,
                    Comment = "Get system log content for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/logs/content/{logName}/{maxLines?}",
                    ReturnType = "ICollection<string>",
                    Params = new Dictionary<string, string> { { "instanceId", "string" }, { "logName", "string" }, { "maxLines", "int" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemLogList)]
                },
                new()
                {
                    OperationName = "GetServiceConfig",
                    OperationMethod = HttpGet,
                    Comment = "Get service config for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/serviceconfig",
                    ReturnType = "Certify.Shared.ServiceConfig",
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigList)]
                },
                new()
                {
                    OperationName = "GetServiceCoreSettings",
                    OperationMethod = HttpGet,
                    Comment = "Get core settings for a managed instance",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/coresettings",
                    ReturnType = nameof(Preferences),
                    Params = new Dictionary<string, string> { { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemCoreSettingsList)]
                },
                new()
                {
                    OperationName = "UpdateServiceConfig",
                    OperationMethod = HttpPost,
                    Comment = "Update instance service config",
                    UseManagementAPI = true,
                    PublicAPIController = "System",
                    PublicAPIRoute = "{instanceId}/system/serviceconfig",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "instanceId", "string" },
                        { "config", "Certify.Shared.ServiceConfig" }
                    },
                    RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemServiceConfigUpdate)]
                },
                 new()
                 {
                     OperationName = "UpdateServiceCoreSettings",
                     OperationMethod = HttpPost,
                     Comment = "Update instance service core settings",
                     UseManagementAPI = true,
                     PublicAPIController = "System",
                     PublicAPIRoute = "{instanceId}/system/coresettings",
                     ReturnType = actionResultTypeName,
                     Params = new Dictionary<string, string>
                     {
                         { "instanceId", "string" },
                         { "prefs", "Certify.Models.Preferences" }
                     },
                     RequiredPermissions = [new(ResourceTypes.System, StandardResourceActions.SystemCoreSettingsUpdate)]
                 },
                // Tag Categories
                new()
                {
                    OperationName = "GetTagCategories",
                    OperationMethod = HttpGet,
                    Comment = "Get all tag categories",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "categories",
                    ServiceAPIRoute = "tags/categories",
                    ReturnType = "ICollection<Certify.Models.Hub.TagCategory>",
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagList)]
                },
                new()
                {
                    OperationName = "GetTagCategory",
                    OperationMethod = HttpGet,
                    Comment = "Get a tag category by key",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "categories/{categoryKey}",
                    ServiceAPIRoute = "tags/categories/{categoryKey}",
                    ReturnType = "Certify.Models.Hub.TagCategory",
                    Params = new Dictionary<string, string> { { "categoryKey", "string" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagList)]
                },
                new()
                {
                    OperationName = "AddOrUpdateTagCategory",
                    OperationMethod = HttpPost,
                    Comment = "Add or update a tag category",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "categories",
                    ServiceAPIRoute = "tags/categories",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "category", GetFormattedTypeName(typeof(Certify.Models.Hub.TagCategory)) } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagUpdate)]
                },
                new()
                {
                    OperationName = "DeleteTagCategory",
                    OperationMethod = HttpDelete,
                    Comment = "Delete a tag category",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "categories/{categoryKey}",
                    ServiceAPIRoute = "tags/categories/{categoryKey}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "categoryKey", "string" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagDelete)]
                },

                // Tag Values
                new()
                {
                    OperationName = "GetTagValues",
                    OperationMethod = HttpGet,
                    Comment = "Get tag values (optional category filter)",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "values",
                    ServiceAPIRoute = "tags/values",
                    ReturnType = "ICollection<Certify.Models.Hub.TagValue>",
                    Params = new Dictionary<string, string> { { "categoryKey", "string" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagList)]
                },
                new()
                {
                    OperationName = "GetOrCreateTagValue",
                    OperationMethod = HttpPost,
                    Comment = "Get or create a tag value",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "values",
                    ServiceAPIRoute = "tags/values",
                    ReturnType = "Certify.Models.Hub.TagValue",
                    Params = new Dictionary<string, string> { { "request", "Certify.Models.Hub.TagValueRequest" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagAdd)]
                },
                new()
                {
                    OperationName = "UpdateTagValue",
                    OperationMethod = HttpPost,
                    Comment = "Update a tag value",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "values/update",
                    ServiceAPIRoute = "tags/values/update",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "request", "Certify.Models.Hub.TagValueUpdateRequest" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagUpdate)]
                },
                new()
                {
                    OperationName = "DeleteTagValue",
                    OperationMethod = HttpDelete,
                    Comment = "Delete a tag value",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "values/{valueId}",
                    ServiceAPIRoute = "tags/values/{valueId}",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "valueId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagDelete)]
                },
                new()
                {
                    OperationName = "MergeTagValues",
                    OperationMethod = HttpPost,
                    Comment = "Merge tag values",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "values/merge",
                    ServiceAPIRoute = "tags/values/merge",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "request", "Certify.Models.Hub.TagValueMergeRequest" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagUpdate)]
                },

                // Item Tags
                new()
                {
                    OperationName = "GetAllHubItemTags",
                    OperationMethod = HttpGet,
                    Comment = "Get all item tags",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "items",
                    ServiceAPIRoute = "tags/items",
                    ReturnType = "ICollection<Certify.Models.Hub.ItemTag>",
                    Params = new Dictionary<string, string> { { "categoryKey", "string" }, { "value", "string" }, { "itemType", "string" }, { "instanceId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagList)],
                    ResultFilter = "FilterItemTagsInScope(_client, result)"
                },
                new()
                {
                    OperationName = "GetHubItemTags",
                    OperationMethod = HttpGet,
                    Comment = "Get tags for an item",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "items/{itemType}/{itemId}",
                    ServiceAPIRoute = "tags/items/{itemType}/{itemId}",
                    ReturnType = "ICollection<Certify.Models.Hub.TagSummary>",
                    Params = new Dictionary<string, string> { { "itemType", "string" }, { "itemId", "string" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagList)],
                    ResultFilter = "FilterItemTagSummariesInScope(_client, result)"
                },
                new()
                {
                    OperationName = "AddHubItemTags",
                    OperationMethod = HttpPost,
                    Comment = "Add tags to items",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "items",
                    ServiceAPIRoute = "tags/items",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "tags", "ICollection<Certify.Models.Hub.ItemTag>" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagAdd)]
                },
                new()
                {
                    OperationName = "RemoveHubItemTags",
                    OperationMethod = HttpDelete,
                    Comment = "Remove item tags by id",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "items",
                    ServiceAPIRoute = "tags/items",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string> { { "tagIds", "ICollection<string>" } },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagDelete)]
                },
                new()
                {
                    OperationName = "BulkTagOperation",
                    OperationMethod = HttpPost,
                    Comment = "Bulk add/remove tags",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "items/bulk",
                    ServiceAPIRoute = "tags/items/bulk",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "request", "Certify.Models.Hub.BulkTagOperationRequest" }
                    },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagUpdate)]
                },
                new()
                {
                    OperationName = "PreviewTagScope",
                    OperationMethod = HttpPost,
                    Comment = "Preview resources matching tag scopes",
                    PublicAPIController = "Tag",
                    PublicAPIRoute = "scope-preview",
                    ServiceAPIRoute = "tags/scope-preview",
                    ReturnType = "Certify.Models.Hub.ScopePreviewResult",
                    Params = new Dictionary<string, string>
                    {
                        { "request", "Certify.Models.Hub.ScopePreviewRequest" }
                    },
                    RequiredPermissions = [new(ResourceTypes.Tag, StandardResourceActions.TagList)],
                    ResultFilter = "LimitScopePreviewToCaller(_client, result)"
                },

                // hub activity history and overview, answered by the hub from what it has recorded and cached. Each
                // result is limited to the items (and instances) the caller may see
                new()
                {
                    OperationName = "GetActivity",
                    OperationMethod = HttpPost,
                    Comment = "Query the hub activity feed, newest first",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "query",
                    ReturnType = "Certify.Models.Hub.ActivityQueryResult",
                    Params = new Dictionary<string, string>
                    {
                        { "query", "Certify.Models.Hub.ActivityQuery" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    OperationName = "GetActivityTotals",
                    OperationMethod = HttpPost,
                    Comment = "Get daily totals of certificate request outcomes and deferred renewals",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "totals",
                    ReturnType = "ICollection<Certify.Models.Hub.ActivityDailyTotal>",
                    Params = new Dictionary<string, string>
                    {
                        { "query", "Certify.Models.Hub.ActivityTotalsQuery" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    OperationName = "GetRequestRuns",
                    OperationMethod = HttpPost,
                    Comment = "Query certificate request run history, newest first",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "runs",
                    ReturnType = "Certify.Models.Hub.RequestRunQueryResult",
                    Params = new Dictionary<string, string>
                    {
                        { "query", "Certify.Models.Hub.RequestRunQuery" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    OperationName = "GetRequestRun",
                    OperationMethod = HttpGet,
                    Comment = "Get a certificate request run with its stages and messages",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "runs/{runId}",
                    ReturnType = "Certify.Models.Hub.RequestRun",
                    Params = new Dictionary<string, string>
                    {
                        { "runId", "string" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    OperationName = "GetAttentionItems",
                    OperationMethod = HttpPost,
                    Comment = "Get the certificates and instances which need attention",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "attention",
                    ReturnType = "ICollection<Certify.Models.Hub.AttentionItem>",
                    Params = new Dictionary<string, string>
                    {
                        { "filter", "Certify.Models.Hub.HubViewFilter" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    // snoozing hides the entry for everyone, so the hub also requires the right to update the
                    // certificate (or for an instance entry, the instance) it is about
                    OperationName = "SnoozeAttentionItem",
                    OperationMethod = HttpPost,
                    Comment = "Snooze an entry needing attention until a time, or end its snooze when no time is given",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "attention/snooze",
                    ReturnType = actionResultTypeName,
                    Params = new Dictionary<string, string>
                    {
                        { "request", "Certify.Models.Hub.AttentionSnoozeRequest" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    OperationName = "GetUpcomingRenewals",
                    OperationMethod = HttpPost,
                    Comment = "Get the renewals planned over the coming days, and certificates expiring before a renewal is planned",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "upcoming",
                    ReturnType = "Certify.Models.Hub.UpcomingRenewals",
                    Params = new Dictionary<string, string>
                    {
                        { "query", "Certify.Models.Hub.UpcomingRenewalsQuery" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
                new()
                {
                    OperationName = "GetInstanceConnectionHistory",
                    OperationMethod = HttpPost,
                    Comment = "Get when each managed instance was connected, not responding or disconnected over a period",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "instances/connections",
                    ReturnType = "ICollection<Certify.Models.Hub.InstanceConnectionHistory>",
                    Params = new Dictionary<string, string>
                    {
                        { "query", "Certify.Models.Hub.InstanceConnectionQuery" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedInstance, StandardResourceActions.ManagementHubInstancesList)]
                },
                new()
                {
                    OperationName = "GetStatusSummaryBaseline",
                    OperationMethod = HttpPost,
                    Comment = "Get the certificate status counts as they stood about a day ago, to compare with the current counts",
                    UseManagementAPI = true,
                    PublicAPIController = "Activity",
                    PublicAPIRoute = "summary/baseline",
                    ReturnType = "Certify.Models.Hub.StatusSummaryBaseline",
                    Params = new Dictionary<string, string>
                    {
                        { "filter", "Certify.Models.Hub.HubViewFilter" }
                    },
                    RequiredPermissions = [new(ResourceTypes.ManagedItem, StandardResourceActions.ManagedItemList)]
                },
            };
        }
    }
}
