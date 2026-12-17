using Listen.Api.Infrastructure.Providers;

namespace Listen.Api.Tests;

public sealed class YouTubeAlbumTrackMatchingTests
{
    private static YouTubeCatalogTrack Track(string title, string artist = "The Example", int duration = 240, string id = "youtube-id") =>
        new("youtube", id, title, artist, "Original album", duration, "artwork", "stream");

    private static YouTubeSearchCandidate Candidate(YouTubeCatalogTrack track) =>
        new(track, "channel", track.Artist, string.Empty, 0);

    [Fact]
    public void AcceptsMatchingTitleArtistAndDuration()
    {
        var candidate = Candidate(Track("Northern Lights", duration: 242));
        Assert.Same(candidate.Track, YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 240));
    }

    [Fact]
    public void RejectsDifferentTitleFromSameArtist()
    {
        var candidate = Candidate(Track("Completely Different Song"));
        Assert.Null(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 240));
    }

    [Fact]
    public void NormalizesPunctuationAndDiacritics()
    {
        var candidate = Candidate(Track("Café—Noir!"));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Cafe Noir", 240));
    }

    [Fact]
    public void AcceptsFeaturedArtistAndCompoundArtistCredit()
    {
        var candidate = Candidate(Track("Northern Lights (feat. Guest Singer)", "The Example & Guest Singer"));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example feat. Guest Singer", "Northern Lights", 240));
    }

    [Theory]
    [InlineData("Northern Lights - Live", "Northern Lights")]
    [InlineData("Northern Lights (Remastered 2011)", "Northern Lights")]
    public void RejectsDifferentRecordingVariant(string sourceTitle, string requestedTitle)
    {
        var candidate = Candidate(Track(sourceTitle));
        Assert.Null(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", requestedTitle, 240));
    }

    [Fact]
    public void AcceptsMatchingLiveAndRemasteredRecordings()
    {
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack(
            [Candidate(Track("Northern Lights (Live)", duration: 360))], "The Example", "Northern Lights - Live", 360));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack(
            [Candidate(Track("Northern Lights (Remastered 2011)"))], "The Example", "Northern Lights (Remastered)", 240));
    }

    [Fact]
    public void AcceptsLegitimateRecordingLongerThanTenMinutes()
    {
        var candidate = Candidate(Track("Northern Lights", duration: 725));
        Assert.NotNull(YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 720));
    }

    [Fact]
    public void RejectsUnreliableCandidatesAndDoesNotRewriteSourceMetadata()
    {
        var wrongTitle = Candidate(Track("Different Song", duration: 240));
        var wrongDuration = Candidate(Track("Northern Lights", duration: 500, id: "other-id"));
        Assert.Null(YouTubeProvider.SelectMatchingAlbumTrack([wrongTitle, wrongDuration], "The Example", "Northern Lights", 240));

        var source = Track("Northern Lights (Live)", "The Example", 360);
        var match = YouTubeProvider.SelectMatchingAlbumTrack([Candidate(source)], "The Example", "Northern Lights (Live)", 360);
        Assert.Same(source, match);
        Assert.Equal("Northern Lights (Live)", match!.Title);
        Assert.Equal(360, match.DurationSeconds);
    }

    [Theory]
    [InlineData("Northern Lights")]
    [InlineData("Nothing in common")]
    public void BothAlbumResolutionPathsUseSameStrictMatcher(string candidateTitle)
    {
        var candidate = Candidate(Track(candidateTitle));
        var match = YouTubeProvider.SelectMatchingAlbumTrack([candidate], "The Example", "Northern Lights", 240);
        Assert.Equal(candidateTitle == "Northern Lights", match is not null);
    }
}
