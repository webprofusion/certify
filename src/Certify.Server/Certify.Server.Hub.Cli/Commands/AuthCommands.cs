using System.CommandLine;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Certify.Server.Hub.Cli.Cli;
using Certify.Server.Hub.Cli.Hub;

namespace Certify.Server.Hub.Cli.Commands
{
    internal static class AuthCommands
    {
        public static IEnumerable<Command> Create() => [CreateLogin(), CreateLogout(), CreateStatus()];

        private static Command CreateLogin()
        {
            var username = new Option<string?>("--username", "-u") { Description = "Username to sign in as." };
            var password = new Option<string?>("--password", "-p") { Description = "Password. Prefer --password-stdin or the prompt on shared machines, which keep it out of the process list." };
            var passwordStdin = new Option<bool>("--password-stdin") { Description = "Read the password from stdin." };

            var command = new Command("login", "Sign in to a hub with a username and password, saving the session in a profile. Hubs which only allow single sign on need an API token instead.")
            {
                username,
                password,
                passwordStdin
            };

            return command.WithAction(async (parseResult, cancellationToken) =>
            {
                var profiles = new ProfileStore();

                // the hub is found as for any other command, but signing in uses neither an API token nor the saved session
                var resolved = HubSettings.Resolve(
                    new HubCliInputs
                    {
                        Url = parseResult.GetValue(GlobalOptions.Url),
                        ProfileName = parseResult.GetValue(GlobalOptions.Profile),
                        Insecure = parseResult.GetValue(GlobalOptions.Insecure),
                        CaCertPath = parseResult.GetValue(GlobalOptions.CaCert)
                    },
                    name => name is HubSettings.ClientIdVariable or HubSettings.ClientSecretVariable ? null : Environment.GetEnvironmentVariable(name),
                    profiles.Get);

                var user = parseResult.GetValue(username);

                if (string.IsNullOrWhiteSpace(user))
                {
                    user = ConsoleIO.Prompt("Username");
                }

                var givenPassword = parseResult.GetValue(password);

                if (!string.IsNullOrEmpty(givenPassword) && parseResult.GetValue(passwordStdin))
                {
                    throw CliException.Usage("Use either --password or --password-stdin, not both.");
                }

                var secret = !string.IsNullOrEmpty(givenPassword) ? givenPassword
                    : parseResult.GetValue(passwordStdin) ? ConsoleIO.ReadStdinLine("password")
                    : ConsoleIO.PromptSecret("Password");

                var settings = new HubSettings
                {
                    BaseUri = resolved.BaseUri,
                    AuthMode = HubAuthMode.None,
                    ProfileName = resolved.ProfileName,
                    Insecure = resolved.Insecure,
                    CaCertPath = resolved.CaCertPath
                };

                using var connection = new HubConnection(settings, profiles);

                var request = JsonSerializer.Serialize(new LoginRequest { Username = user, Password = secret }, CliJsonContext.Default.LoginRequest);

                using var response = await connection.SendRawAsync(HttpMethod.Post, "api/v1/auth/login", request, authenticate: false, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw CliException.Authentication($"Sign in failed: {HubConnection.DescribeBody(body) ?? "invalid username or password"}");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw HubConnection.ErrorFromResponse(response, body);
                }

                var session = HubConnection.ParseSession(body);

                if (session == null)
                {
                    // the hub answers a sign in with the default password without tokens, until a new password is set
                    if (HubConnection.TryParseObject(body) is JsonObject refused && refused["isPasswordChangeRequired"]?.GetValueKind() == JsonValueKind.True)
                    {
                        throw CliException.Authentication("Sign in failed: this account still has the default password. Sign in to the hub in a browser to set a new one, or run 'certify-hub admin password-reset' on the hub machine.");
                    }

                    throw new CliException("The hub accepted the sign in but returned no session tokens.");
                }

                HubConnection.SaveSession(profiles, settings.ProfileName, settings.BaseUri, user, session);

                ConsoleIO.Info($"Signed in to {settings.BaseUri} as {session.Username ?? user} (profile '{settings.ProfileName}').");
                return ExitCodes.Success;
            });
        }

        private static Command CreateLogout()
        {
            var command = new Command("logout", "Forget the saved session for a profile.");

            return command.WithAction((parseResult, _) =>
            {
                var profileName = parseResult.GetValue(GlobalOptions.Profile) ?? ProfileStore.DefaultProfileName;

                ConsoleIO.Info(new ProfileStore().Delete(profileName)
                    ? $"Signed out (profile '{profileName}' removed)."
                    : $"No saved profile '{profileName}'.");

                return Task.FromResult(ExitCodes.Success);
            });
        }

        private static Command CreateStatus()
        {
            var command = new Command("status", "Show which hub and credentials are in use, and check them against the hub.");

            return command.WithAction(async (parseResult, cancellationToken) =>
            {
                using var connection = GlobalOptions.Connect(parseResult);
                var settings = connection.Settings;

                Console.Out.WriteLine($"Hub:            {settings.BaseUri}");

                var version = await connection.SendAsync(HttpMethod.Get, "api/v1/system/version", null, authenticate: false, cancellationToken);
                Console.Out.WriteLine($"Hub version:    {DescribeVersion(version)}");

                switch (settings.AuthMode)
                {
                    case HubAuthMode.ApiToken:
                        Console.Out.WriteLine($"Authentication: API token (client id {settings.ClientId})");
                        break;

                    case HubAuthMode.Login:
                        Console.Out.WriteLine($"Authentication: signed in as {settings.Profile?.Username} (profile '{settings.ProfileName}')");
                        break;

                    default:
                        Console.Out.WriteLine("Authentication: none");
                        return ExitCodes.AuthenticationRequired;
                }

                await connection.SendAsync(HttpMethod.Get, "api/v1/auth/status", null, authenticate: true, cancellationToken);

                if (settings.AuthMode == HubAuthMode.Login && connection.AccessTokenExpiry is DateTimeOffset expiry)
                {
                    Console.Out.WriteLine($"Session:        valid, access token renews at {expiry.ToLocalTime():g}");
                }
                else
                {
                    Console.Out.WriteLine("Credentials:    valid");
                }

                return ExitCodes.Success;
            });
        }

        private static string DescribeVersion(string body)
        {
            var node = HubConnection.TryParseObject(body);

            if (node?.GetValueKind() == JsonValueKind.Object)
            {
                var version = node["version"] ?? node["productVersion"];

                if (version?.GetValueKind() == JsonValueKind.String)
                {
                    return version.GetValue<string>();
                }
            }

            return body.Trim().Trim('"');
        }
    }
}
