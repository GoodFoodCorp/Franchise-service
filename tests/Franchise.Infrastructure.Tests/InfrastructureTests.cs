using System.Net;
using System.Text;
using FluentAssertions;
using Franchise.Application.Common;
using Franchise.Domain.Entities;
using Franchise.Domain.Errors;
using Franchise.Domain.Repositories;
using Franchise.Domain.ValueObjects;
using Franchise.Infrastructure.Bootstrap;
using Franchise.Infrastructure.Geocoding;
using Franchise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Franchise.Infrastructure.Tests;

public class InfrastructureTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static FranchiseDbContext NewDb() =>
        new(new DbContextOptionsBuilder<FranchiseDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    // ── ServedCountries ──

    [Fact]
    public void Served_countries_default_to_the_european_union()
    {
        var countries = ServedCountries.FromSetting(null);

        countries.Codes.Should().HaveCount(27).And.Contain("fr");
        countries.AsQueryValue.Should().StartWith("at,be");
        ServedCountries.FromSetting("  ").Codes.Should().Equal(ServedCountries.EuropeanUnion);
    }

    [Fact]
    public void Served_countries_are_normalised_and_deduplicated()
    {
        var countries = ServedCountries.FromSetting("FR, de ,fr,xyz,1a");

        countries.Codes.Should().Equal("fr", "de");
        countries.Contains("DE").Should().BeTrue();
        countries.Contains("it").Should().BeFalse();
        countries.Contains(null).Should().BeFalse();
    }

    [Fact]
    public void Invalid_countries_fall_back_to_the_union()
    {
        new ServedCountries(["xyz", ""]).Codes.Should().HaveCount(27);
    }

    // ── Geocoders ──

    private static (NominatimGeocoder Geocoder, FakeHandler Handler) Geocoder(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://nominatim.test/") };
        return (new NominatimGeocoder(http, new MemoryCache(new MemoryCacheOptions()), ServedCountries.FromSetting("fr"),
            NullLogger<NominatimGeocoder>.Instance), handler);
    }

    [Fact]
    public async Task Nominatim_returns_the_first_place_and_caches_it()
    {
        var (geocoder, handler) = Geocoder(_ => Json("""[{"lat":"48.8566","lon":"2.3522"},{"lat":"1","lon":"1"}]"""));

        var first = await geocoder.GeocodeAsync("1 Rue de Rivoli, Paris");
        var again = await geocoder.GeocodeAsync("  1 RUE DE RIVOLI, PARIS ");

        first.Should().Be(new GeoPoint(48.8566, 2.3522));
        again.Should().Be(first);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Nominatim_sends_the_countries_and_the_escaped_address()
    {
        Uri? seen = null;
        var (geocoder, _) = Geocoder(r => { seen = r.RequestUri; return Json("[]"); });

        await geocoder.GeocodeAsync("a b&c");

        seen!.Query.Should().Contain("countrycodes=fr").And.Contain("q=a%20b%26c");
    }

    [Fact]
    public async Task Nominatim_caches_an_unknown_address_as_null()
    {
        var (geocoder, handler) = Geocoder(_ => Json("[]"));

        (await geocoder.GeocodeAsync("nowhere")).Should().BeNull();
        (await geocoder.GeocodeAsync("nowhere")).Should().BeNull();

        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Nominatim_ignores_unparsable_coordinates()
    {
        var (geocoder, _) = Geocoder(_ => Json("""[{"lat":"x","lon":"2"}]"""));

        (await geocoder.GeocodeAsync("addr")).Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "oops")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task Nominatim_outage_is_reported_and_not_cached(HttpStatusCode status, string body)
    {
        var (geocoder, handler) = Geocoder(_ => Json(body, status));

        var act = () => geocoder.GeocodeAsync("addr");

        await act.Should().ThrowAsync<GeocodingUnavailableException>();
        await act.Should().ThrowAsync<GeocodingUnavailableException>();
        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Disabled_providers_behave_as_unavailable_or_empty()
    {
        var act = () => new DisabledGeocoder().GeocodeAsync("x");
        await act.Should().ThrowAsync<GeocodingUnavailableException>();

        (await new DisabledAddressSuggester().SuggestAsync("x", null, 5)).Should().BeEmpty();
    }

    // ── Persistence ──

    [Fact]
    public async Task Restaurant_repository_stores_finds_lists_and_counts()
    {
        await using var db = NewDb();
        var repo = new RestaurantRepository(db);
        var uow = new UnitOfWork(db);
        var zeta = new Restaurant("Zeta", "zeta", "1 rue", "Paris");
        var alpha = new Restaurant("Alpha", "alpha", "2 rue", "Lyon");
        var closed = Restaurant.Import(Guid.NewGuid(), "Beta", "beta", false, "free");
        alpha.AddSupplier("Metro", "J", "j@x.fr", "01");
        foreach (var r in new[] { zeta, alpha, closed })
        {
            await repo.AddAsync(r);
        }

        await uow.SaveChangesAsync();

        (await repo.CountAsync()).Should().Be(3);
        (await repo.ListAsync(onlyActive: false)).Select(r => r.Name).Should().Equal("Alpha", "Beta", "Zeta");
        (await repo.ListAsync(onlyActive: true)).Select(r => r.Name).Should().Equal("Alpha", "Zeta");
        (await repo.GetBySlugAsync("zeta"))!.Id.Should().Be(zeta.Id);
        (await repo.GetBySlugAsync("nope")).Should().BeNull();
        (await repo.GetByIdAsync(alpha.Id))!.Suppliers.Should().ContainSingle();
        (await repo.GetByIdAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task A_unique_violation_raised_by_the_database_becomes_a_conflict()
    {
        var options = new DbContextOptionsBuilder<FranchiseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new FailingSaveInterceptor(PostgresErrorCodes.UniqueViolation))
            .Options;
        await using var db = new FranchiseDbContext(options);
        await new RestaurantRepository(db).AddAsync(new Restaurant("A", "a", "1", "P"));

        var save = () => new UnitOfWork(db).SaveChangesAsync();

        (await save.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Conflict);
    }

    [Fact]
    public async Task Another_database_error_is_not_hidden_as_a_conflict()
    {
        var options = new DbContextOptionsBuilder<FranchiseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new FailingSaveInterceptor(PostgresErrorCodes.ForeignKeyViolation))
            .Options;
        await using var db = new FranchiseDbContext(options);
        await new RestaurantRepository(db).AddAsync(new Restaurant("A", "a", "1", "P"));

        var save = () => new UnitOfWork(db).SaveChangesAsync();

        await save.Should().ThrowAsync<DbUpdateException>();
    }

    private sealed class FailingSaveInterceptor(string sqlState) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("boom", new PostgresException("boom", "ERROR", "ERROR", sqlState));
    }

    [Fact]
    public async Task Supplier_repository_lists_by_restaurant_and_removes()
    {
        await using var db = NewDb();
        var restaurants = new RestaurantRepository(db);
        var suppliers = new SupplierRepository(db);
        var uow = new UnitOfWork(db);
        var a = new Restaurant("A", "a", "1", "P");
        var b = new Restaurant("B", "b", "1", "P");
        var zed = a.AddSupplier("Zed", "", "", "");
        a.AddSupplier("Acme", "", "", "");
        b.AddSupplier("Other", "", "", "");
        await restaurants.AddAsync(a);
        await restaurants.AddAsync(b);
        await uow.SaveChangesAsync();

        (await suppliers.ListByRestaurantAsync(a.Id)).Select(s => s.Name).Should().Equal("Acme", "Zed");
        (await suppliers.GetByIdAsync(zed.Id))!.Name.Should().Be("Zed");

        await suppliers.RemoveAsync(zed);
        await uow.SaveChangesAsync();

        (await suppliers.GetByIdAsync(zed.Id)).Should().BeNull();
        (await suppliers.ListByRestaurantAsync(a.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task Opening_hours_survive_a_round_trip_through_the_context()
    {
        var id = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<FranchiseDbContext>().UseInMemoryDatabase(id.ToString()).Options;
        var restaurant = new Restaurant("A", "a", "1", "P");
        restaurant.UpdateOperations("01", "Europe/Paris", [new OpeningSlot(DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(12, 0))], 10, 2, 100, 0, 5);
        await using (var db = new FranchiseDbContext(options))
        {
            db.Restaurants.Add(restaurant);
            await db.SaveChangesAsync();
        }

        await using var read = new FranchiseDbContext(options);
        var loaded = await new RestaurantRepository(read).GetByIdAsync(restaurant.Id);

        loaded!.OpeningHours.Should().ContainSingle().Which.Opens.Should().Be(new TimeOnly(8, 0));
        loaded.Phone.Should().Be("01");
    }

    // ── TenantImporter ──

    private static (TenantImporter Importer, Mock<IRestaurantRepository> Repo, Mock<IUnitOfWork> Uow, FakeHandler Handler) Importer(
        int existing, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var repo = new Mock<IRestaurantRepository>();
        repo.Setup(r => r.CountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var uow = new Mock<IUnitOfWork>();
        var handler = new FakeHandler(respond);
        return (new TenantImporter(repo.Object, uow.Object, new HttpClient(handler), NullLogger<TenantImporter>.Instance), repo, uow, handler);
    }

    [Fact]
    public async Task Import_does_nothing_when_restaurants_already_exist()
    {
        var (importer, repo, _, handler) = Importer(3, _ => Json("{}"));

        await importer.ImportAsync("http://auth");

        handler.Calls.Should().Be(0);
        repo.Verify(r => r.AddAsync(It.IsAny<Restaurant>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Import_keeps_the_original_tenant_ids()
    {
        var id = Guid.NewGuid();
        var added = new List<Restaurant>();
        var (importer, repo, uow, _) = Importer(0, r =>
        {
            r.RequestUri!.ToString().Should().Be("http://auth/api/tenants");
            return Json($$"""{"data":[{"id":"{{id}}","name":"Old","slug":"old","is_active":false,"plan":null}]}""");
        });
        repo.Setup(r => r.AddAsync(It.IsAny<Restaurant>(), It.IsAny<CancellationToken>()))
            .Callback<Restaurant, CancellationToken>((r, _) => added.Add(r)).Returns(Task.CompletedTask);

        await importer.ImportAsync("http://auth");

        var restaurant = added.Should().ContainSingle().Subject;
        restaurant.Id.Should().Be(id);
        restaurant.IsActive.Should().BeFalse();
        restaurant.Plan.Should().Be("free");
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Import_seeds_the_defaults_when_auth_service_has_no_tenants()
    {
        var added = new List<Restaurant>();
        var (importer, repo, uow, _) = Importer(0, _ => Json("""{"data":[]}"""));
        repo.Setup(r => r.AddAsync(It.IsAny<Restaurant>(), It.IsAny<CancellationToken>()))
            .Callback<Restaurant, CancellationToken>((r, _) => added.Add(r)).Returns(Task.CompletedTask);

        await importer.ImportAsync("http://auth");

        added.Select(r => r.Slug).Should().Equal("default", "montparnasse");
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Dependency injection ──

    private static ServiceProvider Build(params (string Key, string? Value)[] settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();
        return new ServiceCollection().AddLogging().AddInfrastructure(config).BuildServiceProvider();
    }

    [Fact]
    public void The_connection_string_is_required()
    {
        var act = () => new ServiceCollection().AddInfrastructure(new ConfigurationBuilder().Build());

        act.Should().Throw<InvalidOperationException>().WithMessage("*FranchiseDb*");
    }

    [Fact]
    public void The_database_connection_never_probes_gss_encryption()
    {
        using var provider = Build(("ConnectionStrings:FranchiseDb", "Host=x;Database=y"));
        using var scope = provider.CreateScope();

        var connectionString = scope.ServiceProvider.GetRequiredService<FranchiseDbContext>().Database.GetConnectionString();

        new NpgsqlConnectionStringBuilder(connectionString).GssEncryptionMode.Should().Be(GssEncryptionMode.Disable);
    }

    [Fact]
    public void Default_wiring_uses_nominatim_and_photon()
    {
        using var provider = Build(("ConnectionStrings:FranchiseDb", "Host=x;Database=y"));
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IGeocoder>().Should().BeOfType<NominatimGeocoder>();
        scope.ServiceProvider.GetRequiredService<IAddressSuggester>().Should().BeOfType<PhotonAddressSuggester>();
        scope.ServiceProvider.GetRequiredService<IRestaurantRepository>().Should().BeOfType<RestaurantRepository>();
        scope.ServiceProvider.GetRequiredService<ISupplierRepository>().Should().BeOfType<SupplierRepository>();
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeOfType<UnitOfWork>();
        scope.ServiceProvider.GetRequiredService<IClock>().Should().BeOfType<SystemClock>();
        scope.ServiceProvider.GetRequiredService<TenantImporter>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<ServedCountries>().Codes.Should().HaveCount(27);
    }

    [Fact]
    public void Providers_can_be_disabled_and_custom_urls_get_a_trailing_slash()
    {
        using var disabled = Build(("ConnectionStrings:FranchiseDb", "Host=x"), ("GEOCODER_URL", "disabled"), ("ADDRESS_SUGGEST_URL", "disabled"), ("GEOCODER_COUNTRIES", "fr"));
        disabled.GetRequiredService<IGeocoder>().Should().BeOfType<DisabledGeocoder>();
        disabled.GetRequiredService<IAddressSuggester>().Should().BeOfType<DisabledAddressSuggester>();
        disabled.GetRequiredService<ServedCountries>().Codes.Should().Equal("fr");

        using var custom = Build(("ConnectionStrings:FranchiseDb", "Host=x"), ("GEOCODER_URL", "https://geo.local"), ("ADDRESS_SUGGEST_URL", "https://photon.local/"));
        custom.GetRequiredService<IGeocoder>().Should().BeOfType<NominatimGeocoder>();
        custom.GetRequiredService<IAddressSuggester>().Should().BeOfType<PhotonAddressSuggester>();
    }
}
