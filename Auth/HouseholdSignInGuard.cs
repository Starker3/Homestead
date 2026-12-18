using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// Homestead: a household profile account never signs in on its own.
    /// <para>
    /// A profile account (a user that is some other account's sub-profile in
    /// <see cref="PluginConfiguration.Mappings"/>) gets a session only through
    /// <c>/plugins/homestead/switch</c>, called with its main account's sign-in. That route
    /// mints the session with <see cref="ISessionManager.AuthenticateDirect"/>, which never
    /// asks an authentication provider, so it is not affected by anything here.
    /// </para>
    /// <para>
    /// This is one global MVC action filter on Jellyfin's own routes. It refuses, for a
    /// profile account: signing in by name or id, signing in with a Quick Connect secret that
    /// was approved for it, approving a Quick Connect code as it or from it, changing or
    /// resetting its password (unless an administrator does it), and starting or redeeming a
    /// "forgot password" PIN. Every other account, and every other route, passes through
    /// untouched.
    /// </para>
    /// </summary>
    public sealed class HouseholdSignInGuard : IAsyncActionFilter
    {
        /// <summary>Jellyfin's controllers whose actions this filter looks at.</summary>
        internal const string UserControllerType = "Jellyfin.Api.Controllers.UserController";

        internal const string QuickConnectControllerType = "Jellyfin.Api.Controllers.QuickConnectController";

        /// <summary>Jellyfin's refusal text on its password route, reused word for word.</summary>
        internal const string PasswordRefusal = "User is not allowed to update the password.";

        internal const string QuickConnectRefusal =
            "A household profile can't approve or use Quick Connect. Sign in to the main account instead.";

        internal const string ForgotPasswordRefusal =
            "A household profile has no password to reset. It is opened from its main account.";

        /// <summary>What the sign-in routes answer: the same as a wrong password.</summary>
        internal const string SignInRefusal = "Invalid username or password entered.";

        /// <summary>The Jellyfin routes this filter guards.</summary>
        internal enum Route
        {
            None,

            /// <summary><c>POST /Users/AuthenticateByName</c>.</summary>
            SignInByName,

            /// <summary><c>POST /Users/{userId}/Authenticate</c> (obsolete, still served).</summary>
            SignInById,

            /// <summary><c>POST /Users/AuthenticateWithQuickConnect</c>.</summary>
            QuickConnectSignIn,

            /// <summary><c>POST /QuickConnect/Authorize</c>.</summary>
            QuickConnectAuthorize,

            /// <summary><c>POST /Users/Password</c> and <c>POST /Users/{userId}/Password</c>.</summary>
            Password,

            /// <summary><c>POST /Users/ForgotPassword</c>.</summary>
            ForgotPassword,

            /// <summary><c>POST /Users/ForgotPassword/Pin</c>.</summary>
            ForgotPasswordPin,
        }

        /// <summary>
        /// Jellyfin 12.4's action names for each guarded route, by controller. Checked against
        /// the running server at start-up by <see cref="CheckJellyfinRoutes"/>.
        /// </summary>
        internal static readonly IReadOnlyDictionary<(string Controller, string Action), Route> Routes =
            new Dictionary<(string, string), Route>
            {
                [(UserControllerType, "AuthenticateUserByName")] = Route.SignInByName,
                [(UserControllerType, "AuthenticateUser")] = Route.SignInById,
                [(UserControllerType, "AuthenticateWithQuickConnect")] = Route.QuickConnectSignIn,
                [(UserControllerType, "UpdateUserPassword")] = Route.Password,
                [(UserControllerType, "UpdateUserPasswordLegacy")] = Route.Password,
                [(UserControllerType, "ForgotPassword")] = Route.ForgotPassword,
                [(UserControllerType, "ForgotPasswordPin")] = Route.ForgotPasswordPin,
                [(QuickConnectControllerType, "AuthorizeQuickConnect")] = Route.QuickConnectAuthorize,
            };

        /// <summary>
        /// The parameters of each guarded action this filter reads, by name, and for a request
        /// body the property it reads. Checked against the running server at start-up.
        /// </summary>
        internal static readonly IReadOnlyList<(string Action, string Parameter, string? Property)> ReadArguments =
            new[]
            {
                ("AuthenticateUserByName", "request", (string?)"Username"),
                ("AuthenticateUser", "userId", null),
                ("UpdateUserPassword", "userId", null),
                ("UpdateUserPasswordLegacy", "userId", null),
                ("ForgotPassword", "forgotPasswordRequest", "EnteredUsername"),
                ("AuthorizeQuickConnect", "userId", null),
            };

        private readonly IUserManager _users;
        private readonly ISessionManager _sessions;
        private readonly IApplicationPaths _paths;
        private readonly ILogger<HouseholdSignInGuard> _logger;

        public HouseholdSignInGuard(
            IUserManager users,
            ISessionManager sessions,
            IApplicationPaths paths,
            ILogger<HouseholdSignInGuard> logger)
        {
            _users = users;
            _sessions = sessions;
            _paths = paths;
            _logger = logger;
        }

        /// <summary>Which guarded route, if any, <paramref name="action"/> is.</summary>
        internal static Route Classify(ActionDescriptor? action)
        {
            if (action is not ControllerActionDescriptor c || c.ControllerTypeInfo == null)
            {
                return Route.None;
            }

            return Routes.TryGetValue((c.ControllerTypeInfo.FullName ?? string.Empty, c.ActionName), out var route)
                ? route
                : Route.None;
        }

        /// <summary>
        /// True when <paramref name="userId"/> is a household profile account: any of its
        /// mapping rows names another main account (<see cref="ProfilesBaseController.IsSubProfileCaller"/>),
        /// or it is a retired profile that lost its row (<paramref name="retired"/>). A main
        /// account's own row, a row with an empty main, and an account with no row are not.
        /// </summary>
        internal static bool IsProfileAccount(IReadOnlyList<ProfileMapping> mappings, ICollection<Guid> retired, Guid userId)
            => userId != Guid.Empty
               && (retired.Contains(userId) || ProfilesBaseController.IsSubProfileCaller(mappings, userId));

        /// <summary>
        /// The sign-in guard rule before a guarded route runs, as a pure function. True means refuse.
        /// <paramref name="target"/> is the account the route acts on: the one signing in, the
        /// one a Quick Connect code is approved for, or the one whose password changes.
        /// </summary>
        internal static bool Refuses(
            Route route,
            IReadOnlyList<ProfileMapping> mappings,
            ICollection<Guid> retired,
            Guid caller,
            Guid target)
        {
            switch (route)
            {
                case Route.SignInByName:
                case Route.SignInById:
                case Route.QuickConnectSignIn:
                case Route.ForgotPassword:
                // Round 2 (coordinator's ruling): administrators too. A profile has no
                // password anyone needs; Homestead's own provisioning sets it through
                // IUserManager, not through Jellyfin's routes.
                case Route.Password:
                    return IsProfileAccount(mappings, retired, target);

                case Route.QuickConnectAuthorize:
                    return IsProfileAccount(mappings, retired, caller) || IsProfileAccount(mappings, retired, target);

                default:
                    return false;
            }
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var route = Classify(context.ActionDescriptor);
            if (route == Route.None)
            {
                await next().ConfigureAwait(false);
                return;
            }

            var snapshot = ProfilesBaseController.ReadConfigSnapshot();
            var mappings = (IReadOnlyList<ProfileMapping>?)snapshot?.Mappings ?? Array.Empty<ProfileMapping>();
            var retired = (ICollection<Guid>?)snapshot?.RetiredProfileUserIds?.ToHashSet() ?? new HashSet<Guid>();

            // No early way out when there are no households the
            // first profile's account is made before any mapping exists, and its temporary
            // name is refused below whatever the configuration holds.
            var caller = CallerId(context.HttpContext.User);

            var tempRefusal = RefuseTemporaryAccount(route, context, caller);
            if (tempRefusal != null)
            {
                _logger.LogWarning(
                    "Homestead: refused {Route} for a profile account that is still being created.",
                    route);
                if (route == Route.SignInByName || route == Route.SignInById)
                {
                    throw new AuthenticationException(SignInRefusal);
                }

                context.Result = tempRefusal;
                return;
            }

            Guid target;
            switch (route)
            {
                case Route.SignInByName:
                    // If the name can't be read, the check after the action still applies.
                    target = UserIdByName(ReadString(context, "request", "Username"));
                    break;

                case Route.ForgotPassword:
                {
                    if (!TryReadString(context, "forgotPasswordRequest", "EnteredUsername", out var name))
                    {
                        // Fail closed: Jellyfin's request no longer has the field this reads,
                        // so a reset we can't attribute is not started. (The start-up check
                        // reports this too.)
                        _logger.LogError("Homestead: could not read the user name on a forgot-password request; refused.");
                        context.Result = Forbidden(ForgotPasswordRefusal);
                        return;
                    }

                    // A missing name is Jellyfin's to answer.
                    target = UserIdByName(name);
                    break;
                }

                case Route.SignInById:
                case Route.Password:
                case Route.QuickConnectAuthorize:
                    target = ReadGuid(context, "userId") ?? caller;
                    break;

                default:
                    target = Guid.Empty;
                    break;
            }

            if (Refuses(route, mappings, retired, caller, target))
            {
                var who = IsProfileAccount(mappings, retired, target) ? target : caller;
                _logger.LogWarning(
                    "Homestead: refused {Route} for household profile account {UserId}: a profile is only opened from its main account (/plugins/homestead/switch).",
                    route,
                    who);
                switch (route)
                {
                    case Route.SignInByName:
                    case Route.SignInById:
                        // Exactly Jellyfin's answer to a wrong password: a 401 from its
                        // exception middleware. No hint that the name is a profile account.
                        throw new AuthenticationException(SignInRefusal);
                    case Route.QuickConnectAuthorize:
                        context.Result = Forbidden(QuickConnectRefusal);
                        return;
                    case Route.ForgotPassword:
                        // Exactly Jellyfin's answer to any name, with no
                        // reset started: no hint that the name is a profile account.
                        context.Result = new ObjectResult(UniformForgotPasswordAnswer(
                            ReadString(context, "forgotPasswordRequest", "EnteredUsername") ?? string.Empty))
                        {
                            DeclaredType = typeof(ForgotPasswordResult),
                        };
                        return;
                    default:
                        context.Result = Forbidden(PasswordRefusal);
                        return;
                }
            }

            var executed = await next().ConfigureAwait(false);
            if (executed.Exception != null && !executed.ExceptionHandled)
            {
                return;
            }

            switch (route)
            {
                case Route.SignInByName:
                case Route.SignInById:
                case Route.QuickConnectSignIn:
                    await RefuseProfileSessionAsync(route, executed, mappings, retired).ConfigureAwait(false);
                    RecordMadeFor(context, executed);
                    break;
                case Route.ForgotPasswordPin:
                    await RelockRedeemedProfilesAsync(executed, mappings, retired).ConfigureAwait(false);
                    break;
            }
        }

        /// <summary>
        /// 1.1.14 (code review of 1.1.13): a sign-in that made a session records the app it was made
        /// for, once, by the token's hash (Auth.MainSessionLocks): the web lock's Starkfin exemption
        /// reads only this. Never throws.
        /// </summary>
        private void RecordMadeFor(ActionExecutingContext context, ActionExecutedContext executed)
        {
            try
            {
                if (executed.Result is not ObjectResult { Value: AuthenticationResult result } || string.IsNullOrEmpty(result.AccessToken)) return;
                var client = result.SessionInfo?.Client;
                if (string.IsNullOrEmpty(client))
                {
                    var header = context.HttpContext.Request.Headers["Authorization"].ToString();
                    var m = System.Text.RegularExpressions.Regex.Match(header, "Client=\"([^\"]*)\"");
                    client = m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : null;
                }

                var config = Plugin.Instance?.Configuration;
                if (config == null) return;
                lock (ProfilesBaseController.ConfigLock)
                {
                    if (MainSessionLocks.RecordClient(config, result.AccessToken, client, DateTime.UtcNow)) Plugin.Instance?.SaveConfiguration();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not record the app a new session was made for.");
            }
        }

        /// <summary>
        /// The check that does not depend on reading the request: if a sign-in route produced
        /// a session for a profile account anyway (a name the pre-check could not read, a Quick
        /// Connect secret approved before this build), the session is signed out at once and
        /// the caller gets Jellyfin's sign-in refusal, with no token.
        /// </summary>
        private async Task RefuseProfileSessionAsync(Route route, ActionExecutedContext executed, IReadOnlyList<ProfileMapping> mappings, ICollection<Guid> retired)
        {
            if (executed.Result is not ObjectResult { Value: AuthenticationResult result }
                || result.User == null)
            {
                return;
            }

            // an account still being created (a temporary name) never keeps a session, even
            // when its name could not be read before the route ran.
            var temporary = ProfileAccountProvisioner.IsTempName(result.User.Name)
                            || ProfileAccountProvisioner.IsTempName(TryUserName(result.User.Id));
            if (!temporary && !IsProfileAccount(mappings, retired, result.User.Id))
            {
                return;
            }

            // 1.1.0 (owner, 7 Dec): a Quick Connect sign-in a Full profile approved through
            // Homestead, with the household PIN, completes once, on a device the profile is
            // allowed on, while the profile is still Full.
            if (!temporary && route == Route.QuickConnectSignIn && QuickConnectSignInAllowed(result, mappings))
            {
                _logger.LogInformation(
                    "Homestead: Quick Connect sign-in for household profile {UserId}, approved through Homestead with the household PIN.",
                    result.User.Id);
                return;
            }

            _logger.LogWarning(
                "Homestead: {Route} produced a session for household profile account {UserId}; it was signed out and refused.",
                route,
                result.User.Id);
            executed.Result = null;
            try
            {
                if (!string.IsNullOrEmpty(result.AccessToken))
                {
                    await _sessions.Logout(result.AccessToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogCritical(
                    ex,
                    "Homestead: could not sign out the session just made for profile account {UserId}. Sign it out in Dashboard > Devices.",
                    result.User.Id);
            }

            throw new AuthenticationException(SignInRefusal);
        }

        /// <summary>
        /// Whether a Quick Connect sign-in that opens profile <c>result.User</c> may stand: the
        /// profile is Full now, the device is one it is allowed on, and an approval made
        /// through Homestead is left to use (used up here).
        /// </summary>
        internal static bool QuickConnectSignInAllowed(AuthenticationResult result, IReadOnlyList<ProfileMapping> mappings)
        {
            var userId = result.User?.Id ?? Guid.Empty;
            var rows = mappings.Where(m => m != null && m.ProfileUserId == userId).ToList();
            if (rows.Count == 0 || rows.Any(m => ProfileTypes.Of(m) != ProfileTypes.Full)) return false;
            // never while the main account is turned off.
            if (rows.Any(m => DisabledMainAccounts.IsOff(m.MasterUserId))) return false;
            return QuickConnectAllowances.TryUse(userId, DateTime.UtcNow);
        }

        /// <summary>
        /// A "forgot password" PIN made before this build could still be redeemed for a profile
        /// account, which sets its password to the PIN. Such an account gets a fresh random
        /// password straight away and is left out of the answer; if nobody else was reset, the
        /// answer is Jellyfin's own "no such PIN" (404).
        /// </summary>
        private async Task RelockRedeemedProfilesAsync(ActionExecutedContext executed, IReadOnlyList<ProfileMapping> mappings, ICollection<Guid> retired)
        {
            if (executed.Result is not ObjectResult { Value: PinRedeemResult result } || result.UsersReset == null)
            {
                return;
            }

            var kept = new List<string>();
            foreach (var name in result.UsersReset)
            {
                var id = UserIdByName(name);
                if (!IsProfileAccount(mappings, retired, id) && !ProfileAccountProvisioner.IsTempName(name))
                {
                    kept.Add(name);
                    continue;
                }

                try
                {
                    await _users.ChangePassword(id, ProfilesController.NewProfilePassword()).ConfigureAwait(false);
                    _logger.LogWarning(
                        "Homestead: a forgot-password PIN reset household profile account {UserId}; it was given a new random password.",
                        id);
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(
                        ex,
                        "Homestead: a forgot-password PIN reset household profile account {UserId} and its random password could not be restored. It still cannot sign in by name.",
                        id);
                }
            }

            if (kept.Count == result.UsersReset.Length)
            {
                return;
            }

            if (kept.Count == 0)
            {
                executed.Result = null;
                throw new ResourceNotFoundException("No users found with a password reset request matching that pin.");
            }

            result.UsersReset = kept.ToArray();
        }

        /// <summary>
        /// the refusal for a route that acts on, or is called by, an
        /// account Homestead is still creating (<see cref="ProfileAccountProvisioner.TempNamePrefix"/>),
        /// or null. Such an account has no password for a moment, so nothing may sign in to it,
        /// approve Quick Connect for it, reset its password or change it.
        /// </summary>
        internal ActionResult? RefuseTemporaryAccount(Route route, ActionExecutingContext context, Guid caller)
        {
            switch (route)
            {
                case Route.SignInByName:
                    return ProfileAccountProvisioner.IsTempName(ReadString(context, "request", "Username"))
                        ? Forbidden(SignInRefusal)
                        : null;

                case Route.ForgotPassword:
                {
                    var name = ReadString(context, "forgotPasswordRequest", "EnteredUsername");
                    return ProfileAccountProvisioner.IsTempName(name)
                        ? new ObjectResult(UniformForgotPasswordAnswer(name ?? string.Empty)) { DeclaredType = typeof(ForgotPasswordResult) }
                        : null;
                }

                case Route.SignInById:
                case Route.Password:
                case Route.QuickConnectAuthorize:
                {
                    var target = ReadGuid(context, "userId") ?? caller;
                    var temporary = ProfileAccountProvisioner.IsTempName(TryUserName(target))
                                    || (route == Route.QuickConnectAuthorize && ProfileAccountProvisioner.IsTempName(TryUserName(caller)));
                    if (!temporary) return null;
                    return route switch
                    {
                        Route.SignInById => Forbidden(SignInRefusal),
                        Route.QuickConnectAuthorize => Forbidden(QuickConnectRefusal),
                        _ => Forbidden(PasswordRefusal),
                    };
                }

                default:
                    return null;
            }
        }

        private string? TryUserName(Guid id)
        {
            if (id == Guid.Empty) return null;
            try
            {
                return _users.GetUserById(id)?.Username;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not look up an account for the sign-in guard.");
                return null;
            }
        }

        private Guid UserIdByName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return Guid.Empty;
            }

            try
            {
                return _users.GetUserByName(name)?.Id ?? Guid.Empty;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Homestead: could not look up an account by name for the sign-in guard.");
                return Guid.Empty;
            }
        }

        private static ObjectResult Forbidden(string message)
            => new(message) { StatusCode = StatusCodes.Status403Forbidden };

        private static Guid CallerId(System.Security.Claims.ClaimsPrincipal? principal)
        {
            var value = principal?.FindFirst("Jellyfin-UserId")?.Value;
            return Guid.TryParse(value, out var id) ? id : Guid.Empty;
        }

        private static Guid? ReadGuid(ActionExecutingContext context, string argument)
            => context.ActionArguments.TryGetValue(argument, out var value) && value is Guid id && id != Guid.Empty
                ? id
                : null;

        /// <summary>
        /// A string property of a bound request body. Jellyfin's DTO types are not in its
        /// NuGet packages, so the property is read by name; <see cref="CheckJellyfinRoutes"/>
        /// confirms at start-up that the names are still there.
        /// </summary>
        private static string? ReadString(ActionExecutingContext context, string argument, string property)
            => TryReadString(context, argument, property, out var value) ? value : null;

        /// <summary>
        /// False only when the body is there but has no such property (Jellyfin changed). A
        /// missing body or a null value is true with a null <paramref name="value"/>.
        /// </summary>
        private static bool TryReadString(ActionExecutingContext context, string argument, string property, out string? value)
        {
            value = null;
            if (!context.ActionArguments.TryGetValue(argument, out var body) || body == null)
            {
                return true;
            }

            var info = body.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
            if (info == null)
            {
                return false;
            }

            value = info.GetValue(body) as string;
            return true;
        }

        /// <summary>
        /// What Jellyfin 12.4's default reset provider answers for any name, from anywhere:
        /// "a PIN file was written", with its path and a 30-minute expiry
        /// (<c>DefaultPasswordResetProvider.StartForgotPasswordProcess</c>). Nothing is written.
        /// </summary>
        internal ForgotPasswordResult UniformForgotPasswordAnswer(string enteredUsername)
            => new()
            {
                Action = ForgotPasswordAction.PinCode,
                PinExpirationDate = DateTime.UtcNow.AddMinutes(30),
                PinFile = System.IO.Path.Combine(_paths.ProgramDataPath, "passwordreset")
                    + enteredUsername.ToUpperInvariant().GetMD5().ToString("N", CultureInfo.InvariantCulture)
                    + ".json",
            };

        /// <summary>Jellyfin's API assembly, as loaded in this server.</summary>
        internal static Assembly? FindJellyfinApi()
            => AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Jellyfin.Api");

        /// <summary>True when MVC's global filters really contain this filter.</summary>
        internal static bool IsRegisteredIn(MvcOptions? mvc)
            => mvc?.Filters.Any(f => f is TypeFilterAttribute t && t.ImplementationType == typeof(HouseholdSignInGuard)
                                     || f is HouseholdSignInGuard) == true;

        /// <summary>
        /// Start-up check: the filter is in MVC's global filters, and every guarded action,
        /// every parameter it reads and every request property it reads still exist in the
        /// running Jellyfin. A missing one is logged as critical, because the filter would
        /// quietly stop guarding that route. Never throws: an action with an overload is fine
        /// as long as one of them still has the parameter.
        /// </summary>
        internal static IReadOnlyList<string> CheckJellyfinRoutes(Assembly? api, MvcOptions? mvc, ILogger logger)
        {
            var missing = new List<string>();
            try
            {
                if (!IsRegisteredIn(mvc))
                {
                    missing.Add("the filter itself in MVC's global filters (restart Jellyfin; another plugin may have replaced the filters)");
                }

                if (api == null)
                {
                    missing.Add("assembly Jellyfin.Api");
                }
                else
                {
                    var methods = new Dictionary<string, List<MethodInfo>>(StringComparer.Ordinal);
                    foreach (var ((controller, action), _) in Routes)
                    {
                        var found = api.GetType(controller, false)?
                            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .Where(m => m.Name == action)
                            .ToList() ?? new List<MethodInfo>();
                        if (found.Count == 0)
                        {
                            missing.Add(controller + "." + action);
                        }

                        methods[action] = found;
                    }

                    foreach (var (action, parameter, property) in ReadArguments)
                    {
                        if (!methods.TryGetValue(action, out var overloads) || overloads.Count == 0)
                        {
                            continue;
                        }

                        var match = overloads
                            .SelectMany(m => m.GetParameters())
                            .Where(p => p.Name == parameter)
                            .ToList();
                        if (match.Count == 0)
                        {
                            missing.Add(action + "(" + parameter + ")");
                        }
                        else if (property != null && !match.Any(p => p.ParameterType.GetProperty(property) != null))
                        {
                            missing.Add(action + "(" + parameter + "." + property + ")");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                missing.Add("the check itself (" + ex.GetType().Name + ")");
            }

            if (missing.Count == 0)
            {
                logger.LogInformation("Homestead: household sign-in guard is active on {Count} Jellyfin routes.", Routes.Count);
            }
            else
            {
                logger.LogCritical(
                    "Homestead: household sign-in guard is missing {Missing}. Profile accounts may be able to sign in on their own; do not use this build with this Jellyfin.",
                    string.Join(", ", missing));
            }

            return missing;
        }
    }
}
