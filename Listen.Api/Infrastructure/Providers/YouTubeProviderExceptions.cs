namespace Listen.Api.Infrastructure.Providers;

public sealed class YouTubeTemporarilyUnavailableException(
    string message,
    Exception? innerException = null,
    TimeSpan? retryAfter = null) : Exception(message, innerException)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class YouTubeMetadataResolutionException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public sealed class YouTubeVideoUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
