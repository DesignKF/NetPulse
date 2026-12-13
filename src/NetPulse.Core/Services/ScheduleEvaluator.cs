using System.Globalization;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public static class ScheduleEvaluator
{
    public static bool IsActiveAt(ScheduleDays days, int startMinutes, int endMinutes, DateTime localNow)
    {
        if (days == ScheduleDays.None)
        {
            return false;
        }

        int start = Math.Clamp(startMinutes, 0, 1439);
        int end = Math.Clamp(endMinutes, 0, 1439);
        int nowMin = localNow.Hour * 60 + localNow.Minute;

        if (start <= end)
        {
            return DayMatches(days, localNow.DayOfWeek) && nowMin >= start && nowMin <= end;
        }

        // Overnight wrap (e.g., 22:00 - 07:00)
        return (DayMatches(days, localNow.DayOfWeek) && nowMin >= start) ||
               (DayMatches(days, localNow.AddDays(-1).DayOfWeek) && nowMin <= end);
    }

    public static bool DayMatches(ScheduleDays days, DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => (days & ScheduleDays.Sunday) != 0,
        DayOfWeek.Monday => (days & ScheduleDays.Monday) != 0,
        DayOfWeek.Tuesday => (days & ScheduleDays.Tuesday) != 0,
        DayOfWeek.Wednesday => (days & ScheduleDays.Wednesday) != 0,
        DayOfWeek.Thursday => (days & ScheduleDays.Thursday) != 0,
        DayOfWeek.Friday => (days & ScheduleDays.Friday) != 0,
        DayOfWeek.Saturday => (days & ScheduleDays.Saturday) != 0,
        _ => false
    };

    public static bool TryParseTimeMinutes(string? text, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (TimeSpan.TryParseExact(text.Trim(), new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out var ts))
        {
            int total = (int)ts.TotalMinutes;
            if (total is >= 0 and <= 1439)
            {
                minutes = total;
                return true;
            }
        }

        return false;
    }

    public static string FormatMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, 0, 1439);
        return $"{clamped / 60:00}:{clamped % 60:00}";
    }

    public static string FormatDays(ScheduleDays days)
    {
        if (days == ScheduleDays.EveryDay) return "Every Day";
        if (days == ScheduleDays.Weekdays) return "Weekdays";
        if (days == ScheduleDays.Weekends) return "Weekends";
        if (days == ScheduleDays.None) return "None";

        var names = new List<string>();
        if ((days & ScheduleDays.Monday) != 0) names.Add("Mon");
        if ((days & ScheduleDays.Tuesday) != 0) names.Add("Tue");
        if ((days & ScheduleDays.Wednesday) != 0) names.Add("Wed");
        if ((days & ScheduleDays.Thursday) != 0) names.Add("Thu");
        if ((days & ScheduleDays.Friday) != 0) names.Add("Fri");
        if ((days & ScheduleDays.Saturday) != 0) names.Add("Sat");
        if ((days & ScheduleDays.Sunday) != 0) names.Add("Sun");
        return string.Join(", ", names);
    }

    public static string FormatSummary(bool scheduleEnabled, ScheduleDays days, int startMinutes, int endMinutes)
    {
        if (!scheduleEnabled)
        {
            return "Always Active";
        }

        return $"{FormatDays(days)} • {FormatMinutes(startMinutes)}–{FormatMinutes(endMinutes)}";
    }
}
