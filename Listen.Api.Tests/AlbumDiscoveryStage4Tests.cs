using System.Net;
using System.Text;
using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;

namespace Listen.Api.Tests;

public sealed class AlbumDiscoveryStage4Tests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request, cancellationToken));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task DeezerAlbumSearch_AcceptsAllRecordTypesAndOrdersByCategoryPreservingOriginalOrder()
    {
        const string deezerJson = """
            {
              "data": [
                { "id": 1, "title": "Single Hit", "record_type": "single", "nb_tracks": 1, "cover_xl": "https://img/1.jpg", "artist": { "name": "Artist" } },
                { "id": 2, "title": "Mystery Release", "record_type": "other", "nb_tracks": 5, "cover_xl": "https://img/2.jpg", "artist": { "name": "Artist" } },
                { "id": 3, "title": "Greatest Hits", "record_type": "COMPILATION", "nb_tracks": 20, "cover_xl": "https://img/3.jpg", "artist": { "name": "Artist" } },
                { "id": 4, "title": "Mini EP", "record_type": "Ep", "nb_tracks": 4, "cover_xl": "https://img/4.jpg", "artist": { "name": "Artist" } },
                { "id": 5, "title": "First Album", "record_type": "album", "nb_tracks": 10, "cover_xl": "https://img/5.jpg", "artist": { "name": "Artist" } },
                { "id": 6, "title": "Second Album", "record_type": "ALBUM", "nb_tracks": 12, "cover_xl": "https://img/6.jpg", "artist": { "name": "Artist" } },
                { "id": 7, "title": "Best Of", "record_type": "compile", "nb_tracks": 15, "cover_xl": "https://img/7.jpg", "artist": { "name": "Artist" } }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var albums = await provider.SearchAlbumMetadataAsync("Artist", "https://api.test", limit: 10);

        Assert.Equal(7, albums.Count);
        Assert.Equal(new[] { "First Album", "Second Album", "Mini EP", "Greatest Hits", "Best Of", "Single Hit", "Mystery Release" },
            albums.Select(a => a.Title));
    }

    [Fact]
    public async Task DeezerAlbumSearch_AppliesLimitAfterOrdering()
    {
        const string deezerJson = """
            {
              "data": [
                { "id": 1, "title": "Single 1", "record_type": "single", "nb_tracks": 1, "artist": { "name": "Artist" } },
                { "id": 2, "title": "Single 2", "record_type": "single", "nb_tracks": 1, "artist": { "name": "Artist" } },
                { "id": 3, "title": "Studio Album", "record_type": "album", "nb_tracks": 10, "artist": { "name": "Artist" } }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var albums = await provider.SearchAlbumMetadataAsync("Artist", "https://api.test", limit: 1);

        var album = Assert.Single(albums);
        Assert.Equal("Studio Album", album.Title);
    }

    [Fact]
    public async Task DeezerAlbumSearch_PreservesHomonymsAndDistinctTypes_DeduplicatesEquivalentEditions()
    {
        const string deezerJson = """
            {
              "data": [
                { "id": 10, "title": "1989", "record_type": "album", "nb_tracks": 13, "artist": { "name": "Taylor Swift" } },
                { "id": 11, "title": "1989 (Deluxe Edition)", "record_type": "album", "nb_tracks": 16, "artist": { "name": "Taylor Swift" } },
                { "id": 12, "title": "1989", "record_type": "single", "nb_tracks": 1, "artist": { "name": "Taylor Swift" } },
                { "id": 13, "title": "1989", "record_type": "album", "nb_tracks": 10, "artist": { "name": "Ryan Adams" } }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var albums = await provider.SearchAlbumMetadataAsync("1989", "https://api.test", limit: 10);

        Assert.Equal(3, albums.Count);
        Assert.Contains(albums, a => a.Artist == "Taylor Swift" && a.SourceAlbumId == "10");
        Assert.Contains(albums, a => a.Artist == "Ryan Adams" && a.SourceAlbumId == "13");
        Assert.Contains(albums, a => a.Artist == "Taylor Swift" && a.SourceAlbumId == "12");
    }

    [Fact]
    public async Task DeezerAlbumSearch_PreservesMissingAndNullRecordTypesAsUnknown()
    {
        const string deezerJson = """
            {
              "data": [
                { "id": 1, "title": "Missing Type", "nb_tracks": 3, "artist": { "name": "Artist" } },
                { "id": 2, "title": "Null Type", "record_type": null, "nb_tracks": 3, "artist": { "name": "Artist" } },
                { "id": 3, "title": "Empty Type", "record_type": "", "nb_tracks": 3, "artist": { "name": "Artist" } },
                { "id": 4, "title": "Traditional Album", "record_type": "album", "nb_tracks": 10, "artist": { "name": "Artist" } }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deezerJson, Encoding.UTF8, "application/json")
            }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var albums = await provider.SearchAlbumMetadataAsync("Artist", "https://api.test", limit: 10);

        Assert.Equal(new[] { "Traditional Album", "Missing Type", "Null Type", "Empty Type" },
            albums.Select(a => a.Title));
    }

    [Fact]
    public async Task DeezerAlbumSearch_HandlesHttpFailureAndPropagatesCancellation()
    {
        var failingFactory = new StubHttpClientFactory(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Deezer error")));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, failingFactory);

        var albums = await provider.SearchAlbumMetadataAsync("Any", "https://api.test", limit: 10);
        Assert.Empty(albums);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SearchAlbumMetadataAsync("Cancelled", "https://api.test", limit: 10, cts.Token));
    }

    [Fact]
    public async Task DeezerAlbumSearch_FallsBackToYouTubePlaylistsWhenDeezerReturnsNoAlbums()
    {
        const string emptyDeezerJson = """{ "data": [] }""";
        const string youtubeSearchJson = """
            {
              "contents": {
                "twoColumnSearchResultsRenderer": {
                  "primaryContents": {
                    "sectionListRenderer": {
                      "contents": [
                        {
                          "itemSectionRenderer": {
                            "contents": [
                              {
                                "lockupViewModel": {
                                  "entityId": "test",
                                  "contentType": "LOCKUP_CONTENT_TYPE_PLAYLIST",
                                  "contentId": "OLAK5uy_0123456789abcdefghijklmnopqrstuvwxyz",
                                  "metadata": {
                                    "lockupMetadataViewModel": {
                                      "title": { "content": "Parachutes" },
                                      "metadata": {
                                        "contentMetadataViewModel": {
                                          "metadataRows": [
                                            {
                                              "metadataParts": [
                                                {
                                                  "text": {
                                                    "content": "Coldplay - Topic",
                                                    "commandRuns": [
                                                      {
                                                        "onTap": {
                                                          "innertubeCommand": {
                                                            "browseEndpoint": { "browseId": "UC1234567890123456789012" }
                                                          }
                                                        }
                                                      }
                                                    ]
                                                  }
                                                }
                                              ]
                                            }
                                          ]
                                        }
                                      }
                                    }
                                  },
                                  "contentImage": {
                                    "collectionThumbnailViewModel": {
                                      "primaryThumbnail": {
                                        "thumbnailViewModel": {
                                          "image": {
                                            "sources": [
                                              { "url": "https://img.test/parachutes.jpg", "width": 360, "height": 202 }
                                            ]
                                          }
                                        }
                                      }
                                    }
                                  }
                                }
                              }
                            ]
                          }
                        }
                      ]
                    }
                  }
                }
              }
            }
            """;

        var callCount = 0;
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            Interlocked.Increment(ref callCount);
            var isDeezer = request.RequestUri?.Host.Equals("api.deezer.com", StringComparison.OrdinalIgnoreCase) == true;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isDeezer ? emptyDeezerJson : youtubeSearchJson, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var albums = await provider.SearchAlbumMetadataAsync("Coldplay Parachutes", "https://api.test", limit: 6);

        var album = Assert.Single(albums);
        Assert.Equal("Parachutes", album.Title);
        Assert.Equal("Coldplay", album.Artist);
        Assert.Equal("youtube-playlist", album.SourceProvider);
        Assert.Equal("OLAK5uy_0123456789abcdefghijklmnopqrstuvwxyz", album.SourceAlbumId);
        Assert.Equal(2, callCount);

        var cached = await provider.SearchAlbumMetadataAsync("  Coldplay Parachutes  ", "https://api.test", limit: 6);
        Assert.Single(cached);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task ArtistDiscography_AcceptsAllRecordTypesOrdersByCategoryAndDeduplicatesEquivalentEditions()
    {
        const string artistSearchJson = """
            {
              "data": [
                { "id": 42, "name": "Artist" }
              ]
            }
            """;
        const string artistAlbumsJson = """
            {
              "data": [
                { "id": 1, "title": "Hit Single", "record_type": "single", "release_date": "2024-01-01", "nb_tracks": 1 },
                { "id": 2, "title": "Best Of", "record_type": "compile", "release_date": "2023-01-01", "nb_tracks": 15 },
                { "id": 3, "title": "Mini EP", "record_type": "EP", "release_date": "2022-01-01", "nb_tracks": 4 },
                { "id": 4, "title": "Studio Album", "record_type": "album", "release_date": "2020-01-01", "nb_tracks": 10 },
                { "id": 5, "title": "Studio Album (Deluxe Edition)", "record_type": "album", "release_date": "2021-01-01", "nb_tracks": 14 },
                { "id": 6, "title": "Mystery", "record_type": "other", "release_date": "2019-01-01", "nb_tracks": 6 },
                { "id": 7, "title": "No Type", "release_date": "2018-01-01", "nb_tracks": 6 }
              ]
            }
            """;

        var factory = new StubHttpClientFactory(new StubHttpMessageHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            var body = url.Contains("/search/artist", StringComparison.OrdinalIgnoreCase)
                ? artistSearchJson
                : artistAlbumsJson;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var provider = new YouTubeProvider(cache, factory);

        var albums = await provider.GetArtistAlbumsAsync("Artist", "https://api.test");

        Assert.Equal(new[] { "Studio Album", "Mini EP", "Best Of", "Hit Single", "Mystery", "No Type" },
            albums.Select(a => a.Title));
    }
}
