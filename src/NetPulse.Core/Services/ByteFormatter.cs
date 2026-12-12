using System.Globalization;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public static class ByteFormatter
{
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB", "PB"];
    private static readonly string[] BitUnits = ["bps", "Kbps", "Mbps", "Gbps", "Tbps"];

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < ByteUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:N0} {1}", bytes, ByteUnits[0])
            : string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", value, ByteUnits[unitIndex]);
    }

    public static string FormatSpeed(long bytesPerSecond, SpeedDisplayUnit unit = SpeedDisplayUnit.BytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return unit == SpeedDisplayUnit.BitsPerSecond ? "0 bps" : "0 B/s";
        }

        if (unit == SpeedDisplayUnit.BitsPerSecond)
        {
            double bits = bytesPerSecond * 8.0;
            int idx = 0;
            while (bits >= 1000 && idx < BitUnits.Length - 1)
            {
                bits /= 1000.0;
                idx++;
            }

            return idx == 0
                ? string.Format(CultureInfo.InvariantCulture, "{0:0} {1}", bits, BitUnits[0])
                : string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", bits, BitUnits[idx]);
        }

        double val = bytesPerSecond;
        int unitIndex = 0;
        while (val >= 1024 && unitIndex < ByteUnits.Length - 1)
        {
            val /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:N0} B/s", bytesPerSecond)
            : string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}/s", val, ByteUnits[unitIndex]);
    }

    public static string FormatLinkSpeed(long bitsPerSecond)
    {
        if (bitsPerSecond <= 0)
        {
            return "Unknown";
        }

        double value = bitsPerSecond;
        int idx = 0;
        while (value >= 1000 && idx < BitUnits.Length - 1)
        {
            value /= 1000.0;
            idx++;
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", value, BitUnits[idx]);
    }
}
