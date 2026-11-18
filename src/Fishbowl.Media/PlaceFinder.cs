using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Fishbowl.Media;

/// <summary>A town a photo was taken in or near: GeoNames' id, its name (and
/// the German one where it differs), its country's ISO code.</summary>
public sealed record Place(string Id, string Name, string? NameDe, string Country, double Latitude, double Longitude, int Population);

/// <summary>
/// Names a photo's place from its GPS without asking anyone: the nearest
/// town of more than 1000 people within <see cref="MaxKm"/>, from GeoNames
/// (CC BY 4.0) shipped as <c>Places/places.tsv.gz</c> (built by
/// <c>tools/places-data</c>). Loaded once, on first use; a grid of one-degree
/// cells finds the neighbours.
/// </summary>
public sealed class PlaceFinder
{
    public const double MaxKm = 30;
    public const double KmPerTenfold = 2;

    public static PlaceFinder Shared { get; } = new();

    private readonly Lazy<Table> _table;
    private readonly Lazy<(string Key, string Iso)[]> _countries;

    public PlaceFinder() : this(
        () => typeof(PlaceFinder).Assembly.GetManifestResourceStream("Fishbowl.Media.places.tsv.gz"),
        () => typeof(PlaceFinder).Assembly.GetManifestResourceStream("Fishbowl.Media.countries.tsv"))
    { }

    /// <summary>Tables from another source — the tests' own.</summary>
    public PlaceFinder(Func<Stream?> open, Func<Stream?>? countries = null)
    {
        _table = new Lazy<Table>(() => Table.Load(open()));
        _countries = new Lazy<(string, string)[]>(() => LoadCountries(countries?.Invoke()));
    }

    /// <summary>The ISO codes of the countries one of whose names (English
    /// or German) is <paramref name="text"/> or, from three letters on,
    /// starts with it.</summary>
    public IReadOnlyList<string> CountriesNamed(string text)
    {
        var key = Fold(text);
        if (key.Length < 2) return [];
        return _countries.Value
            .Where(c => c.Key == key || (key.Length >= 3 && c.Key.StartsWith(key, StringComparison.Ordinal)))
            .Select(c => c.Iso).Distinct().ToList();
    }

    private static (string, string)[] LoadCountries(Stream? source)
    {
        if (source is null) return [];
        var list = new List<(string, string)>();
        using var reader = new StreamReader(source, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var c = line.Split('\t');
            if (c.Length < 2 || c[0].Length != 2) continue;
            list.Add((Fold(c[1]), c[0]));
            if (c.Length > 2)
                foreach (var de in c[2].Split('|', StringSplitOptions.RemoveEmptyEntries))
                    list.Add((Fold(de), c[0]));
        }
        return list.ToArray();
    }

    public bool Available => _table.Value.Places.Length > 0;

    public Place? Get(string? id) => id is not null && _table.Value.ById.TryGetValue(id, out var i) ? _table.Value.Places[i] : null;

    /// <summary>
    /// The town within <see cref="MaxKm"/> a photo is "in": the nearest, but a
    /// bigger one wins when it is only a little farther — every tenfold of
    /// people is worth <see cref="KmPerTenfold"/> km — so a picture in
    /// Lisbon's old town says Lisbon, not its parish, and one in a village
    /// says the village. Null when there is none.
    /// </summary>
    public Place? Nearest(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) || latitude is < -90 or > 90 || longitude is < -180 or > 180) return null;
        var t = _table.Value;
        if (t.Places.Length == 0) return null;
        var lonSpan = (int)Math.Ceiling(MaxKm / Math.Max(1, 111.32 * Math.Cos(latitude * Math.PI / 180)));
        var cy = (int)Math.Floor(latitude);
        var cx = (int)Math.Floor(longitude);
        Place? best = null;
        var bestScore = double.MaxValue;
        for (var y = cy - 1; y <= cy + 1; y++)
        {
            if (y is < -90 or > 89) continue;
            for (var dx = -Math.Min(lonSpan, 180); dx <= Math.Min(lonSpan, 180); dx++)
            {
                var x = ((cx + dx + 180) % 360 + 360) % 360 - 180;
                if (!t.Cells.TryGetValue(Table.Cell(y, x), out var list)) continue;
                foreach (var i in list)
                {
                    var p = t.Places[i];
                    var km = Km(latitude, longitude, p.Latitude, p.Longitude);
                    if (km > MaxKm) continue;
                    var score = km - KmPerTenfold * Math.Log10(Math.Max(1000, p.Population));
                    if (score < bestScore) (best, bestScore) = (p, score);
                }
            }
        }
        return best;
    }

    /// <summary>The places one of whose names is <paramref name="text"/> or
    /// starts with it (any case, with or without accents).</summary>
    public IReadOnlyList<Place> Named(string text, int max = 200)
    {
        var key = Fold(text);
        if (key.Length < 2) return [];
        var t = _table.Value;
        // The first key not below the text (Array.BinarySearch may land on
        // any of many equal ones — there are dozens of towns called Paris).
        int lo = 0, hi = t.NameKeys.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (string.CompareOrdinal(t.NameKeys[mid], key) < 0) lo = mid + 1; else hi = mid;
        }
        var found = new List<Place>();
        var seen = new HashSet<int>();
        for (var i = lo; i < t.NameKeys.Length && t.NameKeys[i].StartsWith(key, StringComparison.Ordinal) && found.Count < max; i++)
            if (seen.Add(t.NameIndex[i])) found.Add(t.Places[t.NameIndex[i]]);
        return found;
    }

    /// <summary>Lower case, accents off: "Zürich" and "zurich" are one.</summary>
    public static string Fold(string s)
    {
        var d = (s ?? "").Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) b.Append(ch == 'ß' ? "ss" : ch.ToString());
        return b.ToString().Normalize(NormalizationForm.FormC);
    }

    private static double Km(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371.0;
        var dLat = (lat2 - lat1) * Math.PI / 180;
        var dLon = (lon2 - lon1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * r * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private sealed class Table
    {
        public Place[] Places = [];
        public Dictionary<string, int> ById = new();
        public Dictionary<int, List<int>> Cells = new();
        public string[] NameKeys = [];
        public int[] NameIndex = [];

        public static int Cell(int y, int x) => (y + 90) * 360 + (x + 180);

        public static Table Load(Stream? source)
        {
            var t = new Table();
            if (source is null) return t;
            var places = new List<Place>(150_000);
            using (source)
            using (var gz = new GZipStream(source, CompressionMode.Decompress))
            using (var reader = new StreamReader(gz, Encoding.UTF8))
            {
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    var c = line.Split('\t');
                    if (c.Length < 7) continue;
                    if (!double.TryParse(c[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                        || !double.TryParse(c[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
                    int.TryParse(c[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pop);
                    places.Add(new Place(c[0], c[5], c[6].Length > 0 ? c[6] : null, c[3], lat, lon, pop));
                }
            }
            t.Places = places.ToArray();
            var keys = new List<(string Key, int Index)>(places.Count * 2);
            for (var i = 0; i < t.Places.Length; i++)
            {
                var p = t.Places[i];
                t.ById[p.Id] = i;
                var cell = Cell((int)Math.Floor(p.Latitude), (int)Math.Floor(p.Longitude));
                if (!t.Cells.TryGetValue(cell, out var list)) t.Cells[cell] = list = new List<int>();
                list.Add(i);
                keys.Add((Fold(p.Name), i));
                if (p.NameDe is not null) keys.Add((Fold(p.NameDe), i));
            }
            keys.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            t.NameKeys = keys.Select(k => k.Key).ToArray();
            t.NameIndex = keys.Select(k => k.Index).ToArray();
            return t;
        }
    }
}
