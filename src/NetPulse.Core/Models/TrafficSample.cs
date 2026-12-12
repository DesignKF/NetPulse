namespace NetPulse.Core.Models;

public sealed record TrafficSample(
    DateTime TimestampUtc,
    long DownloadBytesPerSec,
    long UploadBytesPerSec)
{
    public long TotalBytesPerSec => DownloadBytesPerSec + UploadBytesPerSec;
}
