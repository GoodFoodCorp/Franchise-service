using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Franchise.Domain.Entities;
using Franchise.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Franchise.Api.Tests.Integration;

/// <summary>
/// HTTP end to end on a real PostgreSQL: the API boots on an empty database (migrations at startup,
/// default restaurants seeded) and serves the public listing, the delivery quote, the
/// service-to-service quote and the head-office / franchisee management routes, with the rows
/// really written to and read from the database. Each test boots its own host on its own
/// disposable database.
/// </summary>
[Trait("Category", IntegrationEnvironment.Category)]
public sealed class ApiPostgresIntegrationTests
{
    private static readonly GeoPoint Republique = new(48.8682228, 2.3638221);

    private static async Task<(FranchiseApiFactory Factory, PostgresSchema Schema, HttpClient Client)> BootAsync()
    {
        var schema = await PostgresSchema.CreateAsync();
        var factory = new FranchiseApiFactory(schema.ConnectionString);
        return (factory, schema, factory.CreateClient());
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>());

    /// <summary>The seeded "default" restaurant, located at République.</summary>
    private static async Task<Guid> LocateDefaultRestaurantAsync(PostgresSchema schema)
    {
        await using var db = schema.NewContext();
        var restaurant = await db.Restaurants.SingleAsync(r => r.Slug == "default");
        restaurant.SetLocation(Republique);
        restaurant.UpdateOperations("", "Europe/Paris", Restaurant.DefaultOpeningHours.ToList(), 20, 3, 350, 1500, 40);
        await db.SaveChangesAsync();
        return restaurant.Id;
    }

    [IntegrationFact]
    public async Task The_service_boots_on_an_empty_database_migrates_it_and_seeds_the_default_restaurants()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;

        (await client.GetAsync("/healthz")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/readyz")).StatusCode.Should().Be(HttpStatusCode.OK);

        var list = await JsonAsync(await client.GetAsync("/api/restaurants"));
        list.EnumerateArray().Select(r => r.GetProperty("slug").GetString())
            .Should().Equal("montparnasse", "default"); // ordered by name
    }

    [IntegrationFact]
    public async Task The_openapi_document_is_generated_for_every_route()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;

        var response = await client.GetAsync("/docs/v1/openapi.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var paths = (await JsonAsync(response)).GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        paths.Should().Contain("/api/restaurants").And.Contain("/api/franchise/suppliers");
    }

    [IntegrationFact]
    public async Task The_public_listing_hides_inactive_restaurants_except_for_head_office()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        await client.GetAsync("/healthz"); // boot: migrate + seed
        await using (var db = schema.NewContext())
        {
            var closed = await db.Restaurants.SingleAsync(r => r.Slug == "montparnasse");
            closed.Update(closed.Name, closed.Address, closed.City, false);
            await db.SaveChangesAsync();
        }

        var anonymous = await JsonAsync(await client.GetAsync("/api/restaurants?includeInactive=true"));
        var admin = await JsonAsync(await client.SendAsync(
            Request(HttpMethod.Get, "/api/restaurants?includeInactive=true", FranchiseApiFactory.Token("admin"))));

        anonymous.GetArrayLength().Should().Be(1);
        admin.GetArrayLength().Should().Be(2);
    }

    [IntegrationFact]
    public async Task A_restaurant_is_read_back_by_id_and_an_unknown_id_is_a_404()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        await client.GetAsync("/healthz");
        var id = await LocateDefaultRestaurantAsync(schema);

        var found = await client.GetAsync($"/api/restaurants/{id}");
        var missing = await client.GetAsync($"/api/restaurants/{Guid.NewGuid()}");

        found.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonAsync(found);
        body.GetProperty("slug").GetString().Should().Be("default");
        body.GetProperty("latitude").GetDouble().Should().Be(Republique.Latitude);
        body.GetProperty("deliveryFeeCents").GetInt64().Should().Be(350);
        body.GetProperty("isOpenNow").GetBoolean().Should().BeTrue();
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationFact]
    public async Task The_delivery_quote_accepts_the_zone_and_refuses_what_is_too_far()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        await client.GetAsync("/healthz");
        var id = await LocateDefaultRestaurantAsync(schema);

        var near = await JsonAsync(await client.GetAsync($"/api/restaurants/{id}/quote?lat=48.8782228&lng=2.3638221"));
        var far = await JsonAsync(await client.GetAsync($"/api/restaurants/{id}/quote?lat=45.75&lng=4.85"));

        near.GetProperty("canOrder").GetBoolean().Should().BeTrue();
        near.GetProperty("deliveryFeeCents").GetInt64().Should().Be(350);
        near.GetProperty("minimumOrderCents").GetInt64().Should().Be(1500);
        near.GetProperty("distanceKm").GetDouble().Should().BeInRange(1.0, 1.2);
        far.GetProperty("canOrder").GetBoolean().Should().BeFalse();
        far.GetProperty("refusal").GetString().Should().Be("OUTOFZONE");
    }

    [IntegrationFact]
    public async Task The_internal_quote_requires_the_service_key()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        await client.GetAsync("/healthz");
        var id = await LocateDefaultRestaurantAsync(schema);
        var body = new { latitude = 48.8782228, longitude = 2.3638221 };

        var without = await client.SendAsync(Request(HttpMethod.Post, $"/internal/restaurants/{id}/quote", body: body));
        var userJwt = await client.SendAsync(Request(HttpMethod.Post, $"/internal/restaurants/{id}/quote", FranchiseApiFactory.Token("admin"), body));
        var withKey = Request(HttpMethod.Post, $"/internal/restaurants/{id}/quote", body: body);
        withKey.Headers.Add("X-Service-Key", FranchiseApiFactory.ServiceKey);
        var ok = await client.SendAsync(withKey);

        without.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        userJwt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonAsync(ok)).GetProperty("canOrder").GetBoolean().Should().BeTrue();
    }

    [IntegrationFact]
    public async Task Head_office_creates_a_restaurant_that_is_persisted_and_only_head_office_may()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        var body = new { name = "Good Food Lille", slug = "lille", address = "3 rue Faidherbe", city = "Lille", plan = "pro" };

        var anonymous = await client.SendAsync(Request(HttpMethod.Post, "/api/restaurants", body: body));
        var manager = await client.SendAsync(Request(HttpMethod.Post, "/api/restaurants", FranchiseApiFactory.Token("manager", Guid.NewGuid()), body));
        var created = await client.SendAsync(Request(HttpMethod.Post, "/api/restaurants", FranchiseApiFactory.Token("admin"), body));

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        manager.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
        await using var db = schema.NewContext();
        var stored = await db.Restaurants.SingleAsync(r => r.Id == id);
        stored.Slug.Should().Be("lille");
        stored.Plan.Should().Be("pro");
        stored.OpeningHours.Should().HaveCount(7);
    }

    [IntegrationFact]
    public async Task Creating_a_restaurant_whose_slug_exists_in_another_case_is_a_conflict_not_a_server_error()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        var token = FranchiseApiFactory.Token("admin");
        var first = new { name = "Good Food Lille", slug = "lille", address = "3 rue Faidherbe", city = "Lille", plan = "free" };
        var again = new { name = "Good Food Lille 2", slug = "Lille", address = "4 rue Faidherbe", city = "Lille", plan = "free" };
        (await client.SendAsync(Request(HttpMethod.Post, "/api/restaurants", token, first))).StatusCode.Should().Be(HttpStatusCode.Created);

        var duplicate = await client.SendAsync(Request(HttpMethod.Post, "/api/restaurants", token, again));

        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task Simultaneous_creations_of_the_same_slug_give_one_restaurant_and_conflicts_not_server_errors()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        var token = FranchiseApiFactory.Token("admin");
        var body = new { name = "Good Food Lille", slug = "lille", address = "3 rue Faidherbe", city = "Lille", plan = "free" };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.SendAsync(Request(HttpMethod.Post, "/api/restaurants", token, body))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(7);
        await using var db = schema.NewContext();
        (await db.Restaurants.CountAsync(r => r.Slug == "lille")).Should().Be(1);
    }

    [IntegrationFact]
    public async Task A_manager_updates_the_operations_of_their_own_restaurant_only()
    {
        var (factory, schema, client) = await BootAsync();
        await using var _ = schema;
        await using var __ = factory;
        await client.GetAsync("/healthz");
        Guid own, other;
        await using (var db = schema.NewContext())
        {
            own = (await db.Restaurants.SingleAsync(r => r.Slug == "default")).Id;
            other = (await db.Restaurants.SingleAsync(r => r.Slug == "montparnasse")).Id;
        }

        var operations = new
        {
            phone = "+33 1 00 00 00 00",
            timeZone = "Europe/Paris",
            openingHours = new[] { new { day = 1, opens = "10:00", closes = "14:30" } },
            prepTimeMinutes = 25,
            deliveryRadiusKm = 6.5,
            deliveryFeeCents = 390,
            minimumOrderCents = 2000,
            seatingCapacity = 55,
        };
        var token = FranchiseApiFactory.Token("manager", own);

        var forbidden = await client.SendAsync(Request(HttpMethod.Put, $"/api/restaurants/{other}/operations", token, operations));
        var ok = await client.SendAsync(Request(HttpMethod.Put, $"/api/restaurants/{own}/operations", token, operations));

        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var read = schema.NewContext();
        var stored = await read.Restaurants.SingleAsync(r => r.Id == own);
        stored.DeliveryRadiusKm.Should().Be(6.5);
        stored.SeatingCapacity.Should().Be(55);
        stored.OpeningHours.Should().ContainSingle().Which.Should().Be(
            new OpeningSlot(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(14, 30)));
        (await read.Restaurants.SingleAsync(r => r.Id == other)).SeatingCapacity.Should().Be(40);
    }
}
