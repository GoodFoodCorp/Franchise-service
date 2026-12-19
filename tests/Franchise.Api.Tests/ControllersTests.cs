using System.Security.Claims;
using FluentAssertions;
using Franchise.Api.Controllers;
using Franchise.Application.Common;
using Franchise.Application.Restaurants;
using Franchise.Application.Suppliers;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace Franchise.Api.Tests;

public class ControllersTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private readonly Mock<IMediator> _mediator = new();

    private static ControllerContext Context(bool authenticated, params string[] roles)
    {
        var claims = new List<Claim> { new("sub", "u1"), new("tenant_id", Tenant.ToString()) };
        claims.AddRange(roles.Select(r => new Claim("role_slugs", r)));
        var principal = authenticated ? new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) : new ClaimsPrincipal(new ClaimsIdentity());
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } };
    }

    private static RestaurantDto Dto(Guid? id = null) => new(id ?? Guid.NewGuid(), "A", "a", "1 rue", "Paris", "free", true, "", null, null,
        "Europe/Paris", [], true, "OPEN", null, null, null, true, 20, 5, 299, 0, 40);

    private RestaurantsController Restaurants(ControllerContext ctx) => new(_mediator.Object) { ControllerContext = ctx };

    [Fact]
    public async Task Anonymous_list_is_revalidated_and_has_no_user()
    {
        GetRestaurantsQuery? sent = null;
        _mediator.Setup(m => m.Send(It.IsAny<GetRestaurantsQuery>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<IReadOnlyList<RestaurantDto>>, CancellationToken>((q, _) => sent = (GetRestaurantsQuery)q)
            .ReturnsAsync([Dto()]);
        var controller = Restaurants(Context(false));

        var result = await controller.List();

        result.Should().BeOfType<OkObjectResult>();
        sent!.User.Should().BeNull();
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-cache");
    }

    [Fact]
    public async Task Authenticated_or_inactive_listings_are_never_stored_by_shared_caches()
    {
        GetRestaurantsQuery? sent = null;
        _mediator.Setup(m => m.Send(It.IsAny<GetRestaurantsQuery>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<IReadOnlyList<RestaurantDto>>, CancellationToken>((q, _) => sent = (GetRestaurantsQuery)q)
            .ReturnsAsync([]);
        var controller = Restaurants(Context(true, "admin"));

        await controller.List(includeInactive: true);

        sent!.IncludeInactive.Should().BeTrue();
        sent.User!.IsAdmin.Should().BeTrue();
        controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");

        var anonymous = Restaurants(Context(false));
        await anonymous.List(includeInactive: true);
        anonymous.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");
    }

    [Fact]
    public async Task Get_by_id_sends_the_query()
    {
        var id = Guid.NewGuid();
        _mediator.Setup(m => m.Send(It.Is<GetRestaurantByIdQuery>(q => q.Id == id), It.IsAny<CancellationToken>())).ReturnsAsync(Dto(id));
        var controller = Restaurants(Context(false));

        var result = await controller.GetById(id, default);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RestaurantDto>().Which.Id.Should().Be(id);
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-cache");
    }

    [Fact]
    public async Task Address_suggestions_forward_all_the_parameters()
    {
        _mediator.Setup(m => m.Send(It.IsAny<SuggestAddressesQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AddressSuggestion>)[]);

        var result = await Restaurants(Context(false)).SuggestAddresses("rue", 48.8, 2.3, 3, true);

        result.Should().BeOfType<OkObjectResult>();
        _mediator.Verify(m => m.Send(
            It.Is<SuggestAddressesQuery>(q => q.Query == "rue" && q.Latitude == 48.8 && q.Longitude == 2.3 && q.Limit == 3 && q.Places),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Quote_forwards_the_address_and_coordinates()
    {
        var id = Guid.NewGuid();
        _mediator.Setup(m => m.Send(It.IsAny<QuoteDeliveryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveryQuoteDto(id, true, null, true, true, 1, 299, 0, 20, 30, null, null, null, null));

        var result = await Restaurants(Context(false)).Quote(id, "1 rue", 1.5, 2.5, default);

        result.Should().BeOfType<OkObjectResult>();
        _mediator.Verify(m => m.Send(
            It.Is<QuoteDeliveryQuery>(q => q.RestaurantId == id && q.Address == "1 rue" && q.Latitude == 1.5 && q.Longitude == 2.5),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_returns_201_pointing_at_the_new_restaurant()
    {
        var created = Dto();
        CreateRestaurantCommand? sent = null;
        _mediator.Setup(m => m.Send(It.IsAny<CreateRestaurantCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<RestaurantDto>, CancellationToken>((c, _) => sent = (CreateRestaurantCommand)c)
            .ReturnsAsync(created);

        var result = await Restaurants(Context(true, "admin"))
            .Create(new RestaurantsController.CreateBody("A", "a", "1 rue", "Paris", "free"), default);

        var at = result.Should().BeOfType<CreatedAtActionResult>().Subject;
        at.ActionName.Should().Be(nameof(RestaurantsController.GetById));
        at.RouteValues!["id"].Should().Be(created.Id);
        sent!.User.UserId.Should().Be("u1");
        sent.Slug.Should().Be("a");
    }

    [Fact]
    public async Task Update_operations_and_order_intake_use_the_caller_and_default_missing_hours()
    {
        var id = Guid.NewGuid();
        UpdateOperationsCommand? ops = null;
        _mediator.Setup(m => m.Send(It.IsAny<UpdateOperationsCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<RestaurantDto>, CancellationToken>((c, _) => ops = (UpdateOperationsCommand)c)
            .ReturnsAsync(Dto(id));
        _mediator.Setup(m => m.Send(It.IsAny<SetOrderIntakeCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(Dto(id));
        _mediator.Setup(m => m.Send(It.IsAny<UpdateRestaurantCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(Dto(id));
        var controller = Restaurants(Context(true, "manager"));

        await controller.UpdateOperations(id, new RestaurantsController.OperationsBody("01", "Europe/Paris", null!, 15, 3, 199, 500, 20), default);
        await controller.SetOrderIntake(id, new RestaurantsController.OrderIntakeBody(false), default);
        var updated = await controller.Update(id, new RestaurantsController.UpdateBody("B", "2 rue", "Lyon", true), default);

        ops!.OpeningHours.Should().BeEmpty();
        ops.User.RestaurantId.Should().Be(Tenant);
        ops.SeatingCapacity.Should().Be(20);
        updated.Should().BeOfType<OkObjectResult>();
        _mediator.Verify(m => m.Send(It.Is<SetOrderIntakeCommand>(c => c.Id == id && !c.AcceptingOrders), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Internal_quote_forwards_the_body()
    {
        var id = Guid.NewGuid();
        _mediator.Setup(m => m.Send(It.IsAny<QuoteDeliveryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveryQuoteDto(id, false, "CLOSED", false, true, null, 299, 0, 20, 25, null, null, null, null));
        var controller = new InternalRestaurantsController(_mediator.Object);

        var result = await controller.Quote(id, new InternalRestaurantsController.QuoteBody("1 rue", 1, 2), default);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DeliveryQuoteDto>().Which.Refusal.Should().Be("CLOSED");
        _mediator.Verify(m => m.Send(It.Is<QuoteDeliveryQuery>(q => q.Address == "1 rue" && q.Latitude == 1 && q.Longitude == 2), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Suppliers_list_create_and_delete()
    {
        var supplier = new SupplierDto(Guid.NewGuid(), Tenant, "Metro", "J", "j@x.fr", "01", DateTimeOffset.UtcNow);
        _mediator.Setup(m => m.Send(It.IsAny<GetSuppliersQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<SupplierDto>)[supplier]);
        _mediator.Setup(m => m.Send(It.IsAny<CreateSupplierCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(supplier);
        var controller = new SuppliersController(_mediator.Object) { ControllerContext = Context(true, "manager") };

        (await controller.List(default)).Should().BeOfType<OkObjectResult>();
        var created = await controller.Create(new SuppliersController.CreateBody("Metro", "J", "j@x.fr", "01"), default);
        var deleted = await controller.Delete(supplier.Id, default);

        created.Should().BeOfType<CreatedResult>().Which.Location.Should().Be($"/api/franchise/suppliers/{supplier.Id}");
        deleted.Should().BeOfType<NoContentResult>();
        _mediator.Verify(m => m.Send(It.Is<DeleteSupplierCommand>(c => c.Id == supplier.Id && c.User.RestaurantId == Tenant), It.IsAny<CancellationToken>()), Times.Once);
    }
}
