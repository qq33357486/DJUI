#if CLIENT

using GameCore.Files;
using System.Text.Json;
using GameUI.Control;
using GameUI.Control.Extensions;
using GameUI.Device;
using GameUI.Enum;

namespace DjuiRuntime;

/// <summary>DJUI v6 严格项目与窗口实例管理器。</summary>
public static class DjuiWindowManagerV6
{
    private const string RootDir = "user_files/djui";
    private const string ProjectFile = RootDir + "/project.json";
    private const string PagesDir = RootDir + "/pages";
    private static readonly Dictionary<string, DjuiPageV6> Pages = new();
    private static readonly Dictionary<string, DjuiTreeInstanceV6> Instances = new();
    private static readonly Dictionary<string, List<string>> PageInstances = new();
    private static readonly Dictionary<string, string> SingletonInstances = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> ClosingTransitions = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Panel> ClosingInputGuards = new(StringComparer.Ordinal);
    private static DjuiProjectV6? _project;
    private static ulong _nextInstanceId;

    // === 窗口保留池（0.8.0：关闭与销毁分离）===
    // CloseWindow 只摘栈隐藏（IsOpen 立即 false）；单例实例入 FIFO 池待复用（复用重排到最新＝隐式 LRU），
    // 白名单页钉住永不淘汰；淘汰与强关统一经 DisposeDelayMs 缓冲再销毁——按压回弹动画在活树上自然播完，
    // 规避引擎 TouchBehavior 对已销毁控件每帧报 "Control is not valid" 的僵尸动画（S00016 实证）。
    private const int DefaultPoolCapacity = 5;
    private const int DisposeDelayMs = 250;
    private static readonly LinkedList<RetainedEntry> Pool = new();      // FIFO：头＝最老（淘汰位），尾＝最新
    private static readonly List<RetainedEntry> Disposing = new();       // 销毁缓冲队列（250ms 倒计时）
    private static readonly HashSet<string> PinnedPages = new(StringComparer.Ordinal);
    private static readonly HashSet<string> SingletonOpened = new(StringComparer.Ordinal); // OpenWindow 单例路径开的实例（唯一可入池复用的来源；OpenInstance 多实例不入池）
    private static int _poolCapacity = DefaultPoolCapacity;

    // === 生命周期事件（0.8.0）===
    // OnCreate＝建树后（池淘汰重建会再次触发）；OnOpen＝每次显示（新建 / 池复用，OpenWindow 返回前同步触发）；
    // OnClose＝摘栈进池前（寻址注册表尚未注销，回调内控件仍可寻址）；OnDestroy＝真正 Dispose 前。
    // 关闭转场中途重开（CancelClosing）不触发任何事件——窗口从未真正关闭。
    private static readonly Dictionary<string, List<Action>> CreateHandlers = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<Action>> OpenHandlers = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<Action>> CloseHandlers = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<Action>> DestroyHandlers = new(StringComparer.Ordinal);

    // 生命周期计数（验收排障：建树 / 复用 / 销毁）
    private static int _buildCount;
    private static int _reuseCount;
    private static int _disposeCount;

    private sealed class RetainedEntry
    {
        public required string InstanceId { get; init; }
        public required DjuiTreeInstanceV6 Instance { get; init; }
        public required string PageId { get; init; }
        public bool Pinned { get; init; }
        public double RemainingMs { get; set; }             // 仅 Disposing 队列使用
        public LinkedListNode<RetainedEntry>? Node { get; set; }
    }

    public static void Initialize()
    {
        CloseAll();
        Pages.Clear();
        PageInstances.Clear();
        SingletonInstances.Clear();
        ClosingTransitions.Clear();
        _nextInstanceId = 0;
        DjuiAudioSystem.Initialize();
        if (!GameFiles.Exists(ProjectFile)) throw new FileNotFoundException("DJUI v6: 缺少项目配置", ProjectFile);
        _project = DeserializeStrict<DjuiProjectV6>(ProjectFile);
        RequireVersion(_project.ProtocolVersion, _project.SchemaVersion, ProjectFile);
        if (_project.Canvas.ReferenceWidth <= 0 || _project.Canvas.ReferenceHeight <= 0) throw new InvalidDataException("DJUI v6: 项目参考尺寸必须大于 0");
        var mode = _project.Canvas.Mode switch
        {
            "Contain" => ScaleMode.Contain,
            "MatchWidth" => ScaleMode.MatchWidth,
            "MatchHeight" => ScaleMode.MatchHeight,
            _ => throw new InvalidDataException($"DJUI v6: 不支持 Canvas 模式 {_project.Canvas.Mode}"),
        };
        DeviceInfo.PrimaryViewport.SetDesignResolution(_project.Canvas.ReferenceWidth, _project.Canvas.ReferenceHeight, mode);
        // GameFiles 没有 Directory.Exists：直接枚举，目录不存在时抛 DirectoryNotFoundException
        List<string> pageFiles;
        try
        {
            // 枚举不保证顺序；排序让页面 ID 重复等报错稳定
            pageFiles = GameFiles.EnumerateFiles(PagesDir)
                .Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            throw new DirectoryNotFoundException($"DJUI v6: 页面目录不存在: {PagesDir}");
        }
        foreach (var file in pageFiles)
        {
            var page = DeserializeStrict<DjuiPageV6>(file);
            RequireVersion(page.ProtocolVersion, page.SchemaVersion, file);
            if (string.IsNullOrWhiteSpace(page.PageId)) throw new InvalidDataException($"DJUI v6: 页面 ID 为空: {file}");
            if (!Pages.TryAdd(page.PageId, page)) throw new InvalidDataException($"DJUI v6: 页面 ID 重复: {file}");
        }
        // 保留池配置（project.json 可选字段；页面加载后校验名单）
        PinnedPages.Clear();
        foreach (var pageId in _project.RetainedPages ?? [])
        {
            if (!Pages.ContainsKey(pageId))
            {
                Game.Logger.LogWarning("DJUI v6: retainedPages 含未知页面 {Page}，已忽略", pageId);
                continue;
            }
            PinnedPages.Add(pageId);
        }
        _poolCapacity = Math.Max(0, _project.PoolCapacity ?? DefaultPoolCapacity);
        Game.Logger.LogInformation("DJUI v6: 已严格加载 {Count} 个页面（窗口池容量 {Capacity}，钉住 {Pinned} 页，JSON: SourceGen）", Pages.Count, _poolCapacity, PinnedPages.Count);
    }

    /// <summary>查询页面是否已加载登记（避免业务侧用 try/catch OpenWindow 探测页面是否存在）。</summary>
    public static bool HasPage(string pageId) => !string.IsNullOrEmpty(pageId) && Pages.ContainsKey(pageId);

    /// <summary>兼容业务页面语义：同一 pageId 只打开一个单例窗口。已开＝置顶聚焦（重挂视觉树末尾，命中序＝树序，ZIndex 不参与命中）。</summary>
    public static Panel OpenWindow(string pageId)
    {
        if (SingletonInstances.TryGetValue(pageId, out var existing) && Instances.TryGetValue(existing, out var open))
        {
            CancelClosing(existing);
            open.Host.RemoveFromVisualTreeAndParent();   // 开窗＝聚焦置顶：防被后开的基础页盖住
            open.Host.AddToVisualTree();
            return open.Root;
        }
        if (TryReusePooled(pageId, out var reused)) return reused;
        var id = OpenInstanceCore(pageId, singleton: true);
        return Instances[id].Root;
    }

    /// <summary>把已开窗口移到窗口栈最前（重挂视觉树末尾）。先开的弹窗被后开的基础页盖住时用它恢复可点性。</summary>
    public static void BringToFront(string pageId)
    {
        if (!SingletonInstances.TryGetValue(pageId, out var id) || !Instances.TryGetValue(id, out var instance)) return;
        instance.Host.RemoveFromVisualTreeAndParent();
        instance.Host.AddToVisualTree();
    }

    /// <summary>
    /// 把已开窗口压到窗口栈最底：其余已开窗口逐个重挂到视觉树末尾（命中序＝树序，重挂后其余窗口都在目标之上）。
    /// 场景类基础页专用——无论何时（重）开都不遮业务弹窗。
    /// </summary>
    public static void SendToBack(string pageId)
    {
        if (!SingletonInstances.TryGetValue(pageId, out var targetId)) return;
        foreach (var pair in Instances)
        {
            if (pair.Key == targetId) continue;
            pair.Value.Host.RemoveFromVisualTreeAndParent();
            pair.Value.Host.AddToVisualTree();
        }
    }

    /// <summary>保留池复用：按 pageId 找单例实例条目，取出挂树、回注册表、重解算、播 open 转场。</summary>
    private static bool TryReusePooled(string pageId, out Panel? root)
    {
        RetainedEntry? hit = null;
        for (var node = Pool.Last; node != null; node = node.Previous)
        {
            if (!string.Equals(node.Value.PageId, pageId, StringComparison.Ordinal)) continue;
            hit = node.Value;
            break;
        }
        if (hit == null)
        {
            root = null;
            return false;
        }
        Pool.Remove(hit.Node!);
        var instance = hit.Instance;
        var id = hit.InstanceId;
        Instances.Add(id, instance);
        if (!PageInstances.TryGetValue(pageId, out var list)) PageInstances[pageId] = list = new List<string>();
        list.Add(id);
        SingletonInstances[pageId] = id;
        SingletonOpened.Add(id);
        instance.Host.AddToVisualTree();          // 引擎官方注释：对象池复用场景即摘/挂可视树
        // 隐藏期间可能转屏——重解算布局。reapplyAuthored：按建树首放口径完整重放 authored 再重放绑定，重开的窗口回到
        // authored 出发点（运行动态内容由紧随的 OnOpen 重建）；session.Relayout 默认的「保留运行态」口径只用于窗口打开期间的重排
        instance.Session.Relayout(reapplyAuthored: true);
        _reuseCount++;
        Game.Logger.LogInformation("DJUI v6: 复用窗口 {Page}#{Id}（{Kind}）", pageId, id, hit.Pinned ? "钉住" : "窗口池");
        DjuiTransitionPlayer.PlayWindow(instance, Pages.TryGetValue(pageId, out var page) ? page.Window?.Transition?.Open : null);
        RaiseEvent(OpenHandlers, pageId, "OnOpen");
        root = instance.Root;
        return true;
    }

    /// <summary>显式创建同一页面的独立窗口实例（多实例不复用、不入池，关闭走销毁缓冲）。</summary>
    public static string OpenInstance(string pageId) => OpenInstanceCore(pageId, singleton: false);

    /// <summary>单例路径必须在 OnCreate/OnOpen 触发前完成登记，回调里才能 IsOpen / GetSingletonControl（与池复用路径一致）。</summary>
    private static string OpenInstanceCore(string pageId, bool singleton)
    {
        var project = _project ?? throw new InvalidOperationException("DJUI v6: 请先 Initialize");
        if (!Pages.TryGetValue(pageId, out var page)) throw new KeyNotFoundException($"DJUI v6: 页面不存在: {pageId}");
        if (!string.Equals(page.Kind, "window", StringComparison.Ordinal)) throw new InvalidOperationException($"DJUI v6: {pageId} 不是 Window 页面");
        var id = "w" + (++_nextInstanceId).ToString();
        var host = new Panel { Name = $"DJUI.v6.{pageId}.{id}" };
        host.FullScreen();
        host.AddToVisualTree();
        try
        {
            var expandedPage = DjuiTemplateExpanderV6.Expand(page, Pages);
            var instance = DjuiTreeBuilderV6.Build(id, project, expandedPage, host);
            Instances.Add(id, instance);
            if (!PageInstances.TryGetValue(pageId, out var list)) PageInstances[pageId] = list = new List<string>();
            list.Add(id);
            if (singleton)
            {
                SingletonInstances[pageId] = id;
                SingletonOpened.Add(id);
            }
            DjuiTransitionPlayer.PlayWindow(instance, page.Window?.Transition?.Open);
            _buildCount++;
            Game.Logger.LogInformation("DJUI v6: 建树 {Page}#{Id}", pageId, id);
            RaiseEvent(CreateHandlers, pageId, "OnCreate");
            RaiseEvent(OpenHandlers, pageId, "OnOpen");
            return id;
        }
        catch
        {
            if (singleton && SingletonInstances.TryGetValue(pageId, out var registered) && registered == id) SingletonInstances.Remove(pageId);
            SingletonOpened.Remove(id);
            host.RemoveFromVisualTreeAndParent();
            host.Dispose();
            throw;
        }
    }

    public static T? GetControl<T>(string windowInstanceId, string nodeInstanceId) where T : Control
    {
        return Instances.TryGetValue(windowInstanceId, out var instance) ? instance.Session.GetControl<T>(nodeInstanceId) : null;
    }

    public static Control? GetControl(string pageId, string nodeInstanceId)
        => GetSingletonControl<Control>(pageId, nodeInstanceId);

    public static T? GetControlByPage<T>(string pageId, string nodeInstanceId) where T : Control
        => GetSingletonControl<T>(pageId, nodeInstanceId);

    public static T? GetSingletonControl<T>(string pageId, string nodeInstanceId) where T : Control
    {
        return SingletonInstances.TryGetValue(pageId, out var id) ? GetControl<T>(id, nodeInstanceId) : null;
    }

    /// <summary>
    /// 运行时替换节点图片（单例页口径，业务最常用）。只换图不动排版：
    /// imageFit / sourceSize / focalX/focalY / slicedEdges / desaturated 等沿用该节点原 appearance 值。
    /// image 传 null 或空串＝撤销图片（回到无图形态；带子件的节点注意：撤销后再设回会触发 visual 末位重建、
    /// 图片盖住子件，Z 序与建树期相反，详见随 Runtime 分发的 AGENTS.md「运行时换图」限制）。
    /// 对 Button＝更换 normal 底图（hover/pressed/disabled 三态配置不动，未配置的态由状态机自动跟随新底图）。
    /// 返回 false＝页面未开 / 节点不存在 / 节点是 Progress（不支持），均已记日志，不抛异常。
    /// </summary>
    public static bool SetImage(string pageId, string nodeInstanceId, string? image)
    {
        if (!SingletonInstances.TryGetValue(pageId, out var id) || !Instances.TryGetValue(id, out var instance))
        {
            Game.Logger.LogWarning("DJUI v6: SetImage 页面未打开: {Page}（节点 {Node}）", pageId, nodeInstanceId);
            return false;
        }
        return SetImageCore(instance.Session, nodeInstanceId, image);
    }

    /// <summary>同 SetImage，但按窗口实例 id 寻址（OpenInstance 多实例页，如飘字）。</summary>
    public static bool SetImageByInstance(string windowInstanceId, string nodeInstanceId, string? image)
    {
        if (!Instances.TryGetValue(windowInstanceId, out var instance))
        {
            Game.Logger.LogWarning("DJUI v6: SetImageByInstance 窗口实例不存在: {Instance}（节点 {Node}）", windowInstanceId, nodeInstanceId);
            return false;
        }
        return SetImageCore(instance.Session, nodeInstanceId, image);
    }

    /// <summary>
    /// 直控口径：按 Control 引用换图（克隆体 / 模板实例 / authored 节点通吃，内部自动判别）。
    /// 手里只有 Control 引用的业务（如物品格子填充）用这个；authored 节点同样会写会话数据模型，
    /// 克隆体（id 带 #cN）则只刷新自身 visual／按钮状态机（克隆体不参与 relayout，本就无回退问题）。
    /// </summary>
    public static bool SetImage(Control control, string? image)
    {
        var session = DjuiLayoutSessionV6.FindOwner(control);
        if (session == null)
        {
            Game.Logger.LogWarning("DJUI v6: SetImage(Control) 控件不属于任何 DJUI 窗口: {Name}", control.Name);
            return false;
        }
        var nodeId = session.FindNodeId(control);
        if (nodeId == null)
        {
            Game.Logger.LogWarning("DJUI v6: SetImage(Control) 控件未登记节点 ID: {Name}", control.Name);
            return false;
        }
        return SetImageCore(session, nodeId, image);
    }

    /// <summary>
    /// SetImage 三重载与 image 绑定共用的唯一核心：先写布局会话数据模型（防 relayout 回退的根本），
    /// 再用与 relayout 重放完全相同的代码（ApplyImageRefresh）刷新 visual 子层。宽容失败，不抛异常。
    /// </summary>
    internal static bool SetImageCore(DjuiLayoutSessionV6 session, string nodeInstanceId, string? image)
    {
        var control = session.GetControl<Control>(nodeInstanceId);
        if (control == null)
        {
            Game.Logger.LogWarning("DJUI v6: SetImage 节点不存在: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
            return false;
        }
        if (control is Progress)
        {
            Game.Logger.LogWarning("DJUI v6: SetImage 不支持 Progress（进度条图片走专属视觉层）: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
            return false;
        }
        DjuiNodeV6? node;
        if (session.UpdateAuthoredImage(nodeInstanceId, image))
        {
            // authored 分支：Apply 参数取 CurrentPage 树的同 id 节点（与 relayout 重放同源同模型）
            node = FindNode(session.CurrentPage.Root, nodeInstanceId);
            if (node == null)
            {
                Game.Logger.LogWarning("DJUI v6: SetImage 当前解析视图缺节点: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
                return false;
            }
        }
        else
        {
            // 克隆分支（id 带 #cN，不在 authored 树）：克隆节点对象是独立 JSON 拷贝、无重放消费方，
            // 直接写入克隆私有模型即可（appearance 是可空块，??= 不可省——部分克隆源节点无 appearance）
            node = DjuiTreeBuilderV6.FindCloneNode(control);
            if (node == null)
            {
                Game.Logger.LogWarning("DJUI v6: SetImage 克隆节点记录缺失: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
                return false;
            }
            node.Appearance ??= new DjuiAppearanceV6();
            node.Appearance.Image = string.IsNullOrWhiteSpace(image) ? null : image;
        }
        var owner = session.Owner;
        if (owner == null) return true;   // 建树期绑定首放：模型已写，Build 收尾的 Relayout 会按新模型铺图
        DjuiTreeBuilderV6.ApplyImageRefresh(control, node, owner.ImageVisuals, owner.ButtonStates);
        return true;
    }

    /// <summary>
    /// 运行时图片染色（单例页口径，业务最常用）。乘算 tint：图片像素 × 颜色，白色素材＝直接变成该颜色，
    /// 透明区域保持透明（不产生色块）。与 SetImage 同构：写布局会话模型防 relayout 回退，进度条同样支持
    /// （放射状落宿主、线性落进度条 image 子层，与建树期一致）。Button 染的是 normal 底图所在 visual 层，
    /// hover/pressed/disabled 未配置的态自动跟随。tint 传 null 或空串＝撤销染色。
    /// 颜色格式：#RRGGBB / #RRGGBBAA / rgba() 串。返回 false＝页面未开 / 节点不存在 / 颜色非法，均已记日志。
    /// </summary>
    public static bool SetTint(string pageId, string nodeInstanceId, string? tint)
    {
        if (!SingletonInstances.TryGetValue(pageId, out var id) || !Instances.TryGetValue(id, out var instance))
        {
            Game.Logger.LogWarning("DJUI v6: SetTint 页面未打开: {Page}（节点 {Node}）", pageId, nodeInstanceId);
            return false;
        }
        return SetTintCore(instance.Session, nodeInstanceId, tint);
    }

    /// <summary>同 SetTint，但按窗口实例 id 寻址（OpenInstance 多实例页）。</summary>
    public static bool SetTintByInstance(string windowInstanceId, string nodeInstanceId, string? tint)
    {
        if (!Instances.TryGetValue(windowInstanceId, out var instance))
        {
            Game.Logger.LogWarning("DJUI v6: SetTintByInstance 窗口实例不存在: {Instance}（节点 {Node}）", windowInstanceId, nodeInstanceId);
            return false;
        }
        return SetTintCore(instance.Session, nodeInstanceId, tint);
    }

    /// <summary>
    /// 直控口径：按 Control 引用染色（克隆体 / 模板实例 / authored 节点通吃），与 SetImage(Control) 同构。
    /// </summary>
    public static bool SetTint(Control control, string? tint)
    {
        var session = DjuiLayoutSessionV6.FindOwner(control);
        if (session == null)
        {
            Game.Logger.LogWarning("DJUI v6: SetTint(Control) 控件不属于任何 DJUI 窗口: {Name}", control.Name);
            return false;
        }
        var nodeId = session.FindNodeId(control);
        if (nodeId == null)
        {
            Game.Logger.LogWarning("DJUI v6: SetTint(Control) 控件未登记节点 ID: {Name}", control.Name);
            return false;
        }
        return SetTintCore(session, nodeId, tint);
    }

    /// <summary>
    /// SetTint 三重载共用核心：先校验颜色（非法直接失败，模型不动），再写会话数据模型
    /// （防 relayout 回退），最后走与 relayout 重放相同的刷新路径。
    /// </summary>
    internal static bool SetTintCore(DjuiLayoutSessionV6 session, string nodeInstanceId, string? tint)
    {
        var normalized = string.IsNullOrWhiteSpace(tint) ? null : tint.Trim();
        if (normalized != null && !DjuiTreeBuilderV6.TryParseColor(normalized, out _))
        {
            Game.Logger.LogWarning("DJUI v6: SetTint 颜色无法解析: {Tint}（节点 {Node}，支持 #RRGGBB / #RRGGBBAA / rgba()）", tint, nodeInstanceId);
            return false;
        }
        var control = session.GetControl<Control>(nodeInstanceId);
        if (control == null)
        {
            Game.Logger.LogWarning("DJUI v6: SetTint 节点不存在: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
            return false;
        }
        DjuiNodeV6? node;
        if (session.UpdateAuthoredTint(nodeInstanceId, normalized))
        {
            node = FindNode(session.CurrentPage.Root, nodeInstanceId);
            if (node == null)
            {
                Game.Logger.LogWarning("DJUI v6: SetTint 当前解析视图缺节点: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
                return false;
            }
        }
        else
        {
            node = DjuiTreeBuilderV6.FindCloneNode(control);
            if (node == null)
            {
                Game.Logger.LogWarning("DJUI v6: SetTint 克隆节点记录缺失: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, nodeInstanceId);
                return false;
            }
            node.Appearance ??= new DjuiAppearanceV6();
            node.Appearance.ImageTint = normalized;
        }
        var owner = session.Owner;
        if (owner == null) return true;
        DjuiTreeBuilderV6.ApplyImageRefresh(control, node, owner.ImageVisuals, owner.ButtonStates);
        // 进度条染色不走 imageVisuals（ApplyImageRefresh 对 Progress 静默跳过），
        // 复用建树期的 Progress 分支才能覆盖放射状（宿主原生图）与线性（进度条专属子层）两条路径
        if (control is Progress progressTarget)
        {
            if (progressTarget.ProgressionMode is ProgressionMode.Clockwise or ProgressionMode.CounterClockwise)
            {
                DjuiTreeBuilderV6.ApplyNativeProgressImage(progressTarget, node.Appearance);
            }
            else
            {
                owner.ProgressVisuals.Apply(node.Id, progressTarget, node.Appearance);
            }
        }
        return true;
    }

    public static bool IsOpen(string pageId)
        => SingletonInstances.TryGetValue(pageId, out var id) && Instances.ContainsKey(id);

    public static Panel? GetOpenWindow(string pageId)
        => SingletonInstances.TryGetValue(pageId, out var id) && Instances.TryGetValue(id, out var instance) ? instance.Root : null;

    public static string? GetSingletonInstanceId(string pageId)
        => IsOpen(pageId) ? SingletonInstances[pageId] : null;

    public static IReadOnlyList<string> GetInstances(string pageId)
    {
        return PageInstances.TryGetValue(pageId, out var ids) ? ids.AsReadOnly() : Array.Empty<string>();
    }

    private static ulong _nextCloneSeq;

    /// <summary>
    /// 按当前设定 Width/Height 立即同步 DJUI 图片/进度条视觉矩形，默认包括已挂接的子控件。
    /// 不重解算布局、不写页面模型、不恢复显隐或按钮状态；支持 authored 与克隆控件。
    /// 直接修改显式尺寸后无需调用也会在下次图片同步 Think 自动更新；需要同步完成时调用本方法。
    /// 返回 false 表示控件无效或不属于存活的 DJUI 树。Auto/百分比实际布局尺寸不在此契约内。
    /// </summary>
    public static bool RefreshVisuals(Control control, bool recursive = true)
    {
        if (control == null || !control.IsValid) return false;
        var session = DjuiLayoutSessionV6.FindOwner(control);
        var owner = session?.Owner;
        if (session?.FindNodeId(control) == null) return false;
        if (owner == null) return false;
        RefreshVisualSubtree(control, owner, recursive);
        return true;
    }

    private static void RefreshVisualSubtree(Control control, DjuiTreeInstanceV6 owner, bool recursive)
    {
        if (!control.IsValid) return;
        owner.ImageVisuals.RefreshGeometry(control);
        if (control is Progress progress) owner.ProgressVisuals.RefreshGeometry(progress);
        if (!recursive) return;
        foreach (var child in control.Children ?? [])
            RefreshVisualSubtree(child, owner, recursive: true);
    }

    /// <summary>
    /// 复制窗口内一个节点子树，返回一份新构建的控件实例（不挂树、不绑 action/音效/数据绑定——如同 new）。
    /// 克隆体沿用源子树当前解算矩形，初始与源完全重叠；父级/位置/显隐由调用方管理。
    /// 克隆体登记进布局会话但 authored 树不变——relayout（转屏/缩放）不作用于克隆体，需要跟随重排时销毁重建。
    /// 子控件寻址：控件 Name 取自页面 JSON 的 name 字段，用引擎 FindChild(name)/FindChildren(name)。
    /// </summary>
    public static Control CloneControl(string windowInstanceId, string nodeInstanceId)
    {
        var project = _project ?? throw new InvalidOperationException("DJUI v6: 请先 Initialize");
        var instance = Instances.TryGetValue(windowInstanceId, out var tree)
            ? tree
            : throw new KeyNotFoundException($"DJUI v6: 窗口实例不存在: {windowInstanceId}");
        var source = FindNode(instance.Session.CurrentPage.Root, nodeInstanceId)
            ?? throw new KeyNotFoundException($"DJUI v6: 节点不存在: {nodeInstanceId}");
        var sceneScales = new Dictionary<string, float>();
        var solved = DjuiLayoutSolverV6.SolveV6(instance.Session.CurrentPage, instance.Session.CurrentPlan, sceneScales);
        var suffix = "#c" + (++_nextCloneSeq).ToString();
        return DjuiTreeBuilderV6.BuildClone(source, instance.Session, project.DefaultFont, instance.ImageVisuals, instance.ProgressVisuals, instance.BorderVisuals, instance.ButtonStates, suffix, solved, sceneScales);
    }

    /// <summary>
    /// 手动重排：重排窗口内 containerNodeId 子树中所有开启排列模式（layout.flowOrientation 为
    /// Vertical/Horizontal/Grid）的容器，自底向上（深层容器先排——父容器读取子项引擎实际尺寸时，
    /// 已拿到子容器刚写好的新尺寸）。排列语义与编辑器端排列完全一致（DjuiLayoutArranger，双端对拍基准）。
    /// 子项尺寸数据源＝引擎控件当前实际尺寸（克隆体可能被业务改过、不在 JSON 里）；authored 子项的
    /// 弹性比例取 JSON stretchRatio，克隆体无 JSON 记录按 0。子项集合＝容器控件引擎 Children 遍历序
    /// （含克隆体；DJUI 内部 visual 辅助层与 JSON 里 visible=false 的 authored 子项不参与排列）。
    /// 排序优先级：order 参数 &gt; JSON layout.childOrder（'ByName'＝按控件 Name 码点升序稳定排序，
    /// 无名归一空串排最前）&gt; 引擎 Children 遍历序；排序只决定排列位置的计算顺序，不改控件树结构/ZIndex。
    /// 排列结果经 DjuiLayoutSessionV6.ApplyRect 写入（Absolute 定位，容器局部坐标）。
    /// 注意：本 API 不写会话数据模型——authored 节点位置会被后续转屏/缩放触发的 session.Relayout
    /// （JSON solved 基准）覆盖回 JSON 排布；克隆体不在 authored 树，不受影响。业务改过尺寸的 Auto
    /// 控件（如克隆体）读 ActualSize，帧末才生效，建树同帧调用可能取到旧值。
    /// 返回 false＝子树内没有开启排列模式的容器（已记日志）；未 Initialize 抛 InvalidOperationException、
    /// 实例/节点不存在抛 KeyNotFoundException（编程错误，CloneControl 同款口径）。
    /// </summary>
    public static bool Relayout(string windowInstanceId, string containerNodeId, IComparer<Control>? order = null)
    {
        if (_project == null) throw new InvalidOperationException("DJUI v6: 请先 Initialize");
        var instance = Instances.TryGetValue(windowInstanceId, out var tree)
            ? tree
            : throw new KeyNotFoundException($"DJUI v6: 窗口实例不存在: {windowInstanceId}");
        var container = FindNode(instance.Session.CurrentPage.Root, containerNodeId)
            ?? throw new KeyNotFoundException($"DJUI v6: 节点不存在: {containerNodeId}");
        return RelayoutCore(instance, container, order, null);
    }

    /// <summary>
    /// 同 Relayout，但子项顺序显式给定：orderedNodeIds 内的子项按其相对顺序排前，未列出的（含克隆体）
    /// 按引擎 Children 遍历序附后（稳定排序，并列保持原序）；orderedNodeIds 里的 id 只在其所属容器内
    /// 生效（子树多层容器时各取所需）。显式顺序优先于 JSON layout.childOrder。
    /// </summary>
    public static bool RelayoutByOrder(string windowInstanceId, string containerNodeId, IReadOnlyList<string> orderedNodeIds)
    {
        if (orderedNodeIds == null) throw new ArgumentNullException(nameof(orderedNodeIds));
        if (_project == null) throw new InvalidOperationException("DJUI v6: 请先 Initialize");
        var instance = Instances.TryGetValue(windowInstanceId, out var tree)
            ? tree
            : throw new KeyNotFoundException($"DJUI v6: 窗口实例不存在: {windowInstanceId}");
        var container = FindNode(instance.Session.CurrentPage.Root, containerNodeId)
            ?? throw new KeyNotFoundException($"DJUI v6: 节点不存在: {containerNodeId}");
        return RelayoutCore(instance, container, null, orderedNodeIds);
    }

    /// <summary>Relayout / RelayoutByOrder 共用核心：收集子树内全部排列容器，按深度降序自底向上逐个重排。</summary>
    private static bool RelayoutCore(DjuiTreeInstanceV6 instance, DjuiNodeV6 container, IComparer<Control>? order, IReadOnlyList<string>? orderedNodeIds)
    {
        var containers = new List<(DjuiNodeV6 Node, int Depth)>();
        CollectArrangeContainers(container, 0, containers);
        if (containers.Count == 0)
        {
            Game.Logger.LogWarning("DJUI v6: Relayout 子树内没有开启排列模式的容器: 实例 {Instance} 节点 {Node}",
                instance.Session.WindowInstanceId, container.Id);
            return false;
        }
        // 自底向上＝深度降序（OrderByDescending 稳定排序；禁 List.Sort/Array.Sort——比较相等必须保持原序）
        foreach (var (node, _) in containers.OrderByDescending(c => c.Depth))
            RelayoutOneContainer(instance, node, order, orderedNodeIds);
        return true;
    }

    /// <summary>递归收集子树内开启排列模式的容器节点（含自身）。</summary>
    private static void CollectArrangeContainers(DjuiNodeV6 node, int depth, List<(DjuiNodeV6 Node, int Depth)> sink)
    {
        // 排列开启判定：非 null 且非 None（0.30.0 起值域收敛为 None|Grid；
        // Vertical/Horizontal 为未经新编辑器迁移的旧 JSON 兜底，同样按排列处理）
        var flow = node.Layout?.FlowOrientation;
        if (!string.IsNullOrEmpty(flow) && flow != "None") sink.Add((node, depth));
        foreach (var child in node.Children) CollectArrangeContainers(child, depth + 1, sink);
    }

    private sealed class RelayoutChild
    {
        public required Control Control { get; init; }
        public required string Id { get; init; }
        /// <summary>authored 直接子项的 JSON 节点；克隆体/外部挂入控件不在 authored 树，为 null（仅用于可见性过滤）。</summary>
        public DjuiNodeV6? Json { get; init; }
    }

    /// <summary>重排单个容器：读 JSON 排列参数与子项引擎实际尺寸，调 DjuiLayoutArranger 排列并 ApplyRect 写回。</summary>
    private static void RelayoutOneContainer(DjuiTreeInstanceV6 instance, DjuiNodeV6 node, IComparer<Control>? order, IReadOnlyList<string>? orderedNodeIds)
    {
        var session = instance.Session;
        var containerControl = session.GetControl<Control>(node.Id);
        if (containerControl == null)
        {
            Game.Logger.LogWarning("DJUI v6: Relayout 容器控件未登记: 实例 {Instance} 节点 {Node}", session.WindowInstanceId, node.Id);
            return;
        }

        // authored 直接子项索引（id → JSON 节点）：弹性比例与可见性过滤的数据源
        var authored = new Dictionary<string, DjuiNodeV6>(StringComparer.Ordinal);
        foreach (var child in node.Children) authored[child.Id] = child;

        // 子项集合＝引擎 Children 遍历序（含克隆体）；剔除 DJUI 内部 visual 辅助层、未登记控件与隐藏的 authored 子项
        var entries = new List<RelayoutChild>();
        foreach (var child in containerControl.Children ?? [])
        {
            if (IsAuxiliaryVisual(child)) continue;
            var id = session.FindNodeId(child);
            if (id == null) continue;
            var json = authored.TryGetValue(id, out var childNode) ? childNode : null;
            if (json?.Basic?.Visible == false) continue;   // 隐藏子项不参与排列（与编辑器排列口径一致）
            entries.Add(new RelayoutChild { Control = child, Id = id, Json = json });
        }
        if (entries.Count == 0) return;

        // 排序优先级：order 参数 > orderedNodeIds > JSON childOrder（ByName 交给 Arranger 内部处理，勿在此排）。
        // OrderBy 稳定排序，比较相等保持 Children 遍历序。
        IEnumerable<RelayoutChild> sorted = entries;
        if (order != null)
            sorted = entries.OrderBy(e => e.Control, order);
        else if (orderedNodeIds != null)
            sorted = entries.OrderBy(e => RankInOrder(e.Id, orderedNodeIds));

        var layout = node.Layout;
        var spacing = layout?.Spacing;
        var padding = layout?.Padding;
        var p = new DjuiLayoutArranger.ArrangerParams
        {
            FlowDirection = ResolveFlowDirection(layout),
            // spacing 长度兜底（null/Length<2 → 0）：与 DjuiSpacingArrayConverter 的长度兜底构成双保险，
            // 防反序列化之外路径的畸形数组下游索引越界
            SpacingH = spacing is { Length: >= 2 } ? spacing[0] : 0f,
            SpacingV = spacing is { Length: >= 2 } ? spacing[1] : 0f,
            PadLeft = padding is { Length: 4 } ? padding[0] : 0f,
            PadTop = padding is { Length: 4 } ? padding[1] : 0f,
            PadRight = padding is { Length: 4 } ? padding[2] : 0f,
            PadBottom = padding is { Length: 4 } ? padding[3] : 0f,
            HAlign = string.IsNullOrEmpty(layout?.HorizontalContentAlignment) ? "Left" : layout!.HorizontalContentAlignment!,
            VAlign = string.IsNullOrEmpty(layout?.VerticalContentAlignment) ? "Top" : layout!.VerticalContentAlignment!,
            GridCount = layout?.GridCount is int gridCount ? gridCount : 1,
            OffsetX = layout?.ContentOffset is { Length: >= 2 } ? layout.ContentOffset[0] : 0f,
            OffsetY = layout?.ContentOffset is { Length: >= 2 } ? layout.ContentOffset[1] : 0f,
            ChildOrder = order == null && orderedNodeIds == null && layout?.ChildOrder == "ByName" ? "ByName" : "Default",
        };

        var items = new List<DjuiLayoutArranger.ArrangerItem>(entries.Count);
        foreach (var e in sorted)
        {
            items.Add(new DjuiLayoutArranger.ArrangerItem
            {
                Id = e.Id,
                Name = e.Control.Name,
                Width = ReadWidth(e.Control),
                Height = ReadHeight(e.Control),
            });
        }

        var rects = DjuiLayoutArranger.Arrange(ReadWidth(containerControl), ReadHeight(containerControl), p, items);
        var controlsById = new Dictionary<string, Control>(StringComparer.Ordinal);
        foreach (var e in entries) controlsById[e.Id] = e.Control;
        foreach (var rect in rects)
        {
            // 写位置沿用 DjuiLayoutSessionV6.ApplyRect 的写法（Absolute + UIPosition），不发明新写法
            if (controlsById.TryGetValue(rect.Id, out var childControl))
                DjuiLayoutSessionV6.ApplyRect(childControl, new DjuiRectV6(rect.X, rect.Y, rect.Width, rect.Height));
        }
    }

    /// <summary>
    /// 流向归一（含旧值兜底映射）：优先 FlowDirection 有效值；
    /// 旧 JSON 无 FlowDirection 时按旧 FlowOrientation/GridFlow 映射——
    /// Vertical → TopDown、Horizontal → LeftToRight、GridFlow Vertical → TopDown；缺省 LeftToRight。
    /// （运行时可能直读未经新编辑器迁移的旧页面，发布链迁移不覆盖此路径。）
    /// </summary>
    private static string ResolveFlowDirection(DjuiLayoutV6? layout)
    {
        var fd = layout?.FlowDirection;
        if (fd == "LeftToRight" || fd == "RightToLeft" || fd == "TopDown" || fd == "BottomUp") return fd;
        if (layout?.FlowOrientation == "Vertical") return "TopDown";
        if (layout?.GridFlow == "Vertical") return "TopDown";
        return "LeftToRight";
    }

    /// <summary>子项 id 在显式顺序表中的名次：未列出（含克隆体）恒排已列出项之后（int.MaxValue 并列保持遍历序）。</summary>
    private static int RankInOrder(string id, IReadOnlyList<string> orderedNodeIds)
    {
        for (var i = 0; i < orderedNodeIds.Count; i++)
            if (string.Equals(orderedNodeIds[i], id, StringComparison.Ordinal)) return i;
        return int.MaxValue;
    }

    /// <summary>DJUI 内部 visual 辅助层（图片/进度条/边框子层、按钮文本 Label）不参与容器排列。</summary>
    private static bool IsAuxiliaryVisual(Control control)
    {
        var name = control.Name;
        if (string.IsNullOrEmpty(name)) return false;
        return name.StartsWith(DjuiImageVisualLayerV6.ReservedNamePrefix, StringComparison.Ordinal)
            || name.StartsWith(DjuiProgressVisualLayerV6.ReservedNamePrefix, StringComparison.Ordinal)
            || name.StartsWith(DjuiBorderVisualLayerV6.ReservedNamePrefix, StringComparison.Ordinal)
            || name == DjuiButtonStateV6.ButtonLabelName;
    }

    /// <summary>
    /// 读控件当前实际宽（DIP）。非 Auto 走 Width.Value（ApplyRect 显式设值、同步可读，引擎文档：
    /// Width 只反映用户设置的值）；Auto（业务改过尺寸的克隆体）退 ActualSize（引擎文档：帧末才生效，
    /// 建树同帧调用可能取到旧值）。负值兜 0。先例：DjuiWindowTransitionV6 同款读法。
    /// </summary>
    private static float ReadWidth(Control control)
        => Math.Max(0f, control.Width.IsAuto ? control.ActualSize.Width : control.Width.Value);

    private static float ReadHeight(Control control)
        => Math.Max(0f, control.Height.IsAuto ? control.ActualSize.Height : control.Height.Value);

    private static DjuiNodeV6? FindNode(DjuiNodeV6 root, string id)
    {
        if (string.Equals(root.Id, id, StringComparison.Ordinal)) return root;
        foreach (var child in root.Children)
        {
            var hit = FindNode(child, id);
            if (hit != null) return hit;
        }
        return null;
    }

    public static void CloseWindow(string pageOrInstanceId)
    {
        var windowInstanceId = SingletonInstances.TryGetValue(pageOrInstanceId, out var singletonId) ? singletonId : pageOrInstanceId;
        if (!Instances.TryGetValue(windowInstanceId, out var instance) || ClosingTransitions.ContainsKey(windowInstanceId)) return;
        var closePreset = instance.Session.CurrentPage.Window?.Transition?.Close;
        // 无 close 转场不再同帧销毁——摘栈隐藏进保留池，销毁统一延后（僵尸动画兜底）
        ClosingTransitions[windowInstanceId] = -1; // 同帧重入也只能关闭一次
        if (instance.Session.CurrentPage.Window?.Mode == "popup")
        {
            // Host 保持全屏，阻挡层为 Root 的后置兄弟：既不淡出，也不更改业务 Disabled/Visible/action。
            var guard = new Panel { Name = "DJUI.closing-input", IsStatic = false, ZIndex = int.MaxValue, Parent = instance.Host };
            guard.FillParent();
            // 原生命中需要事件接收者；仅放一个无订阅的透明 Panel 会继续命中下层。
            guard.OnPointerPressed += (_, _) => { };
            guard.OnPointerReleased += (_, _) => { };
            guard.OnPointerClicked += (_, _) => { };
            ClosingInputGuards[windowInstanceId] = guard;
        }
        var transitionId = DjuiTransitionPlayer.PlayWindow(instance, closePreset, () => DetachWindow(windowInstanceId));
        if (transitionId < 0) DetachWindow(windowInstanceId);
        else ClosingTransitions[windowInstanceId] = transitionId;
    }

    private static void CancelClosing(string windowInstanceId)
    {
        if (!ClosingTransitions.Remove(windowInstanceId, out var transitionId)) return;
        DjuiTransitionPlayer.Stop(transitionId);
        RemoveClosingInputGuard(windowInstanceId);
        if (Instances.TryGetValue(windowInstanceId, out var instance)) instance.Session.Relayout();
    }

    /// <summary>
    /// 摘栈隐藏（可逆）：OnClose 事件 → 注销寻址注册表（IsOpen 立即 false，语义与旧版一致）→
    /// 停转场 → Host 摘出可视树（不可见＋退出事件链，引擎对象池复用官方姿势）→ 入保留池或销毁缓冲。
    /// 单例实例入 FIFO 池（白名单页钉住永不淘汰；容量满淘汰最老非钉住条目）；
    /// OpenInstance 多实例与池容量 0 的页直接进销毁缓冲。
    /// </summary>
    private static void DetachWindow(string windowInstanceId)
    {
        if (!Instances.TryGetValue(windowInstanceId, out var instance)) return;
        ClosingTransitions[windowInstanceId] = -1; // OnClose 回调内再次关闭也不递归
        var pageId = instance.Session.CurrentPage.PageId;
        var fromSingleton = SingletonOpened.Remove(windowInstanceId);

        // OnClose 必须在注销寻址注册表之前触发——此时 IsOpen 仍为 true、GetSingletonControl 仍可用
        RaiseEvent(CloseHandlers, pageId, "OnClose");
        try { WindowClosing?.Invoke(pageId, instance); }
        catch (Exception ex) { Game.Logger.LogWarning("DJUI v6: WindowClosing 回调异常（已隔离）：{Page} {Message}", pageId, ex.Message); }

        ClosingTransitions.Remove(windowInstanceId);
        RemoveClosingInputGuard(windowInstanceId);

        Instances.Remove(windowInstanceId);
        foreach (var singleton in SingletonInstances.Where(pair => pair.Value == windowInstanceId).ToArray()) SingletonInstances.Remove(singleton.Key);
        foreach (var pair in PageInstances.ToArray())
        {
            if (!pair.Value.Remove(windowInstanceId)) continue;
            if (pair.Value.Count == 0) PageInstances.Remove(pair.Key);
            break;
        }
        DjuiTransitionPlayer.Stop(instance.Root);
        instance.Host.RemoveFromVisualTreeAndParent();

        var pinned = fromSingleton && PinnedPages.Contains(pageId);
        if (!fromSingleton || (!pinned && _poolCapacity <= 0))
        {
            // 多实例不复用；容量 0＝纯钉住模式：非钉住条目不入池
            ScheduleDispose(new RetainedEntry { InstanceId = windowInstanceId, Instance = instance, PageId = pageId, Pinned = false });
            return;
        }
        var entry = new RetainedEntry { InstanceId = windowInstanceId, Instance = instance, PageId = pageId, Pinned = pinned };
        entry.Node = Pool.AddLast(entry);
        TrimPool();
    }

    /// <summary>窗口摘栈前（所有页面通用，进程级）：供 DjuiFx 等内部模块释放挂在该窗口上的资源。此时寻址仍可用。</summary>
    internal static event Action<string, DjuiTreeInstanceV6>? WindowClosing;

    /// <summary>已开单例页的窗口实例；未开返回 null。</summary>
    internal static DjuiTreeInstanceV6? GetSingletonInstance(string pageId)
        => SingletonInstances.TryGetValue(pageId, out var id) && Instances.TryGetValue(id, out var inst) ? inst : null;

    internal static bool IsClosing(string windowInstanceId) => ClosingTransitions.ContainsKey(windowInstanceId);

    private static void RemoveClosingInputGuard(string windowInstanceId)
    {
        if (!ClosingInputGuards.Remove(windowInstanceId, out var guard)) return;
        guard.RemoveFromVisualTreeAndParent();
        guard.Dispose();
    }

    /// <summary>容量检查：非钉住条目超容量时，从池头（最老）逐个淘汰进销毁缓冲。</summary>
    private static void TrimPool()
    {
        var unpinned = 0;
        for (var node = Pool.First; node != null; node = node.Next)
            if (!node.Value.Pinned) unpinned++;
        while (unpinned > _poolCapacity)
        {
            for (var node = Pool.First; node != null; node = node.Next)
            {
                if (node.Value.Pinned) continue;
                var evicted = node.Value;
                Pool.Remove(node);
                unpinned--;
                Game.Logger.LogInformation("DJUI v6: 窗口池满，淘汰 {Page}#{Id}（{Delay}ms 后销毁）", evicted.PageId, evicted.InstanceId, DisposeDelayMs);
                ScheduleDispose(evicted);
                break;
            }
        }
    }

    /// <summary>登记销毁缓冲（DisposeDelayMs 帧驱动倒计时）——淘汰、多实例关闭、容量 0 页共用。</summary>
    private static void ScheduleDispose(RetainedEntry entry)
    {
        entry.RemainingMs = DisposeDelayMs;
        entry.Node = null;
        Disposing.Add(entry);
        EnsureRetentionThinker();
    }

    /// <summary>真正销毁（不可逆）：OnDestroy 事件 → Dispose。外层兜底异常——条目已先出队，无论成败不残留。</summary>
    private static void DisposeInstance(RetainedEntry entry)
    {
        RaiseEvent(DestroyHandlers, entry.PageId, "OnDestroy");
        _disposeCount++;
        try { entry.Instance.Dispose(); }
        catch (Exception ex) { Game.Logger.LogWarning("DJUI v6: 窗口销毁异常（已隔离）：{Page}#{Id} {Message}", entry.PageId, entry.InstanceId, ex.Message); }
    }

    /// <summary>销毁缓冲倒计时（与 DjuiTransitionPlayer 同款 IThinker 帧驱动模式，delta 单位毫秒）。</summary>
    private sealed class RetentionThinker : IThinker
    {
        public bool DoesThink { get; set; } = true;

        public void Think(int delta)
        {
            for (var i = Disposing.Count - 1; i >= 0; i--)
            {
                var entry = Disposing[i];
                entry.RemainingMs -= delta;
                if (entry.RemainingMs > 0) continue;
                Disposing.RemoveAt(i);   // 先出队再销毁——异常不丢条目
                DisposeInstance(entry);
            }
        }
    }

    private static RetentionThinker? _retentionThinker;

    private static void EnsureRetentionThinker()
    {
        if (_retentionThinker != null) return;
        _retentionThinker = new RetentionThinker();
        Game.RegisterThinker(_retentionThinker);
    }

    public static void CloseAll()
    {
        foreach (var id in Instances.Keys.ToArray())
        {
            CancelClosing(id);
            DetachWindow(id);
        }
        // 池与销毁缓冲全清（立即销毁）：跨 Initialize 的旧树绝不能复用——页面 JSON 可能在进程重启间隙更新过
        foreach (var entry in Pool.ToArray()) DisposeInstance(entry);
        Pool.Clear();
        foreach (var entry in Disposing.ToArray()) DisposeInstance(entry);
        Disposing.Clear();
        SingletonOpened.Clear();
    }

    /// <summary>注册窗口生命周期事件（多订阅，进程级）。OnCreate＝建树后；OnOpen＝每次显示（新建/池复用）；OnClose＝摘栈进池前；OnDestroy＝真正销毁前。转场中途重开不触发任何事件。</summary>
    public static void OnCreate(string pageId, Action handler) => AddHandler(CreateHandlers, pageId, handler);
    public static void OnOpen(string pageId, Action handler) => AddHandler(OpenHandlers, pageId, handler);
    public static void OnClose(string pageId, Action handler) => AddHandler(CloseHandlers, pageId, handler);
    public static void OnDestroy(string pageId, Action handler) => AddHandler(DestroyHandlers, pageId, handler);

    private static void AddHandler(Dictionary<string, List<Action>> table, string pageId, Action handler)
    {
        if (!table.TryGetValue(pageId, out var list)) table[pageId] = list = new List<Action>();
        list.Add(handler);
    }

    /// <summary>触发事件：逐回调隔离异常——生命周期通知是旁路逻辑，不允许阻断窗口状态机。</summary>
    private static void RaiseEvent(Dictionary<string, List<Action>> table, string pageId, string eventName)
    {
        if (!table.TryGetValue(pageId, out var list)) return;
        foreach (var handler in list.ToArray())
        {
            try { handler(); }
            catch (Exception ex) { Game.Logger.LogWarning("DJUI v6: {Event} 事件回调异常（已隔离）：{Page} {Message}", eventName, pageId, ex.Message); }
        }
    }

    /// <summary>窗口生命周期计数（建树 / 复用 / 销毁），供验收与排障：连开连关 N 次建树数应恒定、复用数应递增。</summary>
    public static (int Built, int Reused, int Disposed) GetLifecycleStats() => (_buildCount, _reuseCount, _disposeCount);

    private static T DeserializeStrict<T>(string file) where T : class
    {
        var json = GameFiles.ReadAllText(file);
        object? result = typeof(T) == typeof(DjuiPageV6)
            ? JsonSerializer.Deserialize(json, DjuiJsonContextV6.Default.DjuiPageV6)
            : typeof(T) == typeof(DjuiProjectV6)
                ? JsonSerializer.Deserialize(json, DjuiJsonContextV6.Default.DjuiProjectV6)
                : throw new InvalidOperationException($"DJUI v6: 未登记的 JSON 类型: {typeof(T).Name}");
        return (T)(result ?? throw new InvalidDataException($"DJUI v6: JSON 为空: {file}"));
    }

    private static void RequireVersion(int protocolVersion, int schemaVersion, string file)
    {
        if (protocolVersion != DjuiProtocolV6.ProtocolVersion || schemaVersion != DjuiProtocolV6.SchemaVersion)
            throw new InvalidDataException($"DJUI v6: 版本不匹配 {file}; 需要 protocolVersion=6, schemaVersion=1");
    }
}

#endif
