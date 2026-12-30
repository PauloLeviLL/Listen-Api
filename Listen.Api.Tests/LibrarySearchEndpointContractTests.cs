using System.Text.Json;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Infrastructure.Storage;
using Listen.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Listen.Api.Tests;

public sealed class LibrarySearchEndpointContractTests
{
    [Fact]
    public async Task SearchLoggingEndpointAcceptsTheDesktopRouteAndPayloadContract()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddScoped<ListenDbContext>(_ => null!);
        builder.Services.AddScoped<RecommendationService>(_ => null!);
        builder.Services.AddScoped<YouTubeProvider>(_ => null!);
        builder.Services.AddScoped<IPlaylistCoverStorage>(_ => null!);
        builder.Services.AddHttpClient();
        await using var app = builder.Build();
        app.MapLibraryEndpoints();

        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>(),
            route => route.RoutePattern.RawText == "/api/library/searches");
        Assert.Contains("POST", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        var payload = JsonSerializer.Deserialize<SearchQueryLogRequest>(
            "{\"query\":\"Radiohead\"}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("Radiohead", payload?.Query);
    }
}
