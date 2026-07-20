using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace XivLocalBridge;

internal sealed class SettingsWindow : Window
{
    private readonly Plugin plugin;
    private string listenAddress;
    private int port;
    private string? validationMessage;

    public SettingsWindow(Plugin plugin)
        : base("XIV Local Bridge 设置###XivLocalBridgeSettings", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        listenAddress = plugin.Configuration.ListenAddress;
        port = plugin.Configuration.Port;
        Size = new Vector2(520, 280);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void OnOpen()
    {
        listenAddress = plugin.Configuration.ListenAddress;
        port = plugin.Configuration.Port;
        validationMessage = null;
    }

    public override void Draw()
    {
        var configuration = plugin.Configuration;
        var server = plugin.Server;

        var enabled = configuration.Enabled;
        if (ImGui.Checkbox("启用 WebSocket 服务", ref enabled))
        {
            configuration.Enabled = enabled;
            configuration.Save();
            server.EnsureDesiredState();
        }

        ImGui.SameLine();
        ImGui.TextDisabled(server.IsRunning
            ? $"运行中 · {server.ClientCount} 个连接"
            : "未运行");

        ImGui.Separator();
        ImGui.Text("监听设置");

        ImGui.SetNextItemWidth(260);
        var submitAddress = ImGui.InputText(
            "监听地址",
            ref listenAddress,
            64,
            ImGuiInputTextFlags.EnterReturnsTrue);

        ImGui.SetNextItemWidth(140);
        ImGui.InputInt("端口", ref port);

        if (ImGui.Button("应用监听设置") || submitAddress)
        {
            ApplyEndpoint();
        }

        if (validationMessage != null)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1.0f, 0.45f, 0.35f, 1.0f), validationMessage);
        }

        ImGui.Separator();
        ImGui.Text("连接地址");

        var url = server.Url;
        ImGui.SetNextItemWidth(-90);
        ImGui.InputText("##ConnectionUrl", ref url, 512, ImGuiInputTextFlags.ReadOnly);
        ImGui.SameLine();
        if (ImGui.Button("复制 URL"))
        {
            ImGui.SetClipboardText(url);
        }

        if (ImGui.Button("重新生成 Token"))
        {
            server.RegenerateToken();
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("现有连接会立即断开，旧地址将失效。");
        }
    }

    private void ApplyEndpoint()
    {
        if (!LocalWebSocketServer.TryNormalizeListenAddress(listenAddress, out var normalized))
        {
            validationMessage = "请输入有效的 IPv4 或 IPv6 地址";
            return;
        }

        if (port is < 1024 or > 65535)
        {
            validationMessage = "端口范围为 1024-65535";
            return;
        }

        listenAddress = normalized;
        plugin.Configuration.ListenAddress = normalized;
        plugin.Configuration.Port = port;
        plugin.Configuration.Save();
        validationMessage = null;
        plugin.Server.Restart();
    }
}
