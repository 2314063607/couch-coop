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

    private const float InstancePopupWidth = 500f;
    private const float InstanceRowHeight = 42f;
    private const float CloseButtonWidth = 36f;

    private readonly Button _start = new()
    {
        Text = "准备实例",
        TooltipText = "本次总人数（含主机）：自动准备 N-1 个匿名预启动实例；调小只清理多余的未认领匿名实例"
    };
    private readonly Button _stop = new() { Text = "关闭实例", TooltipText = "查看运行中的实例，并逐个关闭游戏进程" };
    private readonly Label _error = new() { Visible = false, ClipText = true, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
    private readonly Label _status = new() { Visible = false, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, ClipText = true };
    private readonly LineEdit _name = new()
    {
        Text = "4",
        PlaceholderText = "本次总人数（含主机）",
        TooltipText = "本次总人数（含主机）",
        MaxLength = 2,
        Alignment = HorizontalAlignment.Center
    };
    private readonly PopupPanel _instancePopup = new();
    private readonly VBoxContainer _instanceList = new();
    private readonly Label _instanceHeading = new();
    private readonly ScrollContainer _instanceScroll = new();
    private readonly VBoxContainer _instanceRows = new();
    private readonly HBoxContainer _editor = new() { Visible = false };
    private readonly LineEdit _newName = new() { PlaceholderText = "输入新名字", MaxLength = 64, SizeFlagsHorizontal = SizeFlags.ExpandFill };
    private readonly Label _renameHint = new() { Visible = false };
    private ManagedInstanceDescription? _editing;
    private HeadlessClientManager? _manager;
    private int _pendingStarts;
    private string? _errorMessage;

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
        AddChild(_name);
        AddChild(_start);
        AddChild(_stop);
        AddChild(_status);
        AddChild(_error);
        CouchCoopGameUiTheme.ApplyFont(_start, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyFont(_stop, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 21);
        CouchCoopGameUiTheme.ApplyBodyFont(_status, 21);
        CouchCoopGameUiTheme.ApplyBodyFont(_error, 21);
        _error.AddThemeColorOverride("font_color", new Color(1f, 0.79f, 0.35f, 1f));
        _name.AddThemeFontOverride("font", _status.GetThemeFont("font"));
        _name.AddThemeFontSizeOverride("font_size", 21);
        _name.TextChanged += OnTotalTextChanged;

        BuildInstancePopup();
        _start.Pressed += Start;
        _stop.Pressed += OpenInstanceList;
        TreeExiting += () => { _instancePopup.Hide(); Bind(null); };
    }

    public void Bind(HeadlessClientManager? manager)
    {
        if (_manager is not null) _manager.PrewarmChanged -= Refresh;
        if (!ReferenceEquals(_manager, manager)) _instancePopup.Hide();
        _manager = manager;
        if (_manager is not null) _manager.PrewarmChanged += Refresh;
        _errorMessage = null;
        Render();
    }

    private void BuildInstancePopup()
    {
        _instancePopup.Name = "CouchCoopPrewarmInstancePopup";
        _instancePopup.Transient = true;
        _instancePopup.Exclusive = false;
        _instancePopup.Unresizable = true;
        _instancePopup.AddThemeStyleboxOverride("panel", CouchCoopGameUiTheme.CreateFallbackStyle(
            Color.FromHtml(HostLobbyQrOverlayLayout.DefaultPanelColorHtml),
            Color.FromHtml(HostLobbyQrOverlayLayout.DefaultPanelBorderColorHtml), 12, 3));
        _instanceList.AddThemeConstantOverride("separation", 8);
        _instanceList.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _instanceList.OffsetLeft = 12;
        _instanceList.OffsetTop = 12;
        _instanceList.OffsetRight = -12;
        _instanceList.OffsetBottom = -12;
        CouchCoopGameUiTheme.ApplyFont(_instanceHeading, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 23);
        _instanceHeading.AddThemeColorOverride("font_color", CouchCoopGameUiTheme.ConnectionPanelTitleGold);
        _instanceScroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
        _instanceScroll.SizeFlagsVertical = SizeFlags.ExpandFill;
        _instanceRows.AddThemeConstantOverride("separation", 4);
        _instanceRows.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _instanceScroll.AddChild(_instanceRows);
        _instanceList.AddChild(_instanceHeading);
        _instanceList.AddChild(_instanceScroll);
        _newName.AddThemeFontOverride("font", _status.GetThemeFont("font"));
        _newName.AddThemeFontSizeOverride("font_size", 21);
        _newName.TextSubmitted += _ => SaveRename();
        _editor.AddChild(_newName);
        _editor.AddChild(ActionButton("保存", SaveRename));
        _editor.AddChild(ActionButton("取消", CancelRename));
        CouchCoopGameUiTheme.ApplyBodyFont(_renameHint, 18);
        _renameHint.AddThemeColorOverride("font_color", CouchCoopGameUiTheme.ConnectionPanelTitleGold);
        _instanceList.AddChild(_editor);
        _instanceList.AddChild(_renameHint);
        _instancePopup.PopupHide += ResetEditor;
        _instancePopup.AddChild(_instanceList);
        AddChild(_instancePopup);
    }

    private void Refresh() => Callable.From(Render).CallDeferred();

    private void OnTotalTextChanged(string newText)
    {
        var digits = new string(newText.Where(char.IsAsciiDigit).Take(2).ToArray());
        if (digits == newText) return;
        var caret = _name.CaretColumn;
        _name.Text = digits;
        _name.CaretColumn = Math.Min(caret, digits.Length);
    }

    private void Render()
    {
        var instances = _manager?.DescribeLiveInstances() ?? [];
        _start.Disabled = _manager is null || _pendingStarts > 0;
        _name.Editable = _manager is not null;
        _stop.Disabled = _manager is null || instances.Count == 0;
        _status.Visible = _manager is not null && _errorMessage is null;
        if (_manager is null)
        {
            _status.Text = string.Empty;
            _status.TooltipText = string.Empty;
        }
        else
        {
            var anonymous = _manager.AnonymousPrewarmedCount;
            _status.Text = _pendingStarts > 0
                ? $"正在准备 · 匿名预启动 {anonymous} · 共 {instances.Count}"
                : $"匿名预启动 {anonymous} · 运行中 {instances.Count}";
            _status.TooltipText = _status.Text;
        }
        _error.Visible = _manager is not null && _errorMessage is not null;
        _error.Text = _errorMessage ?? string.Empty;
        _error.TooltipText = _error.Text;
        if (_instancePopup.Visible)
        {
            if (instances.Count == 0) _instancePopup.Hide();
            else if (_editing is null) PopulateInstancePopup(instances);
        }
    }

    private void OpenInstanceList()
    {
        var instances = _manager?.DescribeLiveInstances() ?? [];
        if (instances.Count == 0) return;
        PopulateInstancePopup(instances);
    }

    private void PopulateInstancePopup(IReadOnlyList<ManagedInstanceDescription> instances)
    {
        foreach (var child in _instanceRows.GetChildren())
        {
            _instanceRows.RemoveChild(child);
            child.QueueFree();
        }
        _instanceHeading.Text = $"运行中的实例（{instances.Count}）";
        foreach (var instance in instances)
            _instanceRows.AddChild(BuildInstanceRow(instance));

        var listHeight = Math.Clamp(instances.Count * InstanceRowHeight + Math.Max(0, instances.Count - 1) * 4f, 42f, 294f);
        _instanceScroll.CustomMinimumSize = new Vector2(InstancePopupWidth - 24f, listHeight);
        _instancePopup.PopupCentered(new Vector2I((int)InstancePopupWidth, (int)(listHeight + 70f)));
    }

    private HBoxContainer BuildInstanceRow(ManagedInstanceDescription instance)
    {
        var name = string.IsNullOrWhiteSpace(instance.Name) ? "未命名" : instance.Name;
        var row = new HBoxContainer
        {
            Name = $"CouchCoopPrewarmInstance_{instance.NetId}",
            CustomMinimumSize = new Vector2(0, InstanceRowHeight)
        };
        row.AddThemeConstantOverride("separation", 8);
        var label = new Label
        {
            Text = InstanceLabel(instance),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            TooltipText = InstanceLabel(instance)
        };
        CouchCoopGameUiTheme.ApplyBodyFont(label, 20);
        label.AddThemeColorOverride("font_color", CouchCoopGameUiTheme.ConnectionExplanationCream);
        var close = new Button
        {
            Name = $"CouchCoopPrewarmClose_{instance.NetId}",
            Text = "×",
            TooltipText = $"关闭实例「{name}」",
            CustomMinimumSize = new Vector2(CloseButtonWidth, 34),
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        CouchCoopGameUiTheme.ApplyFont(close, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 24);
        close.Pressed += () => StopInstance(instance.NetId);
        row.AddChild(label);
        row.AddChild(ActionButton("改名", () => BeginRename(instance)));
        row.AddChild(close);
        return row;
    }

    private static Button ActionButton(string text, Action action)
    {
        var button = new Button { Text = text, SizeFlagsVertical = SizeFlags.ShrinkCenter };
        CouchCoopGameUiTheme.ApplyFont(button, CouchCoopGameUiTheme.KreonBoldGlyphSpaceOne, 20);
        button.Pressed += action;
        return button;
    }

    private void BeginRename(ManagedInstanceDescription instance)
    {
        _editing = instance;
        _instanceHeading.Text = $"重命名实例 {instance.Slot}";
        _instanceScroll.Visible = false;
        _editor.Visible = _renameHint.Visible = true;
        _renameHint.Text = "请输入新名称，回车或点击保存（最多 64 字）";
        _newName.Text = instance.Name ?? string.Empty;
        _instancePopup.PopupCentered(new Vector2I((int)InstancePopupWidth, 160));
        _newName.GrabFocus();
        _newName.SelectAll();
    }

    private void SaveRename()
    {
        if (_manager is null || _editing is not { } instance) return;
        if (!_manager.TryRenameInstance(instance, _newName.Text, out var error))
        {
            _renameHint.Text = error;
            _newName.GrabFocus();
            return;
        }
        CancelRename();
    }

    private void ResetEditor()
    {
        _editing = null;
        _editor.Visible = _renameHint.Visible = false;
        _instanceScroll.Visible = true;
    }

    private void CancelRename()
    {
        ResetEditor();
        Render();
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

    private void StopInstance(ulong netId)
    {
        if (_manager is null) return;
        var stopped = _manager.StopInstance(netId);
        _errorMessage = stopped ? null : "该实例已停止或无法关闭";
        Render();
    }

    private async void Start()
    {
        if (_manager is null) return;
        var manager = _manager;
        var maxTotal = manager.MaxPrewarmTotalPlayers;
        _errorMessage = null;
        if (!int.TryParse(_name.Text, out var totalPlayers) || totalPlayers < 1 || totalPlayers > maxTotal)
        {
            _errorMessage = $"本次总人数（含主机）请输入 1–{maxTotal} 的整数";
            Render();
            return;
        }
        _pendingStarts++;
        Render();
        try
        {
            var ready = await manager.SetAnonymousPrewarmForTotalPlayersAsync(totalPlayers);
            Callable.From(() => CompleteStart(manager, ready == totalPlayers - 1, failed: false)).CallDeferred();
        }
        catch (Exception error)
        {
            CouchCoopLog.Stderr($"prewarm reconcile failed: {error}");
            Callable.From(() => CompleteStart(manager, ok: false, failed: true)).CallDeferred();
        }
    }

    private void CompleteStart(HeadlessClientManager manager, bool ok, bool failed)
    {
        _pendingStarts = Math.Max(0, _pendingStarts - 1);
        if (ReferenceEquals(_manager, manager))
        {
            if (failed) _errorMessage = "预启动失败";
            else if (ok) _errorMessage = null;
            else _errorMessage = "部分匿名实例未能启动，请检查大厅空位";
        }
        Render();
    }
}
