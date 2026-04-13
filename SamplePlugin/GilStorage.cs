using System;
using System.Collections.Generic;
using System.IO;

namespace SamplePlugin;

public class GilRecord
{
    public DateTime Time { get; set; }
    public int Delta { get; set; }
    public int Total { get; set; }
    public string Note { get; set; } = string.Empty;
}

public static class GilStorage
{
    private static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GilTracker");

    private static string CsvPath(DateTime date) =>
        Path.Combine(BaseDir, date.ToString("yyyy-MM"), $"{date:yyyy-MM-dd}.csv");

    public static void Append(GilRecord record)
    {
        var path = CsvPath(record.Time);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var isNew = !File.Exists(path);
        using var w = new StreamWriter(path, append: true);
        if (isNew) w.WriteLine("Time,Delta,Total,Source");
        w.WriteLine($"{record.Time:yyyy-MM-dd HH:mm:ss},{record.Delta},{record.Total},{record.Note}");
    }

    public static List<GilRecord> ReadMonth(int year, int month)
    {
        var dir = Path.Combine(BaseDir, $"{year:D4}-{month:D2}");
        var records = new List<GilRecord>();
        if (!Directory.Exists(dir)) return records;

        foreach (var file in Directory.GetFiles(dir, "*.csv"))
        {
            foreach (var line in File.ReadLines(file))
            {
                if (line.StartsWith("Time")) continue;
                var parts = line.Split(',', 5);
                if (parts.Length < 4) continue;
                if (!DateTime.TryParse(parts[0], out var time)) continue;
                if (!int.TryParse(parts[1], out var delta)) continue;
                if (!int.TryParse(parts[2], out var total)) continue;
                records.Add(new GilRecord { Time = time, Delta = delta, Total = total, Note = parts.Length > 4 ? parts[4] : parts[3] });
            }
        }

        records.Sort((a, b) => b.Time.CompareTo(a.Time));
        return records;
    }
}
