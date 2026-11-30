using Contentful.Core.Models;
using Cute.Lib.Contentful;
using Cute.Lib.Utilities;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Text;

namespace Cute.Lib.Scriban;

/// <summary>
/// Area checks for the location naming jobs, done in code so the model gets a verdict instead
/// of having to work it out from a list:
/// - area_name_check: may this centre be named after its area? (lessons 1, 2, 3 and 12)
/// - nearby_areas: which areas do IWG centres very close by already use, and does Google
///   confirm this centre is inside them? (reuse the same spelling)
/// </summary>
public partial class CuteFunctions
{
    /// <summary>
    /// Says whether the centre may take its area as its name. It may only when Google places
    /// the centre inside the area, no other IWG centre nearby (any brand) has the same area,
    /// no IWG centre nearby is already called that, and no other IWG centre is within
    /// neighbourRadiusKm (two centres that close need names that tell them apart, even when
    /// their areas are spelt differently). A town with one centre passes, so the town becomes
    /// the name. If the area is not set, Google's most specific area is checked.
    /// Scriban: {{ cute.area_name_check lat lon dataLocation.areaName dataLocation.sys.id 5 25 0.5 }}
    /// </summary>
    public static string AreaNameCheck(object latitude, object longitude, object? areaName = null,
        string? excludeEntryId = null, double areaRadiusKm = 5, double nameRadiusKm = 25, double neighbourRadiusKm = 0.5)
    {
        var lat = ToCoordinate(latitude, nameof(latitude));
        var lon = ToCoordinate(longitude, nameof(longitude));

        var apiKey = GoogleApiKey;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Google API key not configured. Set 'Cute__GoogleApiKey' (Geocoding API enabled).");
        }

        var chain = GetLocationAreas(apiKey, lat, lon, null).AreaChain.ToList();

        var area = TextValue(areaName);
        var areaFromGoogle = false;

        if (area.Length == 0)
        {
            area = chain.FirstOrDefault() ?? string.Empty;
            areaFromGoogle = true;
        }

        var sb = new StringBuilder();

        if (area.Length == 0)
        {
            sb.AppendLine("Area: not set and Google gives none.");
            sb.Append("VERDICT: NO - do not use an area as the name. Use a qualifier (rule 2).");
            return sb.ToString();
        }

        var inside = chain.Any(c => AreaMatches(area, c));

        var centres = GetNearbyCentres(lat, lon, nameRadiusKm, excludeEntryId, requireUniqueName: false);

        var sharing = new List<string>();

        foreach (var c in centres.Where(c => c.DistanceKm <= areaRadiusKm))
        {
            bool shares;

            if (!string.IsNullOrWhiteSpace(c.AreaName))
            {
                shares = SameName(area, c.AreaName);
            }
            else if (c.Lat is double clat && c.Lon is double clon)
            {
                // No area stored yet - use Google's most specific area for that centre.
                var first = GetLocationAreas(apiKey, clat, clon, null).AreaChain.FirstOrDefault();
                shares = first is not null && SameName(area, first);
            }
            else
            {
                shares = false;
            }

            if (shares) sharing.Add(c.UniqueName ?? c.Name ?? c.Id);
        }

        var takenBy = centres
            .Where(c => !string.IsNullOrWhiteSpace(c.UniqueName) && SameName(area, c.UniqueName))
            .Select(c => c.Name ?? c.Id)
            .ToList();

        var neighbours = centres
            .Where(c => c.DistanceKm is double d && d <= neighbourRadiusKm)
            .Select(c => $"{c.UniqueName ?? c.Name ?? c.Id} ({Math.Round((c.DistanceKm ?? 0) * 1000)} m)")
            .ToList();

        var verdict = EvaluateAreaAsName(inside, sharing.Count, takenBy.Count, neighbours.Count);

        sb.AppendLine($"Area: {area}{(areaFromGoogle ? " (not set - Google's most specific area)" : string.Empty)}");
        sb.AppendLine($"- Google places the centre inside it: {(inside ? "yes" : "no")} (Google areas: {(chain.Count > 0 ? string.Join(" > ", chain) : "none")})");
        sb.AppendLine($"- Other IWG centres within {areaRadiusKm.ToString(CultureInfo.InvariantCulture)} km with this area: {(sharing.Count > 0 ? $"{sharing.Count} ({string.Join(", ", sharing)})" : "none")}");
        sb.AppendLine($"- IWG centres within {nameRadiusKm.ToString(CultureInfo.InvariantCulture)} km already called \"{area}\": {(takenBy.Count > 0 ? string.Join(", ", takenBy) : "none")}");
        sb.AppendLine($"- Other IWG centres within {Math.Round(neighbourRadiusKm * 1000)} m (any area): {(neighbours.Count > 0 ? string.Join(", ", neighbours) : "none")}");
        sb.Append("VERDICT: ").Append(verdict);

        return sb.ToString();
    }

    /// <summary>
    /// Lists the areas used by IWG centres very close to this one, with whether Google confirms
    /// this centre is inside each. A confirmed area should be reused with the same spelling.
    /// Scriban: {{ cute.nearby_areas lat lon 1 dataLocation.sys.id }}
    /// </summary>
    public static string NearbyAreas(object latitude, object longitude, double radiusKm = 1, string? excludeEntryId = null)
    {
        var lat = ToCoordinate(latitude, nameof(latitude));
        var lon = ToCoordinate(longitude, nameof(longitude));

        var apiKey = GoogleApiKey;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Google API key not configured. Set 'Cute__GoogleApiKey' (Geocoding API enabled).");
        }

        var chain = GetLocationAreas(apiKey, lat, lon, null).AreaChain.ToList();

        var groups = GetNearbyCentres(lat, lon, radiusKm, excludeEntryId, requireUniqueName: false)
            .Where(c => !string.IsNullOrWhiteSpace(c.AreaName))
            .GroupBy(c => NormaliseName(c.AreaName))
            .Select(g =>
            {
                var nearest = g.OrderBy(c => c.DistanceKm).First();
                var spelling = g.GroupBy(c => c.AreaName!.Trim()).OrderByDescending(s => s.Count()).First().Key;
                return new
                {
                    Area = spelling,
                    Count = g.Count(),
                    NearestMetres = (int)Math.Round((nearest.DistanceKm ?? 0) * 1000),
                    NearestName = nearest.UniqueName ?? nearest.Name ?? nearest.Id,
                    Confirmed = chain.Any(c => AreaMatches(spelling, c)),
                };
            })
            .OrderByDescending(a => a.Confirmed)
            .ThenBy(a => a.NearestMetres)
            .ToList();

        if (groups.Count == 0) return "- none";

        return string.Join('\n', groups.Select(a =>
            $"- {a.Area} | used by {a.Count} centre{(a.Count == 1 ? string.Empty : "s")}, nearest {a.NearestMetres} m ({a.NearestName}) | Google confirms this centre is inside it: {(a.Confirmed ? "yes" : "no")}"));
    }

    /// <summary>The verdict line for area_name_check.</summary>
    internal static string EvaluateAreaAsName(bool insideArea, int centresSharingArea, int centresNamedAfterArea, int centresVeryClose = 0)
    {
        if (!insideArea)
        {
            return "NO - Google does not place the centre inside the area (a street or stop with the same name does not count). Use a qualifier (rule 2).";
        }

        if (centresNamedAfterArea > 0)
        {
            return "NO - another IWG centre is already named after this area and keeps it. Use a qualifier (rule 2).";
        }

        if (centresVeryClose > 0)
        {
            return "NO - another IWG centre is a short walk away, so an area name would not tell customers which centre this is. Use a qualifier (rule 2).";
        }

        if (centresSharingArea > 0)
        {
            return "NO - other IWG centres share this area, so it would not tell customers which centre this is. Use a qualifier (rule 2).";
        }

        return "YES - the area is the name (if the area is the town, the town is the name).";
    }

    /// <summary>
    /// True when Google's area names the same place: equal after normalising, or one contains
    /// the other as whole words ("Zuidoost" and "Amsterdam-Zuidoost", "Amsterdam Airport
    /// Schiphol" and "Amsterdam Airport Schiphol (AMS)").
    /// </summary>
    internal static bool AreaMatches(string? area, string? googleArea)
    {
        var a = NormaliseName(StripBrackets(area));
        var g = NormaliseName(StripBrackets(googleArea));

        if (a.Length == 0 || g.Length == 0) return false;

        return a == g
            || (" " + a + " ").Contains(" " + g + " ", StringComparison.Ordinal)
            || (" " + g + " ").Contains(" " + a + " ", StringComparison.Ordinal);
    }

    internal static bool SameName(string? a, string? b)
    {
        var na = NormaliseName(a);
        return na.Length > 0 && na == NormaliseName(b);
    }

    private static string StripBrackets(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var open = value.IndexOf('(');
        return open > 0 ? value[..open].Trim() : value.Trim();
    }

    private static string TextValue(object? value) =>
        (value is JValue jValue ? jValue.Value?.ToString() : value?.ToString())?.Trim() ?? string.Empty;

    internal sealed record NearbyCentre(string Id, string? Name, string? UniqueName, string? AreaName,
        double? Lat, double? Lon, double? DistanceKm);

    /// <summary>
    /// Open IWG centres within a radius, through the Management API so draft values written
    /// earlier in the same run are seen. Closed centres ('zz...' or '(Closed)') are left out.
    /// </summary>
    internal static List<NearbyCentre> GetNearbyCentres(double lat, double lon, double radiusKm,
        string? excludeEntryId, bool requireUniqueName)
    {
        var locale = ContentfulConnection.GetDefaultLocaleAsync().GetAwaiter().GetResult().Code;

        var query = string.Create(CultureInfo.InvariantCulture,
            $"fields.latLon[within]={lat},{lon},{radiusKm}{(requireUniqueName ? "&fields.uniqueName[exists]=true" : string.Empty)}&select=sys,fields.name,fields.uniqueName,fields.latLon,fields.areaName");

        var entryQuery = new EntryQuery.Builder()
            .WithContentType("dataLocation")
            .WithIncludeLevels(0)
            .WithQueryString(query)
            .Build();

        string? FieldValue(Entry<JObject> entry, string field) =>
            entry.Fields?[field]?[locale]?.Value<string>()?.Trim();

        double? Coordinate(Entry<JObject> entry, string axis) =>
            entry.Fields?["latLon"]?[locale]?[axis]?.Value<double?>();

        return ContentfulConnection.GetManagementEntries<Entry<JObject>>(entryQuery)
            .ToBlockingEnumerable()
            .Select(e => e.Entry)
            .Where(e => e.SystemProperties.Id != excludeEntryId)
            .Select(e =>
            {
                var clat = Coordinate(e, "lat");
                var clon = Coordinate(e, "lon");

                return new NearbyCentre(
                    e.SystemProperties.Id,
                    FieldValue(e, "name"),
                    FieldValue(e, "uniqueName"),
                    FieldValue(e, "areaName"),
                    clat,
                    clon,
                    clat is double a && clon is double o ? Haversine.DistanceInKm(lon, o, lat, a) : null);
            })
            .Where(c => !IsClosedCentre(c.Name) && !IsClosedCentre(c.UniqueName))
            .Where(c => !requireUniqueName || !string.IsNullOrWhiteSpace(c.UniqueName))
            .ToList();
    }
}
