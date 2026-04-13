using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace SamplePlugin.Windows;

public class MainWindow : Window, IDisposable
{
    private List<GilRecord> _records = new();
    private int _viewYear = DateTime.Now.Year;
    private int _viewMonth = DateTime.Now.Month;

    public MainWindow(Plugin plugin) : base("Gil Tracker##main")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        RefreshRecords();
    }

    public void Dispose() { }

    public void RefreshRecords() => _records = GilStorage.ReadMonth(_viewYear, _viewMonth);

    public void AddRecord(GilRecord record)
    {
        // 只在查看当月时插入，否则不影响当前视图
        if (record.Time.Year == _viewYear && record.Time.Month == _viewMonth)
            _records.Insert(0, record);
    }

    public override void Draw()
    {
        // 月份导航
        if (ImGui.Button("<")) { if (--_viewMonth < 1) { _viewMonth = 12; _viewYear--; } RefreshRecords(); }
        ImGui.SameLine();
        ImGui.Text($"{_viewYear:D4}-{_viewMonth:D2}");
        ImGui.SameLine();
        if (ImGui.Button(">")) { if (++_viewMonth > 12) { _viewMonth = 1; _viewYear++; } RefreshRecords(); }
        ImGui.SameLine();
        if (ImGui.Button("Refresh")) RefreshRecords();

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

            foreach (var r in _records)
            {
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
}
