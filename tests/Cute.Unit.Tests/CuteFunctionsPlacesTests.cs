using Cute.Lib.Contentful.BulkActions.Actions;
using Cute.Lib.Scriban;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Scriban;
using Scriban.Runtime;

namespace Cute.Unit.Tests;

[Collection("CuteFunctions.GoogleApiKey")]
public class CuteFunctionsPlacesTests
{
    private static string Render(string template, JObject dataLocation)
    {
        var scriptObject = new ScriptObject();
        scriptObject.SetValue("cute", new CuteFunctions(), true);
        scriptObject.SetValue("dataLocation", dataLocation, true);

        // Same renderer settings as GenerateBulkAction.RenderTemplate
        return Template.Parse(template).Render(scriptObject, memberRenamer: member => char.ToLowerInvariant(member.Name[0]) + member.Name[1..]);
    }

    [Fact]
    public void NearbyPlaces_IsCallableFromPrompt_AndRequiresGoogleKey()
    {
        CuteFunctions.GoogleApiKey = null;

        var location = JObject.Parse("""{ "latLon": { "lat": 52.3731, "lon": 4.8926 } }""");

        var act = () => Render("{{ cute.nearby_places dataLocation.latLon.lat dataLocation.latLon.lon 500 }}", location);

        // Reaching the key check proves the function is bound as 'nearby_places'
        // and that JValue coordinates convert to numbers.
        act.Should().Throw<Exception>()
            .Where(e => e.ToString().Contains("Cute__GoogleApiKey"));
    }

    [Fact]
    public void NearbyPlaces_RejectsNonNumericCoordinates()
    {
        CuteFunctions.GoogleApiKey = "dummy";

        var location = JObject.Parse("""{ "latLon": { "lat": "not-a-number", "lon": 4.8926 } }""");

        var act = () => Render("{{ cute.nearby_places dataLocation.latLon.lat dataLocation.latLon.lon }}", location);

        act.Should().Throw<Exception>()
            .Where(e => e.ToString().Contains("must be a number"));

        CuteFunctions.GoogleApiKey = null;
    }

    [Theory]
    [InlineData("Dam Square", "Dam Square")]
    [InlineData("  \"Dam Square\"  ", "Dam Square")]
    [InlineData("\u201CDe 9 Straatjes\u201D", "De 9 Straatjes")]
    [InlineData("'Rokin'", "Rokin")]
    [InlineData("\n\nZuidas Mahlerlaan\r\nBecause it is the nearest station.", "Zuidas Mahlerlaan")]
    [InlineData("", "")]
    [InlineData("   \n  ", "")]
    public void ToSingleLine_KeepsOnlyTheValue(string input, string expected)
    {
        GenerateBulkAction.ToSingleLine(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("zzzAmsterdam, Amstel (CLOSED)", true)]
    [InlineData("zzAMSTERDAM, Singel(closed)", true)]
    [InlineData("AMSTERDAM, Sloterdijk Station (Closed)", true)]
    [InlineData("Amsterdam, Sloterdijk", false)]
    [InlineData("Herengracht 280", false)]
    [InlineData(null, false)]
    public void IsClosedCentre_DetectsClosedMarkers(string? value, bool expected)
    {
        CuteFunctions.IsClosedCentre(value).Should().Be(expected);
    }

    [Fact]
    public void LocationProfile_IsCallableFromPrompt_AndRequiresGoogleKey()
    {
        CuteFunctions.GoogleApiKey = null;

        var location = JObject.Parse("""{ "latLon": { "lat": 45.7605, "lon": 4.8590 }, "address1": "Rue de la Villette 5" }""");

        var act = () => Render("{{ cute.location_profile dataLocation.latLon.lat dataLocation.latLon.lon dataLocation.address1 }}", location);

        act.Should().Throw<Exception>()
            .Where(e => e.ToString().Contains("Cute__GoogleApiKey"));
    }

    [Theory]
    [InlineData("La Part-Dieu", "part dieu")]
    [InlineData("Part-Dieu", "part dieu")]
    [InlineData("Part Dieu", "part dieu")]
    [InlineData("Les Halles", "halles")]
    [InlineData("L'Opéra", "opera")]
    [InlineData("De 9 Straatjes", "9 straatjes")]
    [InlineData("The Shard", "shard")]
    [InlineData("Theobalds Road", "theobalds road")]
    [InlineData("Delft", "delft")]
    [InlineData("Zürich Airport", "zurich airport")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void NormaliseName_IgnoresLeadingArticlesAccentsAndHyphens(string? input, string expected)
    {
        CuteFunctions.NormaliseName(input).Should().Be(expected);
    }

    [Fact]
    public void ParseLocationAreas_CollectsAreasMostSpecificFirst()
    {
        var response = JObject.Parse("""
            {
              "status": "OK",
              "results": [
                {
                  "types": [ "premise" ],
                  "address_components": [
                    { "long_name": "Tour Part-Dieu", "types": [ "premise" ] },
                    { "long_name": "Rue Servient", "types": [ "route" ] },
                    { "long_name": "La Part-Dieu", "types": [ "neighborhood", "political" ] },
                    { "long_name": "3e Arrondissement", "types": [ "sublocality_level_1", "sublocality", "political" ] },
                    { "long_name": "Lyon", "types": [ "locality", "political" ] }
                  ]
                },
                {
                  "types": [ "route" ],
                  "address_components": [
                    { "long_name": "Boulevard Vivier Merle", "types": [ "route" ] },
                    { "long_name": "Lyon", "types": [ "locality", "political" ] }
                  ]
                }
              ]
            }
            """);

        var areas = CuteFunctions.ParseLocationAreas(response);

        areas.Buildings.Should().Equal("Tour Part-Dieu");
        areas.Neighbourhoods.Should().Equal("La Part-Dieu");
        areas.Sublocalities.Should().Equal("3e Arrondissement");
        areas.Localities.Should().Equal("Lyon");
        areas.Streets.Should().Equal("Rue Servient", "Boulevard Vivier Merle");
        areas.Airports.Should().BeEmpty();
        areas.AreaChain.Should().Equal("La Part-Dieu", "3e Arrondissement", "Lyon");
    }

    [Theory]
    [InlineData("Regus", "Grosvenor Gardens", "London", null, "Regus - Grosvenor Gardens - London")]
    [InlineData("Regus", "Kalmar", "Kalmar", "Kalmar", "Regus - Kalmar")]
    [InlineData("Spaces", "Zurich Airport", "Zürich", "Zurich Airport", "Spaces - Zurich Airport")]
    [InlineData("Spaces", "Terminal 1", "Zürich", "Zurich Airport", "Spaces - Terminal 1 - Zurich Airport")]
    [InlineData("Regus", "Part Dieu Plaza", "Lyon", "La Part-Dieu", "Regus - Part Dieu Plaza - Lyon")]
    [InlineData("Regus", "Den Haag Centraal", "Den Haag", "Centrum", "Regus - Den Haag Centraal")]
    [InlineData("Regus", "Lyonnais", "Lyon", null, "Regus - Lyonnais - Lyon")]
    [InlineData("HQ", "Rokin", "", null, "HQ - Rokin")]
    public void GoogleName_FollowsBrandNameCityRules(string brand, string name, string city, string? area, string expected)
    {
        CuteFunctions.GoogleName(brand, name, city, area).Should().Be(expected);
    }

    [Fact]
    public void GoogleName_IsCallableFromPrompt()
    {
        var location = JObject.Parse("""
            { "uniqueName": "Grosvenor Gardens", "city": "London", "areaName": "Victoria", "dataBrandEntry": { "name": "Regus" } }
            """);

        Render("{{ cute.google_name dataLocation.dataBrandEntry.name dataLocation.uniqueName dataLocation.city dataLocation.areaName }}", location)
            .Should().Be("Regus - Grosvenor Gardens - London");
    }

    [Theory]
    [InlineData("Zuidas", "Zuidas", true)]
    [InlineData("Zuidoost", "Amsterdam-Zuidoost", true)]
    [InlineData("Amsterdam Airport Schiphol", "Amsterdam Airport Schiphol (AMS)", true)]
    [InlineData("La Part-Dieu", "Part Dieu", true)]
    [InlineData("Part-Dieu", "Lyon", false)]
    [InlineData("Zuidas", "Buitenveldert", false)]
    [InlineData("", "Zuidas", false)]
    public void AreaMatches_ComparesWholeWordsAfterNormalising(string area, string googleArea, bool expected)
    {
        CuteFunctions.AreaMatches(area, googleArea).Should().Be(expected);
    }

    [Theory]
    [InlineData(true, 0, 0, 0, "YES")]
    [InlineData(false, 0, 0, 0, "NO - Google does not place")]
    [InlineData(true, 3, 0, 0, "NO - other IWG centres share")]
    [InlineData(true, 0, 1, 0, "NO - another IWG centre is already named")]
    [InlineData(true, 2, 1, 0, "NO - another IWG centre is already named")]
    [InlineData(true, 0, 0, 1, "NO - another IWG centre is a short walk away")]
    [InlineData(true, 2, 0, 1, "NO - another IWG centre is a short walk away")]
    public void EvaluateAreaAsName_OnlyAllowsAnUnsharedConfirmedArea(bool inside, int sharing, int named, int veryClose, string expectedStart)
    {
        CuteFunctions.EvaluateAreaAsName(inside, sharing, named, veryClose).Should().StartWith(expectedStart);
    }

    [Fact]
    public void AreaNameCheck_And_NearbyAreas_AreCallableFromPrompt_AndRequireGoogleKey()
    {
        CuteFunctions.GoogleApiKey = null;

        var location = JObject.Parse("""{ "latLon": { "lat": 52.3399, "lon": 4.8698 }, "areaName": "Zuidas", "sys": { "id": "x" } }""");

        var check = () => Render("{{ cute.area_name_check dataLocation.latLon.lat dataLocation.latLon.lon dataLocation.areaName dataLocation.sys.id 5 25 }}", location);
        var areas = () => Render("{{ cute.nearby_areas dataLocation.latLon.lat dataLocation.latLon.lon 1 dataLocation.sys.id }}", location);

        check.Should().Throw<Exception>().Where(e => e.ToString().Contains("Cute__GoogleApiKey"));
        areas.Should().Throw<Exception>().Where(e => e.ToString().Contains("Cute__GoogleApiKey"));
    }
}
