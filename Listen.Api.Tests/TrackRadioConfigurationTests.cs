using Listen.Api.Infrastructure.ListenBrainz;
using Microsoft.Extensions.Configuration;

namespace Listen.Api.Tests;

public sealed class TrackRadioConfigurationTests
{
    [Fact]
    public void CheckedInSettingsEnableListenBrainzTrackRadio()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
            && !File.Exists(Path.Combine(directory.FullName, "Listen.Api", "appsettings.json")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var settingsPath = Path.Combine(directory!.FullName, "Listen.Api", "appsettings.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(settingsPath).Build();
        var options = configuration.GetSection(ListenBrainzOptions.SectionName).Get<ListenBrainzOptions>();

        Assert.NotNull(options);
        Assert.True(options!.TrackRadioEnabled);
        Assert.True(options.MaxSimilarArtists >= 15);
        Assert.True(options.MaxTrackRadioCandidatesToResolve >= 30);
    }
}
