using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Homestead
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public override string Name => "Homestead";
        // Homestead's own plugin id. It is not Bonfire's
        // (b1462fca-774b-4b13-8d02-e2d4f2bc18b9), so no repository listing can offer another
        // plugin's release as an "update" to this one.
        public override Guid Id => Guid.Parse("68bb3508-b0de-4bd6-891d-af10bcb96bbf");

        /// <summary>
        /// Pinned rather than inherited, so the configuration file stays where it always was,
        /// whatever the id: <c>&lt;config&gt;/plugins/configurations/Jellyfin.Plugin.Homestead.xml</c>.
        /// Jellyfin keys it by this file name, not by the plugin id.
        /// </summary>
        public override string ConfigurationFileName => "Jellyfin.Plugin.Homestead.xml";

        public override string Description =>
            "Homestead for Jellyfin: household profiles on one account, each with its own watch history, limits and PIN, for Jellyfin 12.4.";

        public static Plugin? Instance { get; private set; }

        public IApplicationPaths AppPaths { get; }

        private static volatile bool _panicDisabled;

        /// <summary>
        /// True once the emergency disable code has been entered. While set, the plugin
        /// serves an inert client script, so the profile gate and switcher disappear on the
        /// next page load. (Homestead: the plugin no longer edits any of Jellyfin's own
        /// responses, so there is nothing else for it to stop.)
        /// <para>
        /// Deliberately in memory only, never written to the configuration: the escape hatch
        /// exists because the plugin has made the web interface hard to use, and a flag that
        /// survived a restart could leave a server stuck in a state whose own settings page
        /// is the thing you need it to reach. Restarting Jellyfin always restores the plugin.
        /// </para>
        /// </summary>
        public static bool IsPanicDisabled => _panicDisabled;

        /// <summary>Trips the emergency disable. There is no code path that clears it.</summary>
        internal static void TripPanicDisable() => _panicDisabled = true;

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
            AppPaths = applicationPaths;
        }

        /// <summary>
        /// Takes a saved configuration by copying it onto the instance already in use,
        /// rather than replacing that instance.
        /// <para>
        /// Jellyfin's own implementation assigns the new object. Every request that had
        /// already read <c>Plugin.Instance.Configuration</c> then went on mutating an orphan:
        /// its changes were saved nowhere, and a lock taken on the old object excluded
        /// nobody. ConfigLock fixed the second half. This fixes the first, at the one place
        /// it could happen, instead of at each of the two dozen places that read the
        /// configuration before taking the lock — which were the known open issue (P2-25).
        /// With the reference fixed for the life of the process, reading early is safe.
        /// </para>
        /// <para>
        /// Reached by Jellyfin's generic <c>POST /Plugins/{id}/Configuration</c>. The
        /// plugin's own settings page saves through <c>admin/settings</c> instead and mutates
        /// in place already. Both signatures are identical in 10.11 and 12.0.
        /// </para>
        /// <para>
        /// 1.1.22: a body from that route is ignored whole (logged); only the
        /// instance in use, saved again, is saved.
        /// </para>
        /// </summary>
        public override void UpdateConfiguration(BasePluginConfiguration configuration)
        {
            if (configuration is not PluginConfiguration incoming)
            {
                base.UpdateConfiguration(configuration);
                return;
            }

            // this route changes nothing of Homestead's. An empty body
            // ("{}") or a copy of the configuration as old as the page that read it came in with no
            // rows and retired every profile, dropped every PIN and reset every setting to the class
            // default. No Homestead page saves through here: the settings page uses admin/settings,
            // profiles change through Homestead's routes, and the import has a dry run, a confirmation
            // and a backup. So the server's configuration is kept whole, and the attempt is logged.
            if (ReferenceEquals(incoming, Configuration))
            {
                lock (ProfilesBaseController.ConfigLock)
                {
                    SaveConfiguration();
                }

                ConfigurationChanged?.Invoke(this, incoming);
                return;
            }

            IgnoredSaveLogger?.Invoke();
        }

        /// <summary>
        /// Writes the warning for a save through Jellyfin's plugin route (set at start-up, as
        /// <see cref="Auth.ProfileRetirement.Enforcer"/> is: the plugin has no logger of its own).
        /// </summary>
        internal static Action? IgnoredSaveLogger { get; set; }

        /// <summary>
        /// a shallow copy of the configuration to put back if a save fails. The
        /// retired list is copied (it is added to in place); every other list is replaced, not changed.
        /// </summary>
        internal static PluginConfiguration Snapshot(PluginConfiguration from)
        {
            var copy = new PluginConfiguration();
            CopyInto(from, copy);
            copy.RetiredProfileUserIds = (from.RetiredProfileUserIds ?? new List<Guid>()).ToList();
            return copy;
        }

        /// <summary>puts a <see cref="Snapshot"/> back onto the instance in use.</summary>
        internal static void Restore(PluginConfiguration snapshot, PluginConfiguration to) => CopyInto(snapshot, to);

        /// <summary>The newest dated copies kept by <see cref="BackUpConfiguration"/>.</summary>
        internal const int BackupsKept = 10;

        /// <summary>1.1.22: copies younger than this are kept too, however many there are.</summary>
        internal static readonly TimeSpan BackupsKeptFor = TimeSpan.FromDays(7);

        /// <summary>The folder the dated copies go in, next to the configuration file.</summary>
        internal string BackupFolder => System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(ConfigurationFilePath) ?? string.Empty, "homestead-backups");

        /// <summary>When a copy was saved, from its name (a copy keeps the file's own time, so not that).</summary>
        internal static DateTime? BackupTime(string name)
        {
            var parts = name.Split('.');
            return parts.Length > 3 && DateTime.TryParseExact(parts[3], "yyyyMMdd'T'HHmmssfff'Z'",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
                ? when
                : null;
        }

        /// <summary>
        /// a dated copy of the configuration file as it is now, before an import
        /// changes it (the import's own save overwrites <c>.lastgood</c>). Returns the copy's file
        /// name, or null when there is no file yet (nothing to lose). Throws when the copy can't be
        /// written: the caller then changes nothing.
        /// <para>
        /// 1.1.22: a copy identical to the newest isn't made again (that one's name is
        /// returned). Pruning touches only the plugin's own copies, keeps the newest
        /// <see cref="BackupsKept"/> and any younger than <see cref="BackupsKeptFor"/>, and never
        /// <paramref name="keep"/> (the copy being restored).
        /// </para>
        /// </summary>
        internal string? BackUpConfiguration(string reason, string? keep = null)
        {
            lock (SaveAndCopyLock)
            {
                if (!System.IO.File.Exists(ConfigurationFilePath)) return null;
                var folder = BackupFolder;
                System.IO.Directory.CreateDirectory(folder);

                var current = System.IO.File.ReadAllBytes(ConfigurationFilePath);
                var newest = ListBackups().FirstOrDefault();
                if (newest != null && newest.Length == current.Length
                    && System.IO.File.ReadAllBytes(newest.FullName).AsSpan().SequenceEqual(current))
                {
                    return newest.Name;
                }

                var when = DateTime.UtcNow;
                string path;
                do
                {
                    path = System.IO.Path.Combine(folder, "Jellyfin.Plugin.Homestead." + when.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture) + "." + reason + ".xml");
                    when = when.AddMilliseconds(1);
                }
                while (System.IO.File.Exists(path));
                System.IO.File.WriteAllBytes(path, current);

                try
                {
                    var cutoff = DateTime.UtcNow - BackupsKeptFor;
                    foreach (var old in ListBackups().Skip(BackupsKept)
                                 .Where(f => !string.Equals(f.Name, keep, StringComparison.Ordinal)
                                     && (BackupTime(f.Name) ?? DateTime.MinValue) < cutoff))
                    {
                        old.Delete();
                    }
                }
                catch (Exception)
                {
                    // The copy was made. An old one left behind is tidied at the next import.
                }

                return System.IO.Path.GetFileName(path);
            }
        }

        /// <summary>
        /// the names <see cref="BackUpConfiguration"/> gives its
        /// copies, and nothing else. A name from a request must match it and be in the folder's
        /// listing before anything is read.
        /// </summary>
        internal static readonly System.Text.RegularExpressions.Regex BackupNamePattern = new(
            @"\AJellyfin\.Plugin\.Homestead\.[0-9]{8}T[0-9]{9}Z\.[a-z]+(-[a-z]+)*\.xml\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>The dated copies in <see cref="BackupFolder"/>, newest first. Plain files only.</summary>
        internal List<System.IO.FileInfo> ListBackups()
        {
            var folder = new System.IO.DirectoryInfo(BackupFolder);
            if (!folder.Exists) return new List<System.IO.FileInfo>();
            return folder.GetFiles()
                .Where(f => BackupNamePattern.IsMatch(f.Name) && f.LinkTarget == null
                    && (f.Attributes & System.IO.FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// The full path of the copy called <paramref name="name"/>, or null. Only a name of the
        /// plugin's own pattern, found in the listing, that resolves inside the folder: no paths,
        /// no "..", no absolute names, no links.
        /// </summary>
        internal string? BackupPath(string? name)
        {
            if (string.IsNullOrEmpty(name) || !BackupNamePattern.IsMatch(name)) return null;
            var found = ListBackups().FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
            if (found == null) return null;
            var root = System.IO.Path.GetFullPath(BackupFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            var full = System.IO.Path.GetFullPath(found.FullName);
            return full.StartsWith(root, StringComparison.Ordinal) && System.IO.Path.GetDirectoryName(full) + System.IO.Path.DirectorySeparatorChar == root ? full : null;
        }

        /// <summary>A dated copy read back as a configuration (the XML Jellyfin writes), or null if it won't read.</summary>
        internal static PluginConfiguration? ReadBackup(string path)
        {
            try
            {
                var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null };
                using var reader = System.Xml.XmlReader.Create(path, settings);
                return new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader) as PluginConfiguration;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void CopyInto(PluginConfiguration from, PluginConfiguration to)
        {
            foreach (var property in typeof(PluginConfiguration).GetProperties(
                         System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
                {
                    property.SetValue(to, property.GetValue(from));
                }
            }
        }

        // ── The last good copy (R-1127) ─────────────────────────────────────────────
        //
        // When PluginConfiguration.xml won't read, Jellyfin's BasePlugin.LoadConfiguration
        // creates a default configuration and SAVES it over the file:
        //
        //     catch
        //     {
        //         var config = Activator.CreateInstance<TConfigurationType>();
        //         SaveConfiguration(config);
        //         return config;
        //     }
        //
        // Every household, PIN, link and email setting went with it, and the plugin
        // kept no copy. A crash in the middle of a write is enough, and so is a Jellyfin
        // version that doesn't know an enum value the file holds.
        //
        // That save comes through the virtual SaveConfiguration below, with the very object
        // LoadConfiguration then returns. So it is caught there: the unreadable file is kept
        // beside the original, the last copy that did save is read, and its values are copied
        // onto that object before anything is written. Every other save refreshes the copy.

        /// <summary>Where the last configuration that saved cleanly is kept.</summary>
        internal string LastGoodPath => ConfigurationFilePath + ".lastgood";

        /// <inheritdoc />
        public override void SaveConfiguration(PluginConfiguration config)
        {
            // One save and its copy at a time, so the copy is never taken of a half-written file.
            lock (SaveAndCopyLock)
            {
                // every row saved has its picture key, and its
                // stored picture address carries it.
                PictureKeys.EnsureAll(config);

                if (config != null && LooksEmpty(config) && TryRestoreOver(config))
                {
                    base.SaveConfiguration(config);
                    return;
                }

                base.SaveConfiguration(config!);

                try
                {
                    System.IO.File.Copy(ConfigurationFilePath, LastGoodPath, overwrite: true);
                }
                catch (Exception)
                {
                    // The save itself happened. A missing copy only matters on the day the file
                    // breaks, and the next save tries again.
                }
            }
        }

        private static readonly object SaveAndCopyLock = new();

        /// <summary>
        /// A configuration with no households or devices: what Jellyfin's fallback creates.
        /// Checked first so an ordinary save never reads the file back.
        /// </summary>
        private static bool LooksEmpty(PluginConfiguration c)
            => (c.Mappings?.Count ?? 0) == 0;

        /// <summary>
        /// When the file on disk is there but won't read, and a last good copy does: keeps
        /// the unreadable file, copies the good values onto <paramref name="config"/> and
        /// returns true. A missing file is a new install, and a file that reads is a
        /// household that really did delete everything; both are left alone.
        /// </summary>
        private bool TryRestoreOver(PluginConfiguration config)
        {
            try
            {
                var path = ConfigurationFilePath;
                if (!System.IO.File.Exists(path)) return false;

                try
                {
                    XmlSerializer.DeserializeFromFile(typeof(PluginConfiguration), path);
                    return false;
                }
                catch (Exception)
                {
                    // Unreadable: the case this exists for.
                }

                // Kept whether or not there is anything to restore: with no last good copy
                // (a file broken before this release), it is all that is left to repair by hand.
                var kept = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
                System.IO.File.Copy(path, kept, overwrite: true);
                RestoredFrom = kept;
                if (!System.IO.File.Exists(LastGoodPath)) return false;

                var good = (PluginConfiguration)XmlSerializer.DeserializeFromFile(typeof(PluginConfiguration), LastGoodPath);
                CopyInto(good, config);
                Restored = true;
                return true;
            }
            catch (Exception)
            {
                // The last good copy won't read either, or the disk refused. Nothing better to
                // offer than Jellyfin's defaults, but the unreadable file is already kept.
                return false;
            }
        }

        /// <summary>
        /// Set when this start found the configuration unreadable: where the file was kept.
        /// <see cref="Restored"/> says whether the last good copy replaced it. Both logged by
        /// the bootstrap task, which has a logger.
        /// </summary>
        internal static string? RestoredFrom { get; private set; }

        internal static bool Restored { get; private set; }

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "Homestead",
                    DisplayName = "Homestead",
                    EnableInMainMenu = true,
                    EmbeddedResourcePath = GetType().Namespace + ".Web.profilesDashboard.html"
                }
            };
        }
    }
}
