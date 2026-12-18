using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.Homestead.Configuration
{
    /// <summary>
    /// The pictures every server offers until its administrator turns them off: Starkfin's
    /// built-in cartoon avatars, embedded in the plugin (Web/starter-avatars). They are
    /// Starkfin artwork, not open licensed: see ARTWORK.md.
    /// <para>
    /// The files are the Starkfin apps' own PNGs, byte for byte, and a profile that picks one
    /// gets those exact bytes (<see cref="Controllers.ProfilesBaseController"/> copies the
    /// resource unchanged): the apps recognise a picture they may replace by the SHA-256 of
    /// the server's original. Never re-encode or resize them.
    /// </para>
    /// <para>
    /// Asked for in GitHub issue #32. The avatar library starts empty, and an empty library
    /// is the whole picker on a television, where there is no file browser to upload from.
    /// </para>
    /// <para>
    /// Kept out of <see cref="PluginConfiguration.AvatarLibrary"/> and off disk on purpose.
    /// Copying them into the library on first run would make them the administrator's
    /// files: a Remove would be undone by the next install, a restore of an older
    /// configuration would resurrect or orphan them, and turning the set off would mean
    /// deleting things the administrator might have chosen to keep. As a fixed list served
    /// from the assembly, they are one switch, <see cref="PluginConfiguration.EnableStarterAvatars"/>,
    /// and nothing else to keep in step.
    /// </para>
    /// <para>
    /// Ids are <c>starter-&lt;slug&gt;</c>. The administrator's own ids are twelve hex
    /// characters, so the two can never collide. A slug is only ever looked up in
    /// <see cref="All"/>, never joined to a path or a resource name unchecked.
    /// </para>
    /// </summary>
    public static class StarterAvatars
    {
        public const string IdPrefix = "starter-";
        public const string ContentType = "image/png";
        public const string Extension = ".png";

        /// <summary>Embedded under this prefix by an explicit LogicalName in the csproj.</summary>
        public const string ResourcePrefix = "Jellyfin.Plugin.Homestead.StarterAvatars.";

        /// <summary>
        /// In picker order, with each one's group (its heading in the picker). The slug is the
        /// file name, without its extension. The 48 offered ones are Design/avatars/avatars.json
        /// in the Starkfin repo, copied with it into Web/starter-avatars; sunrise is retired but
        /// kept, last, with no group.
        /// </summary>
        public static readonly IReadOnlyList<(string Slug, string DisplayName, string Group)> All = new[]
        {
            ("fox", "Fox", "Animals"),
            ("bear", "Bear", "Animals"),
            ("owl", "Owl", "Animals"),
            ("cat", "Cat", "Animals"),
            ("rabbit", "Rabbit", "Animals"),
            ("panda", "Panda", "Animals"),
            ("frog", "Frog", "Animals"),
            ("penguin", "Penguin", "Animals"),
            ("lion", "Lion", "Animals"),
            ("tiger", "Tiger", "Animals"),
            ("koala", "Koala", "Animals"),
            ("elephant", "Elephant", "Animals"),
            ("dog", "Dog", "Animals"),
            ("monkey", "Monkey", "Animals"),
            ("hedgehog", "Hedgehog", "Animals"),
            ("turtle", "Turtle", "Animals"),
            ("dragon", "Dragon", "Fantasy"),
            ("unicorn", "Unicorn", "Fantasy"),
            ("ghost", "Ghost", "Fantasy"),
            ("robot", "Robot", "Fantasy"),
            ("monster", "Monster", "Fantasy"),
            ("dinosaur", "Dinosaur", "Fantasy"),
            ("wizard-hat", "Wizard hat", "Fantasy"),
            ("crystal", "Crystal", "Fantasy"),
            ("rocket", "Rocket", "Space"),
            ("planet", "Planet", "Space"),
            ("astronaut", "Astronaut", "Space"),
            ("alien", "Alien", "Space"),
            ("comet", "Comet", "Space"),
            ("ufo", "UFO", "Space"),
            ("moon-face", "Moon", "Space"),
            ("star-face", "Star", "Space"),
            ("sun", "Sun", "Nature"),
            ("rain-cloud", "Rain cloud", "Nature"),
            ("rainbow", "Rainbow", "Nature"),
            ("cactus", "Cactus", "Nature"),
            ("mushroom", "Mushroom", "Nature"),
            ("flower", "Flower", "Nature"),
            ("tree", "Tree", "Nature"),
            ("snowman", "Snowman", "Nature"),
            ("avocado", "Avocado", "Food"),
            ("doughnut", "Doughnut", "Food"),
            ("pizza", "Pizza", "Food"),
            ("ice-cream", "Ice cream", "Food"),
            ("watermelon", "Watermelon", "Food"),
            ("cupcake", "Cupcake", "Food"),
            ("taco", "Taco", "Food"),
            ("strawberry", "Strawberry", "Food"),
            ("sunrise", "Sunrise", "")
        };

        /// <summary>
        /// 1.1.18: each cartoon's own background colour, as <c>#RRGGBB</c>: the PNG's top-left
        /// background pixel, for all 49 (the apps use the same table).
        /// Homestead stores it as the avatar colour of any profile whose picture is
        /// one of these, so no ring of another colour shows round the picture. Snowman's sky
        /// is its top half; its snow below is lighter.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> Colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["fox"] = "#FFDEAA",
            ["bear"] = "#BEE1F5",
            ["owl"] = "#3C4678",
            ["cat"] = "#FFC8D2",
            ["rabbit"] = "#C8EBC8",
            ["panda"] = "#D2F0E1",
            ["frog"] = "#FFECA0",
            ["penguin"] = "#AFD7FF",
            ["sunrise"] = "#FFAA78",
            ["lion"] = "#C8E8DC",
            ["tiger"] = "#CDD7FF",
            ["koala"] = "#D7EEC3",
            ["elephant"] = "#FFD4DE",
            ["dog"] = "#FFECA0",
            ["monkey"] = "#FFCEAA",
            ["hedgehog"] = "#E4D6F5",
            ["turtle"] = "#AFDEFA",
            ["dragon"] = "#BEEBD7",
            ["unicorn"] = "#CDBEF5",
            ["ghost"] = "#6E55AA",
            ["robot"] = "#FFD6AA",
            ["monster"] = "#FFEEA0",
            ["dinosaur"] = "#B9E1FA",
            ["wizard-hat"] = "#FFCDDC",
            ["crystal"] = "#285270",
            ["rocket"] = "#556EC8",
            ["planet"] = "#D7CDFA",
            ["astronaut"] = "#82CDEB",
            ["alien"] = "#7855AA",
            ["comet"] = "#236487",
            ["ufo"] = "#FFD2AA",
            ["moon-face"] = "#3C417D",
            ["star-face"] = "#FFAABE",
            ["sun"] = "#82C8F0",
            ["rain-cloud"] = "#788CD2",
            ["rainbow"] = "#3C4682",
            ["cactus"] = "#FFE1AA",
            ["mushroom"] = "#C8EBC3",
            ["flower"] = "#DCCDFA",
            ["tree"] = "#FFC8D2",
            ["snowman"] = "#2D6E96",
            ["avocado"] = "#FFC8D7",
            ["doughnut"] = "#AAD7FA",
            ["pizza"] = "#C8EBBE",
            ["ice-cream"] = "#D7C8FA",
            ["watermelon"] = "#FFEEA0",
            ["cupcake"] = "#5C62AC",
            ["taco"] = "#FFBE8C",
            ["strawberry"] = "#B4E6D7"
        };

        /// <summary>The cartoon's colour for a catalogue slug, or null.</summary>
        public static string? ColorFor(string slug) => Colors.TryGetValue(slug, out var c) ? c : null;

        /// <summary>The cartoon's colour for an avatar id (<c>starter-…</c>), or null for anything else.</summary>
        public static string? ColorForId(string? id)
        {
            var entry = Find(id);
            return entry == null ? null : ColorFor(entry.Value.Slug);
        }

        /// <summary>
        /// Served and copyable, but no longer offered in the picker (owner, 7 Dec): a profile
        /// that already has one keeps it, and its bytes stay recognisable to the apps.
        /// </summary>
        public static readonly IReadOnlyCollection<string> Retired = new[] { "sunrise" };

        /// <summary>What the picker offers: <see cref="All"/> without <see cref="Retired"/>.</summary>
        public static IEnumerable<(string Slug, string DisplayName, string Group)> Offered =>
            All.Where(a => !Retired.Contains(a.Slug));

        public static bool IsStarterId(string? id)
            => id != null && id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);

        public static string IdFor(string slug) => IdPrefix + slug;

        /// <summary>
        /// The catalogue entry for an id, or null when it is not one of ours. The returned
        /// slug is the catalogue's own string, never the caller's.
        /// </summary>
        public static (string Slug, string DisplayName, string Group)? Find(string? id)
        {
            if (!IsStarterId(id)) return null;
            var slug = id!.Substring(IdPrefix.Length);
            foreach (var entry in All)
            {
                if (string.Equals(entry.Slug, slug, StringComparison.OrdinalIgnoreCase)) return entry;
            }
            return null;
        }

        /// <summary>
        /// Opens the embedded picture for a catalogue slug. Null when the resource is missing,
        /// which would be a packaging fault — tests/cs/starteravatars fails on it.
        /// </summary>
        public static Stream? Open(string slug)
            => typeof(StarterAvatars).Assembly.GetManifestResourceStream(ResourcePrefix + slug + Extension);

        /// <summary>A cache validator that changes when the plugin does, and only then.</summary>
        public static string ETagFor(string slug)
            => "\"starter-" + slug + "-" + (typeof(StarterAvatars).Assembly.GetName().Version?.ToString() ?? "0") + "\"";

        /// <summary>Whether the administrator is offering them.</summary>
        public static bool Enabled(PluginConfiguration? config) => config?.EnableStarterAvatars ?? true;
    }
}
