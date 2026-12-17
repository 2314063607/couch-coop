using Godot;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

internal sealed partial class CouchCoopPrewarmPanel : VBoxContainer
{
    private readonly Button _start = new() { Text = "预启动实例" };
    private readonly Button _stop = new() { Text = "停止待加入实例" };
    private readonly Label _status = new();
    private HeadlessClientManager? _manager;
    private bool _starting;
    public CouchCoopPrewarmPanel()
    {
        AnchorLeft = AnchorRight = AnchorTop = AnchorBottom = .5f;
        OffsetLeft = CouchCoopSeatModLayout.Left - 960f;
        OffsetRight = OffsetLeft + CouchCoopSeatModLayout.Width;
        OffsetBottom = -CouchCoopSeatModLayout.Height / 2f - 72f;
        OffsetTop = OffsetBottom - 80f;
        var buttons = new HBoxContainer();
        buttons.AddChild(_start); buttons.AddChild(_stop);
        AddChild(buttons); AddChild(_status);
        CouchCoopGameUiTheme.ApplyFont(_start, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyFont(_stop, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyBodyFont(_status, 21);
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
        _stop.Disabled = _manager is null || _starting || _manager.PrewarmedCount == 0;
        _status.Text = _starting ? "启动中…" : $"待加入 {_manager?.PrewarmedCount ?? 0}";
    }
    private async void Start()
    {
        if (_manager is null || _starting) return;
        _starting = true; Render();
        try
        {
            var ok = await _manager.PrewarmNextSeatAsync();
            Callable.From(() => { _starting = false; Render(); if (!ok) _status.Text = "无法预启动，请检查大厅"; }).CallDeferred();
        }
        catch (Exception error)
        {
            CouchCoopLog.Stderr($"prewarm failed: {error}");
            Callable.From(() => { _starting = false; Render(); _status.Text = "预启动失败"; }).CallDeferred();
        }
    }
}
