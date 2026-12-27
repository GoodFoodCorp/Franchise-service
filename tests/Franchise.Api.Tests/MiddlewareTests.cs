using System.Text.Json;
using FluentAssertions;
using Franchise.Api;
using Franchise.Api.Middleware;
using Franchise.Application.Restaurants;
using Franchise.Domain.Errors;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Franchise.Api.Tests;

public class MiddlewareTests
{
    private static DefaultHttpContext NewContext()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static JsonElement Body(DefaultHttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        return JsonDocument.Parse(ctx.Response.Body).RootElement;
    }

    [Theory]
    [InlineData(DomainErrorCode.Validation, 400)]
    [InlineData(DomainErrorCode.NotFound, 404)]
    [InlineData(DomainErrorCode.Forbidden, 403)]
    [InlineData(DomainErrorCode.Conflict, 409)]
    [InlineData((DomainErrorCode)99, 500)]
    public async Task Domain_errors_map_to_http_statuses(DomainErrorCode code, int status)
    {
        var ctx = NewContext();
        ctx.Response.Headers["X-Request-ID"] = "rid-1";
        var middleware = new ExceptionHandlingMiddleware(_ => throw new DomainException(code, "boom"), NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(ctx);

        ctx.Response.StatusCode.Should().Be(status);
        var body = Body(ctx);
        body.GetProperty("error").GetString().Should().Be("boom");
        body.GetProperty("request_id").GetString().Should().Be("rid-1");
    }

    [Fact]
    public async Task Unexpected_errors_are_hidden_behind_a_500()
    {
        var ctx = NewContext();
        var middleware = new ExceptionHandlingMiddleware(_ => throw new InvalidOperationException("secret detail"), NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(ctx);

        ctx.Response.StatusCode.Should().Be(500);
        Body(ctx).GetProperty("error").GetString().Should().Be("Internal server error");
    }

    [Fact]
    public async Task A_successful_request_is_left_untouched()
    {
        var ctx = NewContext();
        var called = false;

        await new ExceptionHandlingMiddleware(_ => { called = true; return Task.CompletedTask; }, NullLogger<ExceptionHandlingMiddleware>.Instance).InvokeAsync(ctx);

        called.Should().BeTrue();
        ctx.Response.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task The_incoming_request_id_is_propagated()
    {
        var ctx = NewContext();
        ctx.Request.Headers["X-Request-ID"] = "abc";

        await new RequestIdMiddleware(_ => Task.CompletedTask).InvokeAsync(ctx);

        ctx.Response.Headers["X-Request-ID"].ToString().Should().Be("abc");
    }

    [Fact]
    public async Task A_request_id_is_generated_when_missing()
    {
        var ctx = NewContext();

        await new RequestIdMiddleware(_ => Task.CompletedTask).InvokeAsync(ctx);

        Guid.TryParse(ctx.Response.Headers["X-Request-ID"].ToString(), out _).Should().BeTrue();
    }

    private static (RestaurantLocationBackfill Service, Mock<IMediator> Mediator) Backfill(Action<Mock<IMediator>> setup)
    {
        var mediator = new Mock<IMediator>();
        setup(mediator);
        var provider = new ServiceCollection().AddSingleton(mediator.Object).BuildServiceProvider();
        return (new RestaurantLocationBackfill(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RestaurantLocationBackfill>.Instance), mediator);
    }

    [Fact]
    public async Task Backfill_asks_the_handler_to_locate_restaurants_with_a_pause()
    {
        var (service, mediator) = Backfill(m => m.Setup(x => x.Send(It.IsAny<LocateUnplacedRestaurantsCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(2));

        await service.StartAsync(default);
        await service.ExecuteTask!;

        mediator.Verify(m => m.Send(It.Is<LocateUnplacedRestaurantsCommand>(c => c.Pause > TimeSpan.Zero), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Backfill_failure_is_never_fatal()
    {
        var (service, _) = Backfill(m => m.Setup(x => x.Send(It.IsAny<LocateUnplacedRestaurantsCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down")));

        await service.StartAsync(default);
        await service.ExecuteTask!;

        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Backfill_cancellation_is_swallowed()
    {
        using var cts = new CancellationTokenSource();
        var (service, _) = Backfill(m => m.Setup(x => x.Send(It.IsAny<LocateUnplacedRestaurantsCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token)));
        cts.Cancel();

        // .NET 10: StartAsync throws on an already-cancelled token (.NET 8 ignored it),
        // so the service is started normally; the cancellation comes from the mediator call.
        await service.StartAsync(default);
        await service.ExecuteTask!;

        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }
}
