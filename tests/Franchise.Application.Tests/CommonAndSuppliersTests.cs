using FluentAssertions;
using FluentValidation;
using Franchise.Application.Common;
using Franchise.Application.Suppliers;
using Franchise.Domain.Entities;
using Franchise.Domain.Errors;
using Franchise.Domain.Repositories;
using Franchise.Domain.ValueObjects;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Franchise.Application.Tests;

public class CommonAndSuppliersTests
{
    private static CurrentUser Manager(Guid id) => new("mgr", id, ["manager"]);

    [Fact]
    public void Roles_are_detected()
    {
        new CurrentUser("u", null, ["admin"]).IsAdmin.Should().BeTrue();
        new CurrentUser("u", null, ["admin"]).IsManager.Should().BeFalse();
        new CurrentUser("u", null, ["manager"]).IsManager.Should().BeTrue();
    }

    [Fact]
    public void A_manager_with_an_empty_restaurant_id_is_refused()
    {
        var act = () => new CurrentUser("u", Guid.Empty, ["manager"]).RequireOwnRestaurant();

        act.Should().Throw<DomainException>().Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public void A_manager_gets_their_own_restaurant()
    {
        var id = Guid.NewGuid();

        Manager(id).RequireOwnRestaurant().Should().Be(id);
    }

    [Fact]
    public void System_clock_returns_the_current_time()
    {
        var before = DateTimeOffset.UtcNow;

        new SystemClock().UtcNow.Should().BeOnOrAfter(before);
    }

    [Fact]
    public void Opening_slot_dto_is_parsed_from_HH_mm()
    {
        var slot = new OpeningSlotDto(DayOfWeek.Friday, "09:30", "18:45").ToDomain();

        slot.Should().Be(new OpeningSlot(DayOfWeek.Friday, new TimeOnly(9, 30), new TimeOnly(18, 45)));
    }

    [Theory]
    [InlineData("9h", "18:00")]
    [InlineData("09:00", "")]
    public void Malformed_opening_slot_is_a_validation_error(string opens, string closes)
    {
        var act = () => new OpeningSlotDto(DayOfWeek.Friday, opens, closes).ToDomain();

        act.Should().Throw<DomainException>().Which.Code.Should().Be(DomainErrorCode.Validation);
    }

    [Fact]
    public void Quote_dto_maps_refusal_and_points()
    {
        var quote = new DeliveryQuote(false, QuoteRefusal.OutOfZone, true, true, 7.5, 299, 0, 20, 45,
            new GeoPoint(1, 2), new GeoPoint(3, 4));
        var id = Guid.NewGuid();

        var dto = quote.ToDto(id);

        dto.Refusal.Should().Be("OUTOFZONE");
        dto.RestaurantId.Should().Be(id);
        dto.PickupLatitude.Should().Be(1);
        dto.DropoffLongitude.Should().Be(4);
        new DeliveryQuote(true, QuoteRefusal.None, true, true, null, 0, 0, 1, 1, null, null).ToDto(id).Refusal.Should().BeNull();
    }

    [Fact]
    public void Restaurant_dto_exposes_the_next_opening_when_outside_hours()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        var night = new DateTimeOffset(2026, 12, 16, 2, 0, 0, TimeSpan.Zero);

        var dto = restaurant.ToDto(night);

        dto.OpenState.Should().Be("OUTSIDE_HOURS");
        dto.NextOpeningTime.Should().Be("11:00");
        dto.NextOpeningDay.Should().NotBeNull();
        dto.ClosesAt.Should().BeNull();
    }

    [Fact]
    public void A_restaurant_without_hours_is_NO_HOURS()
    {
        var restaurant = new Restaurant("A", "a", "1 rue", "Paris");
        restaurant.UpdateOperations("", "Europe/Paris", [], 20, 5, 0, 0, 10);

        restaurant.ToDto(DateTimeOffset.UtcNow).OpenState.Should().Be("NO_HOURS");
    }

    [Fact]
    public async Task Validation_behavior_passes_when_valid_and_throws_with_all_messages_otherwise()
    {
        var behavior = new ValidationBehavior<CreateSupplierCommand, SupplierDto>([new CreateSupplierValidator()]);
        var dto = new SupplierDto(Guid.NewGuid(), Guid.NewGuid(), "n", "c", "e", "p", DateTimeOffset.UtcNow);

        var ok = await behavior.Handle(new CreateSupplierCommand(Manager(Guid.NewGuid()), "Metro", "J", "j@x.fr", "1"), () => Task.FromResult(dto), default);
        ok.Should().Be(dto);

        var act = () => behavior.Handle(new CreateSupplierCommand(Manager(Guid.NewGuid()), "", "J", "bad", "1"), () => Task.FromResult(dto), default);
        var ex = (await act.Should().ThrowAsync<DomainException>()).Which;
        ex.Code.Should().Be(DomainErrorCode.Validation);
        ex.Message.Should().Contain("Name").And.Contain("Email");
    }

    [Fact]
    public async Task Without_validators_the_behavior_just_calls_next()
    {
        var behavior = new ValidationBehavior<GetSuppliersQuery, int>([]);

        (await behavior.Handle(new GetSuppliersQuery(Manager(Guid.NewGuid())), () => Task.FromResult(42), default)).Should().Be(42);
    }

    [Fact]
    public void Supplier_validator_accepts_a_blank_email()
    {
        new CreateSupplierValidator().Validate(new CreateSupplierCommand(Manager(Guid.NewGuid()), "Metro", "", "", "")).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Suppliers_of_the_own_restaurant_are_listed_as_dtos()
    {
        var id = Guid.NewGuid();
        var supplier = Restaurant.Import(id, "A", "a", true, "free").AddSupplier("Metro", "J", "j@x.fr", "01");
        var suppliers = new Mock<ISupplierRepository>();
        suppliers.Setup(s => s.ListByRestaurantAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync([supplier]);

        var list = await new GetSuppliersHandler(suppliers.Object).Handle(new GetSuppliersQuery(Manager(id)), default);

        list.Should().ContainSingle().Which.Name.Should().Be("Metro");
    }

    [Fact]
    public async Task Create_supplier_of_a_vanished_restaurant_is_not_found()
    {
        var handler = new CreateSupplierHandler(new Mock<IRestaurantRepository>().Object, new Mock<IUnitOfWork>().Object);

        var act = () => handler.Handle(new CreateSupplierCommand(Manager(Guid.NewGuid()), "Metro", "", "", ""), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
    }

    [Fact]
    public async Task Delete_supplier_removes_an_owned_supplier_and_saves()
    {
        var id = Guid.NewGuid();
        var supplier = Restaurant.Import(id, "A", "a", true, "free").AddSupplier("Metro", "J", "j@x.fr", "01");
        var suppliers = new Mock<ISupplierRepository>();
        var uow = new Mock<IUnitOfWork>();
        suppliers.Setup(s => s.GetByIdAsync(supplier.Id, It.IsAny<CancellationToken>())).ReturnsAsync(supplier);

        await new DeleteSupplierHandler(suppliers.Object, uow.Object).Handle(new DeleteSupplierCommand(Manager(id), supplier.Id), default);

        suppliers.Verify(s => s.RemoveAsync(supplier, It.IsAny<CancellationToken>()), Times.Once);
        uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_unknown_supplier_is_not_found()
    {
        var handler = new DeleteSupplierHandler(new Mock<ISupplierRepository>().Object, new Mock<IUnitOfWork>().Object);

        var act = () => handler.Handle(new DeleteSupplierCommand(Manager(Guid.NewGuid()), Guid.NewGuid()), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
    }

    [Fact]
    public void AddApplication_registers_mediator_validators_and_the_validation_pipeline()
    {
        var services = new ServiceCollection().AddApplication();
        using var provider = services.BuildServiceProvider();

        provider.GetService<IMediator>().Should().NotBeNull();
        provider.GetServices<IValidator<CreateSupplierCommand>>().Should().ContainSingle();
        services.Should().Contain(d => d.ServiceType == typeof(IPipelineBehavior<,>));
    }
}
