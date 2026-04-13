using System;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace SamplePlugin.Windows;

public class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;

    public MainWindow(Plugin plugin) : base("Gil Tracker##main")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        this.plugin = plugin;
    }

    public void Dispose() { }

    public override void Draw()
    {
        var records = plugin.Configuration.Records;

        if (ImGui.Button("Clear")) { records.Clear(); plugin.Configuration.Save(); }
        ImGui.SameLine();
        if (ImGui.Button("Export CSV")) ExportCsv();

        ImGui.Separator();

        if (ImGui.BeginTable("gil_records", 4,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Time");
            ImGui.TableSetupColumn("Delta");
            ImGui.TableSetupColumn("Total");
            ImGui.TableSetupColumn("Source");
            ImGui.TableHeadersRow();

            for (var i = records.Count - 1; i >= 0; i--)
            {
                var r = records[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(r.Time.ToString("MM-dd HH:mm:ss"));
                ImGui.TableNextColumn();
                var color = r.Delta >= 0 ? new Vector4(0.4f, 1f, 0.4f, 1f) : new Vector4(1f, 0.4f, 0.4f, 1f);
                ImGui.TextColored(color, (r.Delta >= 0 ? "+" : "") + r.Delta.ToString("N0"));
                ImGui.TableNextColumn(); ImGui.Text(r.Total.ToString("N0"));
                ImGui.TableNextColumn(); ImGui.Text(r.Note);
            }

            ImGui.EndTable();
        }
    }

    private void ExportCsv()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            $"GilTracker_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

        using var w = new StreamWriter(path);
        w.WriteLine("Time,Delta,Total,Source");
        foreach (var r in plugin.Configuration.Records)
            w.WriteLine($"{r.Time:yyyy-MM-dd HH:mm:ss},{r.Delta},{r.Total},{r.Note}");

        Plugin.Log.Information($"Gil records exported to {path}");
    }
}
