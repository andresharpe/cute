using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Cute.Lib.Scriban;

/// <summary>
/// Area and building lookups for the location naming job (uniqueName). The naming rules say
/// a centre may only be named after an area that Google's address components place it in
/// (neighbourhood, sublocality, locality or airport), and that a building's own name is the
/// first choice when the area cannot be used.
/// </summary>
public partial class CuteFunctions
{
    private static readonly ConcurrentDictionary<string, LocationAreas> _locationAreasCache = [];

    // Leading articles that do not make a name different ("La Part-Dieu" = "Part-Dieu").
    private static readonly string[] _leadingArticles =
    [
        "the", "la", "le", "les", "l'", "l’", "de", "het", "'t", "’t", "el", "los", "las",
        "il", "lo", "gli", "der", "die", "das", "den", "dem",
    ];

    /// <summary>
    /// Describes what Google's address components say the centre is inside: building, airport,
    /// neighbourhood, sublocality, locality and street. Scriban:
    /// {{ cute.location_profile dataLocation.latLon.lat dataLocation.latLon.lon "address" }}
    /// </summary>
    public static string LocationProfile(object latitude, object longitude, string? address = null, string? languageCode = null)
    {
        var lat = ToCoordinate(latitude, nameof(latitude));
        var lon = ToCoordinate(longitude, nameof(longitude));

        var apiKey = GoogleApiKey;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Google API key not configured. Set 'Cute__GoogleApiKey' (Geocoding API enabled).");
        }

        var areas = GetLocationAreas(apiKey, lat, lon, languageCode);

        var buildings = new List<string>(areas.Buildings);

        if (!string.IsNullOrWhiteSpace(address))
        {
            foreach (var building in GeocodeAddressBuildings(apiKey, address, languageCode).GetAwaiter().GetResult())
            {
                AddDistinct(buildings, building);
            }
        }

        static string Line(string label, IReadOnlyCollection<string> values, string missing) =>
            $"- {label}: {(values.Count > 0 ? string.Join(" | ", values) : missing)}";

        var sb = new StringBuilder();
        sb.AppendLine("Google address components for the centre (only these can make the centre 'inside' an area):");
        sb.AppendLine(Line("Building (premise)", buildings, "not known to Google"));
        sb.AppendLine(Line("Airport", areas.Airports, "none"));
        sb.AppendLine(Line("Neighbourhood", areas.Neighbourhoods, "none"));
        sb.AppendLine(Line("Sublocality / district", areas.Sublocalities, "none"));
        sb.AppendLine(Line("Locality (town or city)", areas.Localities, "none"));
        sb.Append(Line("Street (never an area)", areas.Streets, "none"));

        return sb.ToString();
    }

    /// <summary>
    /// Builds the Google Business Profile name: "Brand - Name - City". At an airport the airport
    /// (the areaName, which is always written "... Airport") replaces the city. If the name
    /// already contains the city or airport, it is written once ("Regus - Kalmar").
    /// Scriban: {{ cute.google_name dataLocation.dataBrandEntry.name dataLocation.uniqueName dataLocation.city dataLocation.areaName }}
    /// </summary>
    public static string GoogleName(object? brand, object? name, object? city, object? areaName = null)
    {
        static string Text(object? value) =>
            (value is JValue jValue ? jValue.Value?.ToString() : value?.ToString())?.Trim() ?? string.Empty;

        var brandText = Text(brand);
        var nameText = Text(name);
        var cityText = Text(city);
        var areaText = Text(areaName);

        if (brandText.Length == 0 || nameText.Length == 0)
        {
            throw new ArgumentException("google_name needs a brand and a name (uniqueName).");
        }

        var place = areaText.Contains("Airport", StringComparison.OrdinalIgnoreCase) ? areaText : cityText;

        var placeKey = NormaliseName(place);
        var nameKey = NormaliseName(nameText);

        var nameContainsPlace = placeKey.Length == 0
            || (" " + nameKey + " ").Contains(" " + placeKey + " ", StringComparison.Ordinal);

        return nameContainsPlace
            ? $"{brandText} - {nameText}"
            : $"{brandText} - {nameText} - {place}";
    }

    /// <summary>
    /// Normalises a name for uniqueness checks: drops a leading article, accents, hyphens and
    /// case, so "La Part-Dieu", "Part-Dieu" and "Part Dieu" compare equal.
    /// </summary>
    internal static string NormaliseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var value = name.Trim();

        foreach (var article in _leadingArticles)
        {
            var apostrophe = article.EndsWith('\'') || article.EndsWith('’');

            if (value.Length > article.Length
                && value.StartsWith(article, StringComparison.OrdinalIgnoreCase)
                && (apostrophe || value[article.Length] == ' '))
            {
                value = value[article.Length..].TrimStart();
                break;
            }
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);

        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c is '-' or '‐' or '–' or '_' ? ' ' : char.ToLowerInvariant(c));
        }

        return string.Join(' ', sb.ToString().Normalize(NormalizationForm.FormC)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static LocationAreas GetLocationAreas(string apiKey, double lat, double lon, string? languageCode)
    {
        var cacheKey = string.Create(CultureInfo.InvariantCulture, $"{lat:F6}|{lon:F6}|{languageCode}");

        if (_locationAreasCache.TryGetValue(cacheKey, out var cached)) return cached;

        var areas = ReverseGeocodeAreas(apiKey, lat, lon, languageCode).GetAwaiter().GetResult();

        _locationAreasCache.TryAdd(cacheKey, areas);

        return areas;
    }

    private static async Task<LocationAreas> ReverseGeocodeAreas(string apiKey, double lat, double lon, string? languageCode)
    {
        var url = string.Create(CultureInfo.InvariantCulture,
            $"https://maps.googleapis.com/maps/api/geocode/json?latlng={lat},{lon}&key={Uri.EscapeDataString(apiKey)}");

        var root = await GetGeocode(url, languageCode);

        return root is null ? new LocationAreas() : ParseLocationAreas(root);
    }

    private static async Task<List<string>> GeocodeAddressBuildings(string apiKey, string address, string? languageCode)
    {
        var url = $"https://maps.googleapis.com/maps/api/geocode/json?address={Uri.EscapeDataString(address)}&key={Uri.EscapeDataString(apiKey)}";

        var root = await GetGeocode(url, languageCode);

        if (root is null) return [];

        // Only the best match for the address - later results are other places.
        var first = (root["results"] as JArray)?.OfType<JObject>().FirstOrDefault();

        return first is null ? [] : ParseLocationAreas(new JObject { ["results"] = new JArray(first) }).Buildings;
    }

    private static async Task<JObject?> GetGeocode(string url, string? languageCode)
    {
        if (!string.IsNullOrWhiteSpace(languageCode))
        {
            url += $"&language={Uri.EscapeDataString(languageCode)}";
        }

        try
        {
            using var response = await GoogleHttpClient.GetAsync(url);

            if (!response.IsSuccessStatusCode) return null;

            var root = JObject.Parse(await response.Content.ReadAsStringAsync());

            return root["status"]?.Value<string>() == "OK" ? root : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Collects the area names from a Geocoding API response, most specific first.
    /// </summary>
    internal static LocationAreas ParseLocationAreas(JObject geocodeResponse)
    {
        var areas = new LocationAreas();

        var sublocalityOrder = new[] { "sublocality_level_2", "sublocality_level_1", "sublocality" };
        var sublocalities = new List<(int Rank, string Name)>();

        foreach (var result in (geocodeResponse["results"] as JArray ?? new JArray()).OfType<JObject>())
        {
            var resultTypes = (result["types"] as JArray)?.Values<string>().ToList() ?? [];

            foreach (var component in (result["address_components"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var name = component["long_name"]?.Value<string>();

                if (string.IsNullOrWhiteSpace(name)) continue;

                var types = (component["types"] as JArray)?.Values<string>().ToList() ?? [];

                if (types.Contains("premise")) AddDistinct(areas.Buildings, name);

                if (types.Contains("airport")
                    || (resultTypes.Contains("airport") && (types.Contains("establishment") || types.Contains("point_of_interest"))))
                {
                    AddDistinct(areas.Airports, name);
                }

                if (types.Contains("neighborhood")) AddDistinct(areas.Neighbourhoods, name);

                var rank = Array.FindIndex(sublocalityOrder, t => types.Contains(t));
                if (rank >= 0 && !sublocalities.Any(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    sublocalities.Add((rank, name));
                }

                if (types.Contains("locality") || types.Contains("postal_town")) AddDistinct(areas.Localities, name);

                if (types.Contains("route") && areas.Streets.Count < 2) AddDistinct(areas.Streets, name);
            }
        }

        areas.Sublocalities.AddRange(sublocalities.OrderBy(s => s.Rank).Select(s => s.Name));

        return areas;
    }

    private static void AddDistinct(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
    }

    internal sealed class LocationAreas
    {
        public List<string> Buildings { get; } = [];
        public List<string> Airports { get; } = [];
        public List<string> Neighbourhoods { get; } = [];
        public List<string> Sublocalities { get; } = [];
        public List<string> Localities { get; } = [];
        public List<string> Streets { get; } = [];

        /// <summary>The areas a centre can be named after, most specific first.</summary>
        public IEnumerable<string> AreaChain =>
            Airports.Concat(Neighbourhoods).Concat(Sublocalities).Concat(Localities)
                .Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
