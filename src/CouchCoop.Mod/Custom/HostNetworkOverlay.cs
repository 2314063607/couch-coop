using CouchCoop.Mod.HostUi;
using Godot;

namespace CouchCoop.Mod.Custom;

// A persistent local-only host overlay. The refresh samples diagnostics, never game state.
internal sealed partial class HostNetworkOverlay : CanvasLayer
{
    private static HostNetworkOverlay? _instance;
    private readonly PanelContainer _panel = new() { Position = new Vector2(24, 90), CustomMinimumSize = new Vector2(300, 0) };
    private readonly VBoxContainer _body = new();
    private readonly ScrollContainer _scroll = new() { HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
    private readonly Label _players = new() { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
    private readonly Button _heading = new() { Text = "延迟 / 丢包 ▾", Alignment = HorizontalAlignment.Left,
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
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
        _heading.CustomMinimumSize = new Vector2(180, 32);
        title.AddChild(_heading); title.AddChild(_toggle);
        _toggle.Pressed += () => { _expanded = !_expanded; _body.Visible = _expanded; _toggle.Text = _expanded ? "收起" : "展开"; _panel.ResetSize(); };
        _heading.GuiInput += Drag;
        layout.AddChild(_body);
        _body.AddChild(_scroll); _scroll.AddChild(_players);
        CouchCoopGameUiTheme.ApplyBodyFont(_players, 18);
        _players.MouseFilter = Control.MouseFilterEnum.Ignore;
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
        var lines = HostNetworkMonitor.FormatPlayerLines(snapshot.Rows);
        _players.Text = string.Join("\n", lines);
        _scroll.Visible = lines.Count > 0;
        _scroll.CustomMinimumSize = new Vector2(0, Math.Min(lines.Count * 26, 260));
        _panel.ResetSize();
    }
}
