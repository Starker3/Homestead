using Jellyfin.Plugin.Homestead.Auth;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Homestead
{
    /// <summary>
    /// Registers the plugin's hosted services with Jellyfin's DI container.
    /// Jellyfin discovers this class automatically from the plugin assembly.
    ///
    /// NOTE: IPluginServiceRegistrator requires a parameterless constructor.
    /// Do not add constructor parameters to this class.
    /// </summary>
    public class PluginServiceRegistrator : IPluginServiceRegistrator
    {
        /// <inheritdoc />
        public void RegisterServices(
            IServiceCollection serviceCollection,
            IServerApplicationHost applicationHost)
        {
            // ProfilesBootstrapTask runs at every server startup.
            //
            // It does NOT patch index.html in the default configuration, whatever this
            // comment used to say. Since 1.4.1 the default mode is Middleware, and
            // TryPatchIndex returns without touching the file unless an administrator has
            // explicitly chosen a mode that writes to it. The old wording here was the
            // written source of the most common false support report we get — an index.html
            // with no plugin tags in it is a HEALTHY install, not a failed injection.
            //
            // What the task actually does on every start: clean up DLLs left by a previous
            // update, and evaluate whether the configured mechanism is in place so the
            // dashboard can report it.
            serviceCollection.AddHostedService<ProfilesBootstrapTask>();

            // Serves index.html with the script tags already in it, so the file on disk does
            // not have to be modified at all. This call site is the reason the whole approach
            // works: Jellyfin invokes RegisterServices from ApplicationHost.Init, which runs
            // inside ConfigureServices, before the request pipeline is built — so an
            // IStartupFilter registered here is picked up like any other.
            serviceCollection.AddTransient<IStartupFilter, ProfilesStartupFilter>();
            ProfilesIndexMiddleware.IsRegistered = true;

            // Homestead: Homestead's PIN IAuthenticationProvider is not
            // registered. A PIN never signs anyone in through /Users/AuthenticateByName.

            // Homestead: a household profile account never signs in on
            // its own. One MVC action filter on Jellyfin's sign-in, Quick Connect and password
            // routes; /plugins/homestead/switch is not one of them and is unaffected.
            // Whether it took is checked at start-up through IOptions<MvcOptions>.
            serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<HouseholdSignInGuard>());

            // a main account turned off turns its profiles off too.
            // The watcher signs them out when it happens; the filter refuses any token of
            // theirs that is still about, on every route.
            serviceCollection.AddHostedService<DisabledMainAccountWatcher>();

            // 1.1.5 a user deleted in Dashboard › Users takes its Homestead rows
            // with it, by the orphan clean-up's rules (UserDeletedCleanup).
            serviceCollection.AddScoped<MediaBrowser.Controller.Events.IEventConsumer<Jellyfin.Data.Events.Users.UserDeletedEventArgs>, UserDeletedCleanupConsumer>();

            // 1.1.7 extra menu items no browser has seen for 90 days go at start-up.
            serviceCollection.AddHostedService<LearntMenuItemPrune>();

            serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<DisabledMainAccountFilter>());

            // 1.1.11: a main-account session the web locked when a profile was
            // opened from it is refused everywhere but Who's Watching's few routes.
            serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<MainSessionLockFilter>());
            serviceCollection.AddHostedService<MainSessionLockSweeper>();

            // 1.1.1: a Restricted profile uses only what's allowed, on every route,
            // decided by whose code handles it; "Change Kids' settings" opens managed sessions
            // that may change more, and the sweeper ends them.
            serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<RestrictedProfileGuard>());

            // no folder pictures for an account with content
            // restrictions, in any answer that carries Jellyfin's item DTOs.
            // safe library pictures for age-limited accounts.
            serviceCollection.AddSingleton<Jellyfin.Plugin.Homestead.LibraryArt.SafeArtHost>();
            serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<RestrictedArtworkFilter>());
            serviceCollection.Configure<MvcOptions>(options => options.Filters.Add<Jellyfin.Plugin.Homestead.LibraryArt.SafeArtImageFilter>());
            serviceCollection.AddHostedService<ManagedSessionSweeper>();

            // Notes which household a device belongs to, every time anyone signs in on it.
            //
            // Without this the sign-in-screen profile list cannot work on a television at
            // all: Jellyfin deletes its own Device row on logout, and Android TV logs out
            // before opening the picker. Homestead's record is the only one that survives.
            serviceCollection.AddHostedService<HomesteadSessionListener>();

            // Audio sync (1.0.5): profiles follow their main account's audio settings, a minute after start
            // and every five minutes (Jellyfin raises no event for a configuration change).
            serviceCollection.AddHostedService<AudioSettingsSyncService>();
        }
    }
}
