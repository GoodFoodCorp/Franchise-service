using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Franchise.Application.Common;
using Franchise.Infrastructure.Bootstrap;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Franchise.Api.Tests.Integration;

/// <summary>The real API (controllers, MediatR, middleware, JWT, migrations at
/// startup) on a real PostgreSQL database. Only the outside world is faked:
/// auth-service answers "no tenants" (so the default restaurants are seeded),
/// geocoding is disabled and the clock is fixed on a Friday at noon in Paris.</summary>
public sealed class FranchiseApiFactory(string connectionString) : WebApplicationFactory<Program>
{
    public const string JwtSecret = "integration-test-secret-not-a-real-one-0123456789";

    public const string ServiceKey = "integration-test-service-key";

    public static readonly DateTimeOffset Now = new(2026, 12, 18, 11, 0, 0, TimeSpan.Zero);

    private sealed class NoTenantsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json"),
            });
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:FranchiseDb", connectionString);
        builder.UseSetting("JWT_SECRET", JwtSecret);
        builder.UseSetting("SERVICE_API_KEY", ServiceKey);
        builder.UseSetting("GEOCODER_URL", "disabled");
        builder.UseSetting("ADDRESS_SUGGEST_URL", "disabled");
        builder.UseSetting("AUTH_SERVICE_URL", "http://auth-service.invalid");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IClock, FixedClock>();
            services.AddHttpClient<TenantImporter>().ConfigurePrimaryHttpMessageHandler(() => new NoTenantsHandler());
        });
    }

    /// <summary>A bearer access token as auth-service issues them.</summary>
    public static string Token(string role, Guid? restaurantId = null)
    {
        var claims = new List<Claim> { new("sub", "user-1"), new("typ", "access"), new("role_slugs", role) };
        if (restaurantId is { } id)
        {
            claims.Add(new Claim("tenant_id", id.ToString()));
        }

        var token = new JwtSecurityToken(
            "goodfood-auth",
            "goodfood-api",
            claims,
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
