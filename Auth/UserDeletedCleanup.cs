using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Homestead.Auth
{
    /// <summary>
    /// A user deleted in Jellyfin's Dashboard › Users (1.1.5). Its Homestead state
    /// is cleaned up at once, by the rules <c>admin/cleanup-orphans</c> applies, which need no
    /// administrator's judgement: its own row goes; when it was a household's main account, its
    /// profiles' rows go and those accounts are retired (turned off, signed out, and kept refused,
    /// as profile retirement retires a profile whose main is deleted), and its household's learnt menu
    /// items go. Devices are not touched, as in the clean-up. (1.1.6: there are no Homestead
    /// groups any more.)
    /// </summary>
    public sealed class UserDeletedCleanupConsumer : IEventConsumer<UserDeletedEventArgs>
    {
        private readonly IUserManager _users;
        private readonly ISessionManager _sessions;
        private readonly ILogger<UserDeletedCleanupConsumer> _logger;

        public UserDeletedCleanupConsumer(IUserManager users, ISessionManager sessions, ILogger<UserDeletedCleanupConsumer> logger)
        {
            _users = users;
            _sessions = sessions;
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task OnEvent(UserDeletedEventArgs eventArgs)
        {
            var deleted = eventArgs?.Argument?.Id ?? Guid.Empty;
            var config = Plugin.Instance?.Configuration;
            if (deleted == Guid.Empty || config == null) return;

            UserDeletedCleanup.Result result;
            lock (ProfilesBaseController.ConfigLock)
            {
                result = UserDeletedCleanup.Apply(config, deleted, id => id != deleted && _users.GetUserById(id) != null);
                if (result.Changed) Plugin.Instance?.SaveConfiguration();
            }

            if (!result.Changed) return;
            _logger.LogInformation(
                "Homestead: user {UserId} was deleted in Jellyfin: {Rows} profile row(s) removed, {Retired} profile account(s) retired.",
                deleted, result.RemovedRows, result.Retired.Count);
            await ProfileRetirement.EnforceAsync(_users, _sessions, result.Retired, _logger).ConfigureAwait(false);
        }
    }

    /// <summary>The configuration side of <see cref="UserDeletedCleanupConsumer"/>, testable on its own.</summary>
    internal static class UserDeletedCleanup
    {
        internal sealed class Result
        {
            public bool Changed { get; init; }

            public int RemovedRows { get; init; }

            public List<Guid> Retired { get; init; } = new();
        }

        /// <summary>
        /// Removes <paramref name="deleted"/>'s Homestead state from <paramref name="config"/>.
        /// <paramref name="exists"/> says whether another account is still in Jellyfin. Called with
        /// the configuration lock held.
        /// </summary>
        internal static Result Apply(PluginConfiguration config, Guid deleted, Func<Guid, bool> exists)
        {
            var mappings = config.Mappings ?? new List<ProfileMapping>();
            var before = mappings.ToList();
            var removedRows = mappings.RemoveAll(m => m != null && (m.ProfileUserId == deleted || m.MasterUserId == deleted));
            var retired = ProfileRetirement.Dropped(before, mappings).Where(id => id != deleted && exists(id)).ToList();
            ProfileRetirement.Record(config, retired);

            var removedItems = config.LearntMenuItems?.RemoveAll(i => i != null && i.MasterUserId == deleted) ?? 0;

            return new Result
            {
                Changed = removedRows + removedItems > 0,
                RemovedRows = removedRows,
                Retired = retired
            };
        }
    }
}
