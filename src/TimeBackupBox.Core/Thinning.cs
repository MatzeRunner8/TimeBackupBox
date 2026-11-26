using System.Globalization;

namespace TimeBackupBox.Core;

/// <summary>Ausdünnung wie bei Time Machine: alle Backups der letzten 24 Stunden (höchstens eines je Stunde),
/// eines je Tag für den letzten Monat, eines je Woche für alles Ältere. Das neueste bleibt immer.</summary>
public static class Thinning
{
    public static List<DateTime> ToDelete(IEnumerable<DateTime> backups, DateTime now)
    {
        var sorted = backups.OrderByDescending(d => d).ToList();
        var keep = new HashSet<DateTime>();
        var buckets = new HashSet<string>();
        if (sorted.Count > 0) keep.Add(sorted[0]);
        foreach (var d in sorted)
        {
            var age = now - d;
            string bucket;
            if (age < TimeSpan.FromHours(24)) bucket = "h" + d.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
            else if (age < TimeSpan.FromDays(31)) bucket = "d" + d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            else bucket = "w" + ISOWeek.GetYear(d) + "-" + ISOWeek.GetWeekOfYear(d);
            // Je Stufe bleibt das neueste Backup des Zeitraums (Liste ist absteigend sortiert).
            if (buckets.Add(bucket)) keep.Add(d);
        }
        return sorted.Where(d => !keep.Contains(d)).OrderBy(d => d).ToList();
    }
}
