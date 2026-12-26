// The SPT 5.0 client photographs every outfit once and caches the picture as a 75x75 PNG in
// user/sptappdata/live/Clothing (index.json: outfit key -> file number). Pictures of this pack's
// outfits come out empty, so ready-made ones from the mod's "icons" folder are put there instead.
using System.Text.Json;

namespace GF2.SkinPack;

public static class OutfitIconCache
{
    /// <summary>Same key as the client: hash(bundle path) ^ hash(item id) ^ 17.</summary>
    public static int Key(string bundlePath, string id) => Hash(bundlePath) ^ Hash(id) ^ 17;

    static int Hash(string s)
    {
        unchecked
        {
            int a = 5381, b = 5381;
            for (var i = 0; i < s.Length; i += 2)
            {
                a = ((a << 5) + a) ^ s[i];
                if (i + 1 < s.Length) b = ((b << 5) + b) ^ s[i + 1];
            }
            return a + b * 1566083941;
        }
    }

    /// <summary>Writes missing or different icons. Entries of other outfits are never changed.</summary>
    public static int Install(string iconDir, string cacheDir, IEnumerable<(string BundlePath, string Id)> outfits)
    {
        var liveDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(cacheDir));
        if (!Directory.Exists(iconDir) || !Directory.Exists(liveDir)) return 0;
        Directory.CreateDirectory(cacheDir);

        var indexFile = Path.Combine(cacheDir, "index.json");
        var index = File.Exists(indexFile)
            ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(indexFile)) ?? []
            : new Dictionary<string, int>();
        var next = index.Values.DefaultIfEmpty(0).Max() + 1;
        var written = 0;
        var indexChanged = false;

        foreach (var (bundlePath, id) in outfits)
        {
            var icon = Path.Combine(iconDir, id + ".png");
            if (!File.Exists(icon)) continue;
            var key = Key(bundlePath, id).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!index.TryGetValue(key, out var number))
            {
                while (File.Exists(Path.Combine(cacheDir, next + ".png"))) next++;
                index[key] = number = next++;
                indexChanged = true;
            }
            var target = Path.Combine(cacheDir, number + ".png");
            var bytes = File.ReadAllBytes(icon);
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
            File.WriteAllBytes(target, bytes);
            written++;
        }

        if (indexChanged)
        {
            var temp = indexFile + ".gf2tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(index));
            File.Move(temp, indexFile, true);
        }
        return written;
    }
}
