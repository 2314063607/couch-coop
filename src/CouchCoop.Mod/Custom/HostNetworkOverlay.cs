using System.Text;
using CouchCoop.Mod.HostUi;
using Godot;

namespace CouchCoop.Mod.Custom;

// A persistent local-only host overlay. The refresh samples diagnostics, never game state.
internal sealed partial class HostNetworkOverlay : CanvasLayer
{
    private static HostNetworkOverlay? _instance;
    private readonly PanelContainer _panel = new() { Position = new Vector2(24, 90) };
    private readonly VBoxContainer _body = new();
    private readonly Label _summary = new();
    private readonly Label _players = new() { AutowrapMode = TextServer.AutowrapMode.WordSmart,
        CustomMinimumSize = new Vector2(620, 0), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
    private readonly Button _heading = new() { Text = "浏览器网络 ▾  （按住拖动）", Alignment = HorizontalAlignment.Left };
    private readonly Button _toggle = new() { Text = "收起" };
    private bool _dragging;
    private bool _expanded = true;
    private bool _built;
    private Vector2 _dragStart, _panelStart;

    internal static void Install()
    {
        if (_instance is not null && GodotObject.IsInstanceValid(_instance)) return;
        if (Engine.GetMainLoop() is not SceneTree { Root: { } root }) return;
        _instance = new HostNetworkOverlay { Name = "CouchCoopHostNetwork", Layer = 110,
            ProcessMode = ProcessModeEnum.Always };
        root.AddChild(_instance);
        // Mod-created controls also initialize explicitly, as the host's other panels do.
        _instance.Build();
    }

    public override void _Ready() => Build();

    private void Build()
    {
        if (_built) return;
        _built = true;
        AddChild(_panel);
        _panel.AddThemeStyleboxOverride("panel", CouchCoopGameUiTheme.CreateFallbackStyle(
            Color.FromHtml("17202ee8"), Color.FromHtml("748496"), 8, 1));
        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "top", "right", "bottom" })
            margin.AddThemeConstantOverride("margin_" + side, 10);
        _panel.AddChild(margin);
        var layout = new VBoxContainer(); margin.AddChild(layout);
        var title = new HBoxContainer(); layout.AddChild(title);
        _heading.CustomMinimumSize = new Vector2(380, 32);
        title.AddChild(_heading); title.AddChild(_toggle);
        _toggle.Pressed += () => { _expanded = !_expanded; _body.Visible = _expanded; _toggle.Text = _expanded ? "收起" : "展开"; _panel.ResetSize(); };
        _heading.GuiInput += Drag;
        layout.AddChild(_body);
        _body.AddChild(_summary);
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(620, 150),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _body.AddChild(scroll); scroll.AddChild(_players);
        var note = new Label { Text = "↓ 发往浏览器  ↑ 浏览器上传 · 每5秒更新\n探测超时率≠TCP丢包率；最近60次，10秒超时\n应用流量估算（WS解压后），不含TCP/TLS及重传；本次主机运行累计" };
        _body.AddChild(note);
        foreach (var label in new[] { _summary, _players, note })
        {
            CouchCoopGameUiTheme.ApplyBodyFont(label, label == note ? 15 : 18);
            label.MouseFilter = Control.MouseFilterEnum.Ignore;
        }
        foreach (var button in new[] { _heading, _toggle })
            CouchCoopGameUiTheme.ApplyFont(button, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 18);
        // A local diagnostic clock only: ages stale reports and zeroes rates while browsers sleep.
        var timer = new Godot.Timer { WaitTime = 1, Autostart = true };
        AddChild(timer); timer.Timeout += Refresh;
        Refresh();
    }

    private void Drag(InputEvent input)
    {
        if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left } button)
        {
            _dragging = button.Pressed;
            _dragStart = _panel.GetGlobalMousePosition(); _panelStart = _panel.Position;
        }
        if (input is InputEventMouseMotion motion && _dragging)
        {
            if ((motion.ButtonMask & MouseButtonMask.Left) == 0) { _dragging = false; return; }
            var wanted = _panelStart + _panel.GetGlobalMousePosition() - _dragStart;
            var viewport = _panel.GetViewportRect().Size;
            _panel.Position = new Vector2(Math.Clamp(wanted.X, 0, Math.Max(0, viewport.X - _panel.Size.X)),
                Math.Clamp(wanted.Y, 0, Math.Max(0, viewport.Y - 40)));
        }
    }

    private void Refresh()
    {
        if (!_expanded) return;
        var snapshot = HostNetworkMonitor.Shared.Read();
        _summary.Text = $"合计  ↓ {Rate(snapshot.Rows.Sum(row => row.ReceiveRate))}  ↑ {Rate(snapshot.Rows.Sum(row => row.SendRate))}"
            + $"\n累计  ↓ {Bytes(snapshot.Received)}  ↑ {Bytes(snapshot.Sent)}  总计 {Bytes(snapshot.Received + snapshot.Sent)}";
        var text = new StringBuilder();
        foreach (var row in snapshot.Rows)
        {
            var state = !row.Connected ? "已断开" : row.AgeMs >= 15000 ? "暂停/无新报告" : "在线";
            var rtt = row.Rtt is { } ms ? $"{ms:F0} ms" : "--";
            var missed = row.Samples > 0 ? $"{100d * row.Missed / row.Samples:F1}% ({row.Missed}/{row.Samples})" : "--";
            text.AppendLine($"{row.Name} · {state} · 延迟 {rtt} · 探测超时 {missed}");
            text.AppendLine($"  ↓ {Rate(row.ReceiveRate)}  ↑ {Rate(row.SendRate)}  累计 {Bytes(row.Received + row.Sent)}");
        }
        _players.Text = text.Length == 0 ? "等待浏览器玩家加入并上报…" : text.ToString().TrimEnd();
    }

    private static string Rate(double value) => $"{value / 1024:F1} KiB/s";
    private static string Bytes(long value) => value >= 1024L * 1024 * 1024
        ? $"{value / (1024d * 1024 * 1024):F2} GiB" : $"{value / (1024d * 1024):F2} MiB";
}
