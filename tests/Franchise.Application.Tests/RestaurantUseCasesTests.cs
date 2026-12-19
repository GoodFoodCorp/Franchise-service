using FluentAssertions;
using Franchise.Application.Common;
using Franchise.Application.Restaurants;
using Franchise.Domain.Entities;
using Franchise.Domain.Errors;
using Franchise.Domain.Repositories;
using Franchise.Domain.ValueObjects;
using Moq;

namespace Franchise.Application.Tests;

public class RestaurantUseCasesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 11, 0, 0, TimeSpan.Zero);
    private static readonly GeoPoint Paris = new(48.8674, 2.3636);

    private readonly Mock<IRestaurantRepository> _restaurants = new();
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IGeocoder> _geocoder = new();
    private readonly Mock<IClock> _clock = new();

    public RestaurantUseCasesTests() => _clock.Setup(c => c.UtcNow).Returns(Now);

    private static CurrentUser Admin => new("admin", null, ["admin"]);

    private static CurrentUser Manager(Guid id) => new("mgr", id, ["manager"]);

    [Fact]
    public async Task Anonymous_list_only_asks_for_active_restaurants()
    {
        _restaurants.Setup(r => r.ListAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Restaurant("A", "a", "1 rue", "Paris")]);

        var list = await new GetRestaurantsHandler(_restaurants.Object, _clock.Object)
            .Handle(new GetRestaurantsQuery(IncludeInactive: true), default);

        list.Should().ContainSingle().Which.Slug.Should().Be("a");
        _restaurants.Verify(r => r.ListAsync(false, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Admin_can_list_inactive_restaurants()
    {
        _restaurants.Setup(r => r.ListAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var list = await new GetRestaurantsHandler(_restaurants.Object, _clock.Object)
            .Handle(new GetRestaurantsQuery(true, Admin), default);

        list.Should().BeEmpty();
        _restaurants.Verify(r => r.ListAsync(false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Get_by_id_returns_the_restaurant_with_its_opening_status()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);

        var dto = await new GetRestaurantByIdHandler(_restaurants.Object, _clock.Object)
            .Handle(new GetRestaurantByIdQuery(restaurant.Id), default);

        dto.Id.Should().Be(restaurant.Id);
        dto.IsOpenNow.Should().BeTrue();
        dto.OpenState.Should().Be("OPEN");
        dto.ClosesAt.Should().Be("23:00");
        dto.OpeningHours.Should().HaveCount(7);
    }

    [Fact]
    public async Task Get_by_id_of_an_unknown_restaurant_is_not_found()
    {
        var act = () => new GetRestaurantByIdHandler(_restaurants.Object, _clock.Object)
            .Handle(new GetRestaurantByIdQuery(Guid.NewGuid()), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
    }

    [Fact]
    public async Task Quote_without_address_does_not_check_the_distance()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        restaurant.SetLocation(Paris);
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);

        var quote = await new QuoteDeliveryHandler(_restaurants.Object, _geocoder.Object, _clock.Object)
            .Handle(new QuoteDeliveryQuery(restaurant.Id, "  ", null, null), default);

        quote.CanOrder.Should().BeTrue();
        quote.DistanceKm.Should().BeNull();
        _geocoder.Verify(g => g.GeocodeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_is_reserved_to_head_office()
    {
        var handler = new CreateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var act = () => handler.Handle(new CreateRestaurantCommand(Manager(Guid.NewGuid()), "A", "a", "1 rue", "Paris", "free"), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Forbidden);
        _restaurants.Verify(r => r.AddAsync(It.IsAny<Restaurant>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_refuses_an_existing_slug()
    {
        _restaurants.Setup(r => r.GetBySlugAsync("taken", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Restaurant("T", "taken", "x", "y"));
        var handler = new CreateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var act = () => handler.Handle(new CreateRestaurantCommand(Admin, "A", "taken", "1 rue", "Paris", "free"), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Conflict);
    }

    [Fact]
    public async Task Create_generates_the_slug_defaults_the_plan_and_saves()
    {
        _geocoder.Setup(g => g.GeocodeAsync("1 rue, Paris", It.IsAny<CancellationToken>())).ReturnsAsync(Paris);
        Restaurant? added = null;
        _restaurants.Setup(r => r.AddAsync(It.IsAny<Restaurant>(), It.IsAny<CancellationToken>()))
            .Callback<Restaurant, CancellationToken>((r, _) => added = r).Returns(Task.CompletedTask);
        var handler = new CreateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var dto = await handler.Handle(new CreateRestaurantCommand(Admin, "Café Été", "", "1 rue", "Paris", null!), default);

        dto.Slug.Should().Be("cafe-ete");
        dto.Plan.Should().Be("free");
        dto.Latitude.Should().Be(Paris.Latitude);
        added.Should().NotBeNull();
        _uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_by_head_office_can_deactivate_without_moving()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        restaurant.SetLocation(Paris);
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);
        var handler = new UpdateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var dto = await handler.Handle(new UpdateRestaurantCommand(Admin, restaurant.Id, "B", "1 rue", "Paris", false), default);

        dto.IsActive.Should().BeFalse();
        dto.Name.Should().Be("B");
        dto.OpenState.Should().Be("INACTIVE");
        _geocoder.Verify(g => g.GeocodeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_by_a_manager_cannot_change_the_active_flag()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        restaurant.SetLocation(Paris);
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);
        var handler = new UpdateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var dto = await handler.Handle(new UpdateRestaurantCommand(Manager(restaurant.Id), restaurant.Id, "A", "1 rue", "Paris", false), default);

        dto.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task Update_by_a_manager_of_another_restaurant_is_forbidden()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);
        var handler = new SetOrderIntakeHandler(_restaurants.Object, _uow.Object, _clock.Object);

        var act = () => handler.Handle(new SetOrderIntakeCommand(Manager(Guid.NewGuid()), restaurant.Id, false), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public async Task Update_moving_the_address_relocates_the_restaurant()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);
        _geocoder.Setup(g => g.GeocodeAsync("2 rue, Lyon", It.IsAny<CancellationToken>())).ReturnsAsync(new GeoPoint(45.75, 4.85));
        var handler = new UpdateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var dto = await handler.Handle(new UpdateRestaurantCommand(Admin, restaurant.Id, "A", "2 rue", "Lyon", true), default);

        dto.Latitude.Should().Be(45.75);
    }

    [Fact]
    public async Task Update_retries_the_location_of_an_unlocated_restaurant_without_blocking()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);
        _geocoder.Setup(g => g.GeocodeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((GeoPoint?)null);
        var handler = new UpdateRestaurantHandler(_restaurants.Object, _uow.Object, _geocoder.Object, _clock.Object);

        var dto = await handler.Handle(new UpdateRestaurantCommand(Admin, restaurant.Id, "A", "1 rue", "Paris", true), default);

        dto.Latitude.Should().BeNull();
        _uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Set_order_intake_pauses_the_restaurant()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);

        var dto = await new SetOrderIntakeHandler(_restaurants.Object, _uow.Object, _clock.Object)
            .Handle(new SetOrderIntakeCommand(Manager(restaurant.Id), restaurant.Id, false), default);

        dto.AcceptingOrders.Should().BeFalse();
        dto.OpenState.Should().Be("CLOSED_BY_RESTAURANT");
    }

    [Fact]
    public async Task Update_operations_defaults_a_blank_time_zone()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        _restaurants.Setup(r => r.GetByIdAsync(restaurant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(restaurant);
        var handler = new UpdateOperationsHandler(_restaurants.Object, _uow.Object, _clock.Object);

        var dto = await handler.Handle(new UpdateOperationsCommand(
            Admin, restaurant.Id, "0102", " ", [new OpeningSlotDto(DayOfWeek.Monday, "10:00", "12:00")], 15, 3, 199, 1000, 10), default);

        dto.TimeZone.Should().Be(Restaurant.DefaultTimeZone);
        dto.Phone.Should().Be("0102");
        dto.OpeningHours.Should().ContainSingle().Which.Opens.Should().Be("10:00");
        dto.DeliveryFeeCents.Should().Be(199);
    }

    [Fact]
    public async Task Locate_skips_restaurants_already_placed_or_without_address_and_pauses_between_calls()
    {
        var placed = new Restaurant("P", "p", "1 rue", "Paris");
        placed.SetLocation(Paris);
        var noAddress = new Restaurant("N", "n", "", "");
        var one = new Restaurant("1", "one", "1 rue", "Paris");
        var two = new Restaurant("2", "two", "2 rue", "Paris");
        var down = new Restaurant("3", "three", "3 rue", "Paris");
        _restaurants.Setup(r => r.ListAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync([placed, noAddress, one, two, down]);
        _geocoder.Setup(g => g.GeocodeAsync("1 rue, Paris", It.IsAny<CancellationToken>())).ReturnsAsync(Paris);
        _geocoder.Setup(g => g.GeocodeAsync("2 rue, Paris", It.IsAny<CancellationToken>())).ReturnsAsync((GeoPoint?)null);
        _geocoder.Setup(g => g.GeocodeAsync("3 rue, Paris", It.IsAny<CancellationToken>())).ThrowsAsync(new GeocodingUnavailableException("down"));
        var handler = new LocateUnplacedRestaurantsHandler(_restaurants.Object, _uow.Object, _geocoder.Object);

        var located = await handler.Handle(new LocateUnplacedRestaurantsCommand(TimeSpan.Zero), default);

        located.Should().Be(1);
        one.Location.Should().Be(Paris);
        two.Location.Should().BeNull();
        down.Location.Should().BeNull();
        _uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Create_validator_requires_name_address_and_city()
    {
        var validator = new CreateRestaurantValidator();

        validator.Validate(new CreateRestaurantCommand(Admin, "", "s", "", "", "free")).Errors.Should().HaveCount(3);
        validator.Validate(new CreateRestaurantCommand(Admin, "A", "s", "1 rue", "Paris", "free")).IsValid.Should().BeTrue();
        validator.Validate(new CreateRestaurantCommand(Admin, new string('a', 201), "s", "1 rue", "Paris", "free")).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Update_operations_validator_bounds_the_phone_and_requires_hours()
    {
        var validator = new UpdateOperationsValidator();
        var ok = new UpdateOperationsCommand(Admin, Guid.NewGuid(), "01", "Europe/Paris", [], 1, 1, 0, 0, 0);

        validator.Validate(ok).IsValid.Should().BeTrue();
        validator.Validate(ok with { Phone = new string('1', 51) }).IsValid.Should().BeFalse();
        validator.Validate(ok with { OpeningHours = null! }).IsValid.Should().BeFalse();
    }
}
