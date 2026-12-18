using Godot;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

internal sealed partial class CouchCoopPrewarmPanel : VBoxContainer
{
    private readonly Button _start = new() { Text = "预启动实例" };
    private readonly Button _stop = new() { Text = "停止待加入实例" };
    private readonly Label _status = new();
    private readonly LineEdit _name = new() { PlaceholderText = "实例名称（可留空）", TooltipText = "填写名称后，同名玩家可直接加入此实例；留空允许任意新名字加入", MaxLength = 64 };
    private HeadlessClientManager? _manager;
    private bool _starting;
    public CouchCoopPrewarmPanel()
    {
        AnchorLeft = AnchorRight = AnchorTop = AnchorBottom = .5f;
        OffsetLeft = CouchCoopConnectionLayout.Left - 960f;
        OffsetRight = OffsetLeft + CouchCoopConnectionLayout.Width;
        OffsetBottom = -CouchCoopConnectionLayout.Height / 2f - 8f;
        OffsetTop = OffsetBottom - 144f;
        AddChild(_name);
        var actions = new HBoxContainer();
        AddChild(actions);
        actions.AddChild(_start); actions.AddChild(_stop); AddChild(_status);
        CouchCoopGameUiTheme.ApplyFont(_start, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyFont(_stop, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyBodyFont(_status, 21);
        _name.AddThemeFontOverride("font", _status.GetThemeFont("font"));
        _name.AddThemeFontSizeOverride("font_size", 21);
        _start.Pressed += Start;
        _stop.Pressed += () => _manager?.StopPrewarmedSeats();
        TreeExiting += () => Bind(null);
    }
    public void Bind(HeadlessClientManager? manager)
    {
        if (_manager is not null) _manager.PrewarmChanged -= Refresh;
        _manager = manager;
        if (_manager is not null) _manager.PrewarmChanged += Refresh;
        Render();
    }
    private void Refresh() => Callable.From(Render).CallDeferred();
    private void Render()
    {
        _start.Disabled = _manager is null || _starting;
        _name.Editable = !_starting;
        _stop.Disabled = _manager is null || _starting || _manager.PrewarmedCount == 0;
        _status.Text = _starting ? "启动中…" : $"待加入 {_manager?.PrewarmedCount ?? 0}";
    }
    private async void Start()
    {
        if (_manager is null || _starting) return;
        _starting = true; Render();
        try
        {
            var ok = await _manager.PrewarmNextSeatAsync(name: _name.Text);
            Callable.From(() => { _starting = false; Render(); if (!ok) _status.Text = "检查名称/大厅/空位"; }).CallDeferred();
        }
        catch (Exception error)
        {
            CouchCoopLog.Stderr($"prewarm failed: {error}");
            Callable.From(() => { _starting = false; Render(); _status.Text = "预启动失败"; }).CallDeferred();
        }
    }
}
