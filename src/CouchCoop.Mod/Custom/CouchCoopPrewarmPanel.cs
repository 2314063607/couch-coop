using Godot;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.HostUi;

internal sealed partial class CouchCoopPrewarmPanel : HBoxContainer
{
    internal const float Height = 52f;
    internal const float NameWidth = 108f;
    internal const float StartWidth = 108f;
    internal const float StopWidth = 144f;
    internal const float Gap = 6f;
    private readonly Button _start = new() { Text = "预启动实例" };
    private readonly MenuButton _stop = new() { Text = "关闭实例", TooltipText = "从运行中的实例里选择一个单独关闭" };
    private readonly Label _error = new() { Visible = false, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
    private readonly Label _status = new() { Visible = false, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, ClipText = true };
    private readonly LineEdit _name = new() { PlaceholderText = "实例名称", TooltipText = "填写名称后，同名玩家可直接加入此实例；留空允许任意新名字加入", MaxLength = 64 };
    private HeadlessClientManager? _manager;
    private bool _starting;
    public CouchCoopPrewarmPanel()
    {
        AnchorLeft = AnchorRight = AnchorTop = AnchorBottom = .5f;
        OffsetLeft = CouchCoopConnectionLayout.Left - 960f;
        OffsetRight = OffsetLeft + CouchCoopConnectionLayout.Width;
        OffsetBottom = -CouchCoopConnectionLayout.Height / 2f - Gap;
        OffsetTop = OffsetBottom - Height;
        _name.Name = "CouchCoopPrewarmName";
        _start.Name = "CouchCoopPrewarmStart";
        _stop.Name = "CouchCoopPrewarmStop";
        _status.Name = "CouchCoopPrewarmStatus";
        _error.Name = "CouchCoopPrewarmError";
        AddThemeConstantOverride("separation", (int)Gap);
        _name.CustomMinimumSize = new Vector2(NameWidth, 0);
        _start.CustomMinimumSize = new Vector2(StartWidth, 0);
        _stop.CustomMinimumSize = new Vector2(StopWidth, 0);
        _name.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
        _start.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
        _stop.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
        AddChild(_name); AddChild(_start); AddChild(_stop); AddChild(_status); AddChild(_error);
        CouchCoopGameUiTheme.ApplyFont(_start, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyFont(_stop, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyBodyFont(_status, 21);
        CouchCoopGameUiTheme.ApplyBodyFont(_error, 21);
        _error.AddThemeColorOverride("font_color", new Color(1f, 0.79f, 0.35f, 1f));
        _name.AddThemeFontOverride("font", _status.GetThemeFont("font"));
        _name.AddThemeFontSizeOverride("font_size", 21);
        _start.Pressed += Start;
        _stop.AboutToPopup += BuildStopMenu;
        _stop.GetPopup().IdPressed += StopInstance;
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
        _stop.Disabled = _manager is null || _starting || _manager.CountLiveSeatProcesses() == 0;
        _status.Visible = _manager is not null;
        _status.Text = _starting ? "启动中…" : $"运行中实例 {_manager?.CountLiveSeatProcesses() ?? 0}";
        _status.TooltipText = _status.Text;
        _error.Visible = false;
    }

    private void BuildStopMenu()
    {
        var popup = _stop.GetPopup();
        popup.Clear();
        var instances = _manager?.DescribeLiveInstances() ?? [];
        if (instances.Count == 0)
        {
            popup.AddItem("没有运行中的实例", -1);
            popup.SetItemDisabled(0, true);
            return;
        }
        foreach (var instance in instances)
            popup.AddItem(InstanceLabel(instance), checked((int)instance.NetId));
    }

    private static string InstanceLabel(ManagedInstanceDescription instance)
    {
        var name = string.IsNullOrWhiteSpace(instance.Name) ? "未命名" : instance.Name;
        var state = instance.Prewarmed ? "预启动"
            : instance.Persistent ? "跨局保留"
            : instance.Detached ? "待机"
            : "运行中";
        return $"{name} · 实例 {instance.Slot} · {state}";
    }

    private void StopInstance(long id)
    {
        if (_manager is null || _starting || id <= 0 || id > int.MaxValue) return;
        var stopped = _manager.StopInstance((ulong)id);
        Render();
        if (!stopped) ShowStatus("该实例已停止或无法关闭");
    }
    private async void Start()
    {
        if (_manager is null || _starting) return;
        _starting = true; Render();
        try
        {
            var ok = await _manager.PrewarmNextSeatAsync(name: _name.Text);
            Callable.From(() => { _starting = false; Render(); if (!ok) ShowStatus("无法预启动，请检查名称、大厅和空位"); }).CallDeferred();
        }
        catch (Exception error)
        {
            CouchCoopLog.Stderr($"prewarm failed: {error}");
            Callable.From(() => { _starting = false; Render(); ShowStatus("预启动失败"); }).CallDeferred();
        }
    }

    private void ShowStatus(string message)
    {
        _status.Visible = false;
        _error.Visible = true;
        _error.Text = message;
        _error.TooltipText = message;
    }
}
