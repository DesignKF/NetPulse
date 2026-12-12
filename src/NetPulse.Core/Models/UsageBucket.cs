namespace NetPulse.Core.Models;

public sealed record UsageBucket(
    DateTime BucketUtc,
    string Label,
    long BytesReceived,
    long BytesSent)
{
    public long TotalBytes => BytesReceived + BytesSent;
}
