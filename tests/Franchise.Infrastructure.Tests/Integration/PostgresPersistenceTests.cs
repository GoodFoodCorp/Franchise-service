using System.Net;
using System.Text;
using FluentAssertions;
using Franchise.Application.Common;
using Franchise.Application.Restaurants;
using Franchise.Domain.Entities;
using Franchise.Domain.ValueObjects;
using Franchise.Infrastructure.Bootstrap;
using Franchise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Franchise.Infrastructure.Tests.Integration;

/// <summary>
/// The persistence layer against a real PostgreSQL (the in-memory provider used by the other tests
/// enforces none of this): migrations on an empty schema, unique index, column lengths, foreign
/// key and cascade, jsonb opening hours, column defaults, floating point and bigint round trips,
/// and the delivery quote computed from rows read back from the database.
/// Each test works in its own disposable database.
/// </summary>
[Trait("Category", IntegrationEnvironment.Category)]
public sealed class PostgresPersistenceTests
{
    private const string OperationsMigration = "20261029095247_RestaurantOperations";

    private static readonly DateTimeOffset Friday1200Paris = new(2026, 12, 18, 11, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Friday0400Paris = new(2026, 12, 18, 3, 0, 0, TimeSpan.Zero);

    private static readonly GeoPoint Republique = new(48.8682228, 2.3638221);

    private static Restaurant NewRestaurant(string slug = "lyon", string name = "Good Food Lyon") =>
        new(name, slug, "1 rue de la Paix", "Lyon");

    private static async Task<T> SaveAsync<T>(PostgresSchema schema, T entity)
        where T : class
    {
        await using var db = schema.NewContext();
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private static PostgresException PostgresErrorOf(DbUpdateException ex) =>
        ex.InnerException.Should().BeOfType<PostgresException>().Subject;

    // ── Migrations ──

    [IntegrationFact]
    public async Task Migrations_build_the_whole_schema_on_an_empty_database()
    {
        await using var schema = await PostgresSchema.CreateAsync();

        await schema.MigrateAsync();

        await using var db = schema.NewContext();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.GetAppliedMigrationsAsync()).Should().HaveCount(3);
        (await schema.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('restaurants','suppliers')"))
            .Should().Be(2);
        (await schema.ScalarAsync<string>(
            $"SELECT data_type FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'restaurants' AND column_name = 'OpeningHours'"))
            .Should().Be("jsonb");
        (await schema.ScalarAsync<string>(
            $"SELECT data_type FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'restaurants' AND column_name = 'DeliveryFeeCents'"))
            .Should().Be("bigint");
        (await schema.ScalarAsync<long>(
            $"SELECT count(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'IX_restaurants_Slug' AND indexdef LIKE 'CREATE UNIQUE%'"))
            .Should().Be(1);
    }

    [IntegrationFact]
    public async Task Migrating_an_up_to_date_database_again_changes_nothing()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        await SaveAsync(schema, NewRestaurant());

        await schema.MigrateAsync();

        await using var db = schema.NewContext();
        (await db.Restaurants.CountAsync()).Should().Be(1);
    }

    [IntegrationFact]
    public async Task Replicas_starting_together_migrate_under_the_advisory_lock_without_failing()
    {
        await using var schema = await PostgresSchema.CreateAsync();

        var replicas = Enumerable.Range(0, 4).Select(_ => schema.MigrateAsync()).ToArray();
        await Task.WhenAll(replicas);

        await using var db = schema.NewContext();
        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await db.Database.GetAppliedMigrationsAsync()).Should().HaveCount(3);
    }

    [IntegrationFact]
    public async Task Default_hours_migration_gives_hours_to_restaurants_that_had_none_and_spares_the_others()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await using (var old = schema.NewContext())
        {
            await old.GetService<IMigrator>().MigrateAsync(OperationsMigration);
            var legacyId = Guid.NewGuid();
            var customId = Guid.NewGuid();
            await old.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO restaurants ("Id","Name","Slug","Address","City","Plan","IsActive","CreatedAt")
                VALUES ({legacyId}, 'Legacy', 'legacy', '', '', 'free', true, now())
                """);
            await old.Database.ExecuteSqlInterpolatedAsync($$"""
                INSERT INTO restaurants ("Id","Name","Slug","Address","City","Plan","IsActive","CreatedAt","OpeningHours")
                VALUES ({{customId}}, 'Custom', 'custom', '', '', 'free', true, now(),
                        '[{"day":2,"opens":"09:00:00","closes":"12:00:00","runsPastMidnight":false}]'::jsonb)
                """);

            await schema.MigrateAsync();

            await using var db = schema.NewContext();
            var legacy = await db.Restaurants.SingleAsync(r => r.Id == legacyId);
            legacy.OpeningHours.Should().HaveCount(7).And.OnlyContain(s => s.Opens == new TimeOnly(11, 0) && s.Closes == new TimeOnly(23, 0));
            var custom = await db.Restaurants.SingleAsync(r => r.Id == customId);
            custom.OpeningHours.Should().ContainSingle().Which.Should().Be(
                new OpeningSlot(DayOfWeek.Tuesday, new TimeOnly(9, 0), new TimeOnly(12, 0)));
        }
    }

    [IntegrationFact]
    public async Task Database_defaults_fill_the_operations_columns_of_a_bare_insert()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var id = Guid.NewGuid();
        await using (var db = schema.NewContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO restaurants ("Id","Name","Slug","Address","City","Plan","IsActive","CreatedAt")
                VALUES ({id}, 'Bare', 'bare', '', '', 'free', true, now())
                """);
        }

        await using var read = schema.NewContext();
        var restaurant = await read.Restaurants.SingleAsync(r => r.Id == id);

        restaurant.AcceptingOrders.Should().BeTrue();
        restaurant.PrepTimeMinutes.Should().Be(20);
        restaurant.DeliveryRadiusKm.Should().Be(5);
        restaurant.DeliveryFeeCents.Should().Be(299);
        restaurant.MinimumOrderCents.Should().Be(0);
        restaurant.SeatingCapacity.Should().Be(40);
        restaurant.TimeZone.Should().Be("Europe/Paris");
        restaurant.Phone.Should().BeEmpty();
        restaurant.OpeningHours.Should().BeEmpty();
        restaurant.Location.Should().BeNull();
    }

    // ── Constraints ──

    [IntegrationFact]
    public async Task Two_restaurants_cannot_share_a_slug()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        await SaveAsync(schema, NewRestaurant("paris"));

        var act = () => SaveAsync(schema, NewRestaurant("paris", "Another"));

        var error = PostgresErrorOf((await act.Should().ThrowAsync<DbUpdateException>()).Which);
        error.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        error.ConstraintName.Should().Be("IX_restaurants_Slug");
    }

    [IntegrationFact]
    public async Task Slugs_differing_only_by_case_are_distinct_for_the_database()
    {
        // The entity lowercases the slugs it builds, so this is only reachable around it
        // (hand-edited rows, other services): the unique index is case sensitive.
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        await SaveAsync(schema, NewRestaurant("lille"));
        await using (var db = schema.NewContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO restaurants ("Id","Name","Slug","Address","City","Plan","IsActive","CreatedAt")
                VALUES ({Guid.NewGuid()}, 'Upper', 'LILLE', '', '', 'free', true, now())
                """);
        }

        await using var read = schema.NewContext();
        (await new RestaurantRepository(read).GetBySlugAsync("lille"))!.Name.Should().Be("Good Food Lyon");
        (await new RestaurantRepository(read).GetBySlugAsync("LILLE"))!.Name.Should().Be("Upper");
    }

    [IntegrationFact]
    public async Task A_name_longer_than_its_column_is_rejected_by_the_database()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();

        var act = () => SaveAsync(schema, NewRestaurant("long", new string('n', 201)));

        var error = PostgresErrorOf((await act.Should().ThrowAsync<DbUpdateException>()).Which);
        error.SqlState.Should().Be(PostgresErrorCodes.StringDataRightTruncation);
    }

    [IntegrationFact]
    public async Task A_supplier_of_an_unknown_restaurant_violates_the_foreign_key()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var orphan = NewRestaurant("ghost").AddSupplier("Orphan", "", "", "");

        await using var db = schema.NewContext();
        db.Suppliers.Add(orphan);
        var act = () => db.SaveChangesAsync();

        var error = PostgresErrorOf((await act.Should().ThrowAsync<DbUpdateException>()).Which);
        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [IntegrationFact]
    public async Task Deleting_a_restaurant_deletes_its_suppliers_and_only_its_own()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var doomed = NewRestaurant("doomed");
        doomed.AddSupplier("Bio Farm", "A", "a@example.test", "0100000000");
        doomed.AddSupplier("Bakery", "B", "b@example.test", "0100000001");
        var kept = NewRestaurant("kept");
        kept.AddSupplier("Dairy", "C", "c@example.test", "0100000002");
        await SaveAsync(schema, doomed);
        await SaveAsync(schema, kept);

        await using (var db = schema.NewContext())
        {
            db.Restaurants.Remove(await db.Restaurants.SingleAsync(r => r.Id == doomed.Id));
            await db.SaveChangesAsync();
        }

        await using var read = schema.NewContext();
        (await read.Suppliers.Select(s => s.Name).ToListAsync()).Should().Equal("Dairy");
    }

    // ── Mapping ──

    [IntegrationFact]
    public async Task A_supplier_added_to_an_existing_restaurant_is_inserted_not_updated()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var restaurant = await SaveAsync(schema, NewRestaurant());

        await using (var db = schema.NewContext())
        {
            var loaded = await new RestaurantRepository(db).GetByIdAsync(restaurant.Id);
            loaded!.AddSupplier("Late Supplier", "Jo", "jo@example.test", "0100000003");
            await new UnitOfWork(db).SaveChangesAsync();
        }

        await using var read = schema.NewContext();
        var suppliers = await new SupplierRepository(read).ListByRestaurantAsync(restaurant.Id);
        suppliers.Should().ContainSingle().Which.Email.Should().Be("jo@example.test");
    }

    [IntegrationFact]
    public async Task Operations_survive_a_round_trip_through_jsonb_double_precision_and_bigint()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var restaurant = NewRestaurant();
        restaurant.SetLocation(new GeoPoint(48.856614, 2.352222));
        restaurant.UpdateOperations(
            "+33 1 23 45 67 89",
            "Europe/Paris",
            [
                new OpeningSlot(DayOfWeek.Friday, new TimeOnly(19, 0), new TimeOnly(1, 30)),
                new OpeningSlot(DayOfWeek.Monday, new TimeOnly(11, 30), new TimeOnly(14, 0)),
                new OpeningSlot(DayOfWeek.Monday, new TimeOnly(18, 0), new TimeOnly(22, 15)),
            ],
            35,
            7.25,
            450,
            3_000_000_000L, // does not fit in an int
            120);
        restaurant.SetAcceptingOrders(false);
        await SaveAsync(schema, restaurant);

        await using var db = schema.NewContext();
        var read = await db.Restaurants.SingleAsync(r => r.Id == restaurant.Id);

        read.Latitude.Should().Be(48.856614);
        read.Longitude.Should().Be(2.352222);
        read.DeliveryRadiusKm.Should().Be(7.25);
        read.MinimumOrderCents.Should().Be(3_000_000_000L);
        read.DeliveryFeeCents.Should().Be(450);
        read.PrepTimeMinutes.Should().Be(35);
        read.SeatingCapacity.Should().Be(120);
        read.AcceptingOrders.Should().BeFalse();
        read.Phone.Should().Be("+33 1 23 45 67 89");
        read.OpeningHours.Should().Equal(
            new OpeningSlot(DayOfWeek.Monday, new TimeOnly(11, 30), new TimeOnly(14, 0)),
            new OpeningSlot(DayOfWeek.Monday, new TimeOnly(18, 0), new TimeOnly(22, 15)),
            new OpeningSlot(DayOfWeek.Friday, new TimeOnly(19, 0), new TimeOnly(1, 30)));
        (await schema.ScalarAsync<string>($"""SELECT jsonb_typeof("OpeningHours") FROM restaurants""")).Should().Be("array");
    }

    // ── Repositories ──

    [IntegrationFact]
    public async Task Repository_lists_filters_counts_and_finds_restaurants()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var open = NewRestaurant("a-open", "Aaa Open");
        var closed = NewRestaurant("b-closed", "Bbb Closed");
        closed.Update("Bbb Closed", "2 rue Z", "Nice", false);
        var other = NewRestaurant("c-other", "Ccc Other");
        other.AddSupplier("Bio Farm", "A", "a@example.test", "0100000000");
        foreach (var r in new[] { other, closed, open })
        {
            await SaveAsync(schema, r);
        }

        await using var db = schema.NewContext();
        var repo = new RestaurantRepository(db);

        (await repo.ListAsync(onlyActive: true)).Select(r => r.Slug).Should().Equal("a-open", "c-other");
        (await repo.ListAsync(onlyActive: false)).Select(r => r.Slug).Should().Equal("a-open", "b-closed", "c-other");
        (await repo.CountAsync()).Should().Be(3);
        (await repo.GetBySlugAsync("b-closed"))!.IsActive.Should().BeFalse();
        (await repo.GetBySlugAsync("nope")).Should().BeNull();
        (await repo.GetByIdAsync(Guid.NewGuid())).Should().BeNull();
        (await repo.GetByIdAsync(other.Id))!.Suppliers.Should().ContainSingle().Which.Name.Should().Be("Bio Farm");
    }

    [IntegrationFact]
    public async Task Suppliers_are_listed_per_restaurant_and_can_be_removed()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var mine = NewRestaurant("mine");
        var s2 = mine.AddSupplier("Zucchini", "", "", "");
        mine.AddSupplier("Apples", "", "", "");
        var theirs = NewRestaurant("theirs");
        var foreign = theirs.AddSupplier("Foreign", "", "", "");
        await SaveAsync(schema, mine);
        await SaveAsync(schema, theirs);

        await using (var db = schema.NewContext())
        {
            var repo = new SupplierRepository(db);
            (await repo.ListByRestaurantAsync(mine.Id)).Select(s => s.Name).Should().Equal("Apples", "Zucchini");
            (await repo.GetByIdAsync(foreign.Id))!.IsOwnedBy(mine.Id).Should().BeFalse();
            await repo.RemoveAsync((await repo.GetByIdAsync(s2.Id))!);
            await new UnitOfWork(db).SaveChangesAsync();
        }

        await using var read = schema.NewContext();
        (await new SupplierRepository(read).ListByRestaurantAsync(mine.Id)).Select(s => s.Name).Should().Equal("Apples");
        (await new SupplierRepository(read).ListByRestaurantAsync(theirs.Id)).Should().HaveCount(1);
    }

    // ── Delivery quote on stored data ──

    private static async Task<QuoteDeliveryHandler> QuoteHandlerWithAsync(
        PostgresSchema schema, DateTimeOffset now, Action<Restaurant> configure, Guid[] id)
    {
        var restaurant = NewRestaurant();
        restaurant.SetLocation(Republique);
        configure(restaurant);
        await SaveAsync(schema, restaurant);
        id[0] = restaurant.Id;

        var clock = new Mock<IClock>();
        clock.SetupGet(c => c.UtcNow).Returns(now);
        var db = schema.NewContext();
        return new QuoteDeliveryHandler(new RestaurantRepository(db), Mock.Of<IGeocoder>(), clock.Object);
    }

    [IntegrationFact]
    public async Task Quote_from_a_stored_restaurant_accepts_an_address_inside_the_delivery_zone()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var id = new Guid[1];
        var handler = await QuoteHandlerWithAsync(schema, Friday1200Paris,
            r => r.UpdateOperations("", "Europe/Paris", Restaurant.DefaultOpeningHours.ToList(), 20, 3, 350, 1500, 40), id);

        var quote = await handler.Handle(new QuoteDeliveryQuery(id[0], null, 48.8782228, 2.3638221), default); // about 1.1 km

        quote.CanOrder.Should().BeTrue();
        quote.Refusal.Should().BeNull();
        quote.DistanceKm.Should().BeInRange(1.0, 1.2);
        quote.DeliveryFeeCents.Should().Be(350);
        quote.MinimumOrderCents.Should().Be(1500);
        quote.PickupLatitude.Should().Be(Republique.Latitude);
        quote.PickupLongitude.Should().Be(Republique.Longitude);
    }

    [IntegrationFact]
    public async Task Quote_from_a_stored_restaurant_refuses_an_address_outside_the_zone()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var id = new Guid[1];
        var handler = await QuoteHandlerWithAsync(schema, Friday1200Paris, _ => { }, id);

        var quote = await handler.Handle(new QuoteDeliveryQuery(id[0], null, 45.75, 4.85), default); // Lyon

        quote.CanOrder.Should().BeFalse();
        quote.Refusal.Should().Be("OUTOFZONE");
        quote.DistanceKm.Should().BeGreaterThan(300);
    }

    [IntegrationFact]
    public async Task Quote_from_a_stored_restaurant_follows_stored_opening_hours_and_order_pause()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var closedId = new Guid[1];
        var pausedId = new Guid[1];

        var closed = await QuoteHandlerWithAsync(schema, Friday0400Paris, _ => { }, closedId);
        (await closed.Handle(new QuoteDeliveryQuery(closedId[0], null, 48.8782, 2.3638), default))
            .Refusal.Should().Be("CLOSED");

        await using var other = await PostgresSchema.CreateAsync();
        await other.MigrateAsync();
        var paused = await QuoteHandlerWithAsync(other, Friday1200Paris, r => r.SetAcceptingOrders(false), pausedId);
        (await paused.Handle(new QuoteDeliveryQuery(pausedId[0], null, 48.8782, 2.3638), default))
            .Refusal.Should().Be("PAUSED");
    }

    // ── Tenant import ──

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    [IntegrationFact]
    public async Task Tenant_import_keeps_the_original_ids_and_runs_only_once()
    {
        await using var schema = await PostgresSchema.CreateAsync();
        await schema.MigrateAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var json = $$"""
            {"data":[{"id":"{{first}}","name":"Paris","slug":"Paris","is_active":true,"plan":"pro"},
                     {"id":"{{second}}","name":"Nice","slug":"nice","is_active":false,"plan":null}]}
            """;

        for (var run = 0; run < 2; run++)
        {
            await using var db = schema.NewContext();
            var importer = new TenantImporter(
                new RestaurantRepository(db), new UnitOfWork(db),
                new HttpClient(new StubHandler(json)), NullLogger<TenantImporter>.Instance);
            await importer.ImportAsync("http://auth.test");
        }

        await using var read = schema.NewContext();
        var all = await read.Restaurants.OrderBy(r => r.Slug).ToListAsync();
        all.Select(r => r.Id).Should().BeEquivalentTo([first, second]);
        all.Single(r => r.Id == first).Slug.Should().Be("paris");
        all.Single(r => r.Id == first).Plan.Should().Be("pro");
        all.Single(r => r.Id == second).IsActive.Should().BeFalse();
        all.Single(r => r.Id == second).Plan.Should().Be("free");
    }
}
