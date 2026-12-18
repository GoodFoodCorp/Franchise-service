using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Franchise.Api.Controllers;
using Franchise.Api.Middleware;
using Franchise.Application;
using Franchise.Application.Common;
using Franchise.Domain.Entities;
using Franchise.Domain.Repositories;
using Franchise.Domain.ValueObjects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Franchise.Api.Tests;

/// <summary>
/// Provider side of the order-service -> franchise-service contract.
///
/// Contracts/order-franchise.contract.json is a copy of contracts/order-franchise/ at the root of
/// the workspace; order-service plays the same file against its client
/// (internal/adapter/franchiseclient/contract_test.go). Here each request of the contract is
/// replayed against the real controllers, MediatR handlers, domain rules (opening hours, delivery
/// zone) and error middleware, with a fixed clock, a fake geocoder and an in-memory repository
/// instead of PostgreSQL. The response must keep the status, every field of the contract with its
/// JSON type, and the exact value of the fields listed in "exact" (the refusal codes order-service
/// turns into customer messages). Extra fields are allowed.
/// </summary>
public sealed class OrderContractTests
{
    private const string ServiceKey = "contract-service-key";

    // Friday 12:00 in Paris: inside the default opening hours (11:00-23:00).
    private static readonly DateTimeOffset Open = new(2026, 12, 18, 11, 0, 0, TimeSpan.Zero);

    // Friday 04:00 in Paris: closed.
    private static readonly DateTimeOffset Closed = new(2026, 12, 18, 3, 0, 0, TimeSpan.Zero);

    private static readonly GeoPoint RestaurantLocation = new(48.8682228, 2.3638221);
    private static readonly GeoPoint NearBy = new(48.8782228, 2.3638221); // about 1 km away
    private static readonly GeoPoint FarAway = new(45.75, 4.85); // Lyon

    private static readonly string[] KnownStates =
    [
        "the restaurant is open and the address is in its zone",
        "the restaurant is closed at this hour",
        "the restaurant paused its orders",
        "the address is out of the delivery zone",
        "the address cannot be found",
        "the restaurant is inactive",
        "any",
    ];

    private static JsonObject LoadContract() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contracts", "order-franchise.contract.json")))!.AsObject();

    [Fact]
    public async Task Every_interaction_of_the_contract_holds()
    {
        var contract = LoadContract();
        var restaurantId = Guid.Parse(contract["ids"]!["restaurant"]!.GetValue<string>());
        var failures = new List<string>();

        foreach (var interaction in contract["interactions"]!.AsArray().Select(i => i!.AsObject()))
        {
            var name = interaction["name"]!.GetValue<string>();
            var state = interaction["state"]!.GetValue<string>();
            Assert.Contains(state, KnownStates); // a new state needs a fixture in Seed()

            using var host = await StartProviderAsync(state, restaurantId);
            var client = host.GetTestClient();

            var request = interaction["request"]!.AsObject();
            var message = new HttpRequestMessage(new HttpMethod(request["method"]!.GetValue<string>()), request["path"]!.GetValue<string>());
            if (request["headers"] is JsonObject headers)
            {
                foreach (var (key, value) in headers)
                {
                    message.Headers.TryAddWithoutValidation(key, value!.GetValue<string>().Replace("${SERVICE_KEY}", ServiceKey));
                }
            }

            if (request["body"] is { } body)
            {
                message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            var response = await client.SendAsync(message);
            var text = await response.Content.ReadAsStringAsync();

            var expected = interaction["response"]!.AsObject();
            var expectedStatus = expected["status"]!.GetValue<int>();
            if ((int)response.StatusCode != expectedStatus)
            {
                failures.Add($"[{name}] status {(int)response.StatusCode}, contract says {expectedStatus}; body: {text}");
                continue;
            }

            JsonNode? got;
            try
            {
                got = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                failures.Add($"[{name}] response is not JSON: {text}");
                continue;
            }

            var exact = expected["exact"]?.AsArray().Select(p => p!.GetValue<string>()) ?? [];
            var problems = ShapeProblems("$", expected["body"], got).Concat(ExactProblems(exact, expected["body"], got)).Distinct().ToList();
            if (problems.Count > 0)
            {
                failures.Add($"[{name}] {string.Join("; ", problems)}; body: {text}");
            }
        }

        Assert.True(failures.Count == 0, "The response breaks the contract:\n" + string.Join("\n", failures));
    }

    // The checkers themselves must catch a broken response, or the contract proves nothing.
    [Fact]
    public void Checkers_detect_breaking_changes()
    {
        var want = JsonNode.Parse("""{"canOrder":false,"refusal":"CLOSED","deliveryFeeCents":299}""");

        Assert.Contains("$.canOrder: missing", ShapeProblems("$", want, JsonNode.Parse("""{"can_order":false,"refusal":"CLOSED","deliveryFeeCents":299}""")));
        Assert.Contains(ShapeProblems("$", want, JsonNode.Parse("""{"canOrder":false,"refusal":"CLOSED","deliveryFeeCents":"2.99"}""")),
            p => p.StartsWith("$.deliveryFeeCents: expected number"));
        Assert.Contains(ExactProblems(["$.refusal"], want, JsonNode.Parse("""{"canOrder":false,"refusal":"Closed","deliveryFeeCents":299}""")),
            p => p.Contains("expected CLOSED, got Closed"));

        var withExtras = JsonNode.Parse("""{"canOrder":false,"refusal":"CLOSED","deliveryFeeCents":299,"isOpen":false}""");
        Assert.Empty(ShapeProblems("$", want, withExtras));
        Assert.Empty(ExactProblems(["$.refusal", "$.canOrder"], want, withExtras));
    }

    // ── Provider under test: real HTTP pipeline, in-memory persistence ──────────────

    private static async Task<IHost> StartProviderAsync(string state, Guid restaurantId)
    {
        var (restaurant, clock, geocoder) = Seed(state, restaurantId);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["SERVICE_API_KEY"] = ServiceKey;
        builder.Logging.ClearProviders();

        builder.Services.AddApplication();
        builder.Services.AddControllers().AddApplicationPart(typeof(InternalRestaurantsController).Assembly);
        builder.Services.AddSingleton<IRestaurantRepository>(new FakeRestaurants(restaurant));
        builder.Services.AddSingleton<IGeocoder>(geocoder);
        builder.Services.AddSingleton<IClock>(clock);

        var app = builder.Build();
        app.UseMiddleware<RequestIdMiddleware>();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static (Restaurant Restaurant, FixedClock Clock, FakeGeocoder Geocoder) Seed(string state, Guid restaurantId)
    {
        var restaurant = RestaurantFixture.Create(restaurantId);
        var clock = new FixedClock(Open);
        var geocoder = new FakeGeocoder(NearBy);

        switch (state)
        {
            case "the restaurant is open and the address is in its zone":
            case "any":
                break;
            case "the restaurant is closed at this hour":
                clock = new FixedClock(Closed);
                break;
            case "the restaurant paused its orders":
                restaurant.SetAcceptingOrders(false);
                break;
            case "the address is out of the delivery zone":
                geocoder = new FakeGeocoder(FarAway);
                break;
            case "the address cannot be found":
                geocoder = new FakeGeocoder(null);
                break;
            case "the restaurant is inactive":
                restaurant.Update(restaurant.Name, restaurant.Address, restaurant.City, isActive: false);
                break;
            default:
                throw new InvalidOperationException($"Unknown provider state '{state}': add it to KnownStates and Seed().");
        }

        return (restaurant, clock, geocoder);
    }

    private static class RestaurantFixture
    {
        public static Restaurant Create(Guid id)
        {
            var restaurant = Restaurant.Import(id, "Good Food République", "republique", true, "free");
            restaurant.Update("Good Food République", "12 place de la République", "Paris", true);
            restaurant.SetLocation(RestaurantLocation);
            return restaurant;
        }
    }

    // ── Response checks ─────────────────────────────────────────────────────────────

    /// <summary>What <paramref name="got"/> lacks compared to <paramref name="want"/>: a missing key or a
    /// value of another JSON type. Arrays are compared element by element against the first example;
    /// extra keys are ignored.</summary>
    internal static List<string> ShapeProblems(string path, JsonNode? want, JsonNode? got)
    {
        var problems = new List<string>();
        switch (want)
        {
            case JsonObject w:
                if (got is not JsonObject g)
                {
                    problems.Add($"{path}: expected an object, got {KindOf(got)}");
                    break;
                }

                foreach (var (key, value) in w.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (!g.ContainsKey(key))
                    {
                        problems.Add($"{path}.{key}: missing");
                        continue;
                    }

                    problems.AddRange(ShapeProblems($"{path}.{key}", value, g[key]));
                }

                break;

            case JsonArray wa:
                if (got is not JsonArray ga)
                {
                    problems.Add($"{path}: expected an array, got {KindOf(got)}");
                    break;
                }

                if (wa.Count == 0)
                {
                    break;
                }

                if (ga.Count == 0)
                {
                    problems.Add($"{path}: empty array, the contract expects at least one element");
                    break;
                }

                for (var i = 0; i < ga.Count; i++)
                {
                    problems.AddRange(ShapeProblems($"{path}[{i}]", wa[0], ga[i]));
                }

                break;

            default:
                if (KindOf(want) != KindOf(got))
                {
                    problems.Add($"{path}: expected {KindOf(want)}, got {KindOf(got)}");
                }

                break;
        }

        return problems;
    }

    /// <summary>Fields listed in "exact" (paths like "$.status") must have the contract's value, not only its type.
    /// A field present with the value null is not the same as a missing field.</summary>
    internal static List<string> ExactProblems(IEnumerable<string> paths, JsonNode? want, JsonNode? got)
    {
        var problems = new List<string>();
        foreach (var path in paths)
        {
            var (expectedFound, expected) = Lookup(want, path);
            var (actualFound, actual) = Lookup(got, path);
            if (!expectedFound)
            {
                problems.Add($"{path}: listed as exact but absent from the contract body");
            }
            else if (!actualFound)
            {
                problems.Add($"{path}: missing");
            }
            else if (!JsonNode.DeepEquals(expected, actual))
            {
                problems.Add($"{path}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}".Replace("\"", string.Empty));
            }
        }

        return problems;
    }

    private static (bool Found, JsonNode? Value) Lookup(JsonNode? node, string path)
    {
        foreach (var key in path.Replace("$.", string.Empty).Split('.'))
        {
            if (node is not JsonObject o || !o.TryGetPropertyValue(key, out var next))
            {
                return (false, null);
            }

            node = next;
        }

        return (true, node);
    }

    private static string KindOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => "number",
            JsonValueKind.String => "string",
            _ => "null",
        },
        _ => "unknown",
    };
    // ── In-memory collaborators: only what the two endpoints touch ──────────────────

    private sealed class FakeRestaurants(Restaurant restaurant) : IRestaurantRepository
    {
        public Task<Restaurant?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult<Restaurant?>(id == restaurant.Id ? restaurant : null);

        public Task<Restaurant?> GetBySlugAsync(string slug, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Restaurant>> ListAsync(bool onlyActive, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> CountAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task AddAsync(Restaurant r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeGeocoder(GeoPoint? point) : IGeocoder
    {
        public Task<GeoPoint?> GeocodeAsync(string address, CancellationToken ct = default) => Task.FromResult(point);
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }
}
