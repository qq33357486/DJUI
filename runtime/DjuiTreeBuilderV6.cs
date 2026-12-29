// DJUI Runtime - focused protocol v6 persistent authored-tree builder
#if CLIENT

using System.Globalization;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using GameUI.Control;
using GameUI.Control.Primitive;
using GameUI.Control.Behavior;
using GameUI.Control.Extensions;
using GameUI.Extensions;
using GameUI.Enum;
using GameUI.Struct;

namespace DjuiRuntime;

/// <summary>
/// Owns one v6 authored control tree and its persistent layout session.
/// The host is a mounting boundary, not an authored node and is never registered in the session.
/// </summary>
public sealed class DjuiTreeInstanceV6 : IDisposable
{
    private bool _disposed;

    public Panel Host { get; }
    public Panel Root { get; }
    public DjuiLayoutSessionV6 Session { get; }
    public bool OwnsHost { get; }
    private readonly DjuiImageVisualLayerV6 _imageVisuals;
    private readonly DjuiProgressVisualLayerV6 _progressVisuals;
    private readonly DjuiBorderVisualLayerV6 _borderVisuals;
    private readonly DjuiButtonStateRegistryV6 _buttonStates;
    private readonly List<IDisposable> _bindingRegistrations;

    internal DjuiTreeInstanceV6(Panel host, Panel root, DjuiLayoutSessionV6 session, bool ownsHost, DjuiImageVisualLayerV6 imageVisuals, DjuiProgressVisualLayerV6 progressVisuals, DjuiBorderVisualLayerV6 borderVisuals, DjuiButtonStateRegistryV6 buttonStates, List<IDisposable> bindingRegistrations)
    {
        Host = host;
        Root = root;
        Session = session;
        OwnsHost = ownsHost;
        _imageVisuals = imageVisuals;
        _progressVisuals = progressVisuals;
        _borderVisuals = borderVisuals;
        _buttonStates = buttonStates;
        _bindingRegistrations = bindingRegistrations;
    }

    public T? GetControl<T>(string nodeId) where T : Control => Session.GetControl<T>(nodeId);

    // CloneControl 构建管线入口（BuildClone 使用）
    internal DjuiImageVisualLayerV6 ImageVisuals => _imageVisuals;
    internal DjuiProgressVisualLayerV6 ProgressVisuals => _progressVisuals;
    internal DjuiBorderVisualLayerV6 BorderVisuals => _borderVisuals;
    internal DjuiButtonStateRegistryV6 ButtonStates => _buttonStates;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DjuiTransitionPlayer.Stop(Root);
        foreach (var registration in _bindingRegistrations) registration.Dispose();
        _bindingRegistrations.Clear();

        // R5（0.7.18）：销毁树前提前清空 behaviors——控件进入 Dispose 后 IsValid 即失效，
        // 引擎 DisposeManaged 仍会 ClearBehaviors，TouchBehavior.OnDetached 在失效态恢复按压
        // 快照写 Oplicity 会抛 "Control is not valid"（关窗转场 FinalizeClose 路径必现一次）。
        // 此处控件仍有效，OnDetached 在合法时机执行，从根上绕开竞态。
        foreach (var control in Session.Controls.Values)
        {
            if (control.IsValid) control.ClearBehaviors();
        }

        foreach (var control in Session.Controls.Values) DjuiEffectPlayer.Stop(control);
        Session.Dispose();
        _imageVisuals.Dispose();
        _progressVisuals.Dispose();
        _borderVisuals.Dispose();
        _buttonStates.Dispose();

        // R5 兜底：树销毁分步隔离——单步异常不阻断后续清理（Host 悬挂泄漏比一次可捕获异常更糟）
        try { Root.Dispose(); }
        catch (Exception ex) { Game.Logger.LogWarning("DJUI v6: Root.Dispose 异常（已隔离）：{Message}", ex.Message); }
        Host.RemoveFromVisualTreeAndParent();
        try { Host.Dispose(); }
        catch (Exception ex) { Game.Logger.LogWarning("DJUI v6: Host.Dispose 异常（已隔离）：{Message}", ex.Message); }
    }
}

/// <summary>
/// Builds exactly one persistent authored v6 tree under one Panel host.
/// Template instances must be expanded beforehand; the expanded instance remains one registered Panel.
/// </summary>
public static class DjuiTreeBuilderV6
{
    public static DjuiTreeInstanceV6 Build(string windowInstanceId, DjuiProjectV6 project, DjuiPageV6 page, Panel? host = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(page);
        if (!string.Equals(page.Kind, "window", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"DJUI v6: single-tree builder only supports expanded window pages; page '{page.PageId}' has kind '{page.Kind}'.");
        if (!string.Equals(page.Root.StarType, "Panel", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"DJUI v6: page root '{page.Root.Id}' must be a Panel.");

        var ownsHost = host == null;
        host ??= new Panel();
        if (ownsHost) host.FullScreen();
        host.ClipContent = true;

        var session = new DjuiLayoutSessionV6(windowInstanceId, project, page);
        var imageVisuals = new DjuiImageVisualLayerV6();
        var progressVisuals = new DjuiProgressVisualLayerV6();
        var borderVisuals = new DjuiBorderVisualLayerV6();
        var buttonStates = new DjuiButtonStateRegistryV6(imageVisuals);
        var bindingRegistrations = new List<IDisposable>();
        Panel? root = null;
        try
        {
            root = (Panel)BuildNode(session.CurrentPage.Root, session, project.DefaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, bindingRegistrations);
            root.Parent = host;
            session.SetNodeUpdater((node, previous, control, sceneScale) => ApplyNodeFields(control, node, previous, project.DefaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, sceneScale));
            // 每次重排末尾重放本树绑定：重排会重放 authored 字段，而 text/visible/disabled/value 绑定值不写会话模型，不重放即被洗回 JSON 默认值
            session.AfterRelayout += () => DjuiBindingSystem.Replay(bindingRegistrations);
            session.Relayout();
            var instance = new DjuiTreeInstanceV6(host, root, session, ownsHost, imageVisuals, progressVisuals, borderVisuals, buttonStates, bindingRegistrations);
            session.Owner = instance;   // SetImage 运行期经它取 ImageVisuals/ButtonStates（建树期绑定首放时为 null，SetImageCore 有专门处理）
            return instance;
        }
        catch
        {
            foreach (var registration in bindingRegistrations) registration.Dispose();
            session.Dispose();
            imageVisuals.Dispose();
            progressVisuals.Dispose();
            borderVisuals.Dispose();
            buttonStates.Dispose();
            if (ownsHost) host.Dispose();
            else root?.Dispose();
            throw;
        }
    }

    private static Control BuildNode(DjuiNodeV6 node, DjuiLayoutSessionV6 session, string? defaultFont, DjuiImageVisualLayerV6 imageVisuals, DjuiProgressVisualLayerV6 progressVisuals, DjuiBorderVisualLayerV6 borderVisuals, DjuiButtonStateRegistryV6 buttonStates, List<IDisposable> bindingRegistrations, bool bindBehaviors = true, bool recurse = true, float sceneScale = 1f)
    {
        if (string.Equals(node.StarType, "TemplateInstance", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"DJUI v6: template node '{node.Id}' was not expanded.");
        if (string.IsNullOrWhiteSpace(node.Id))
            throw new InvalidOperationException("DJUI v6: every authored node must have a non-empty ID.");

        Control control = node.StarType switch
        {
            "Panel" => new Panel(),
            "Button" => new Button(),
            "Label" => new Label(),
            "Input" => new Input(),
            "Progress" => new Progress(),
            "SpacingPanel" => new Panel(),
            "PanelScrollable" => new PanelScrollable(),
            _ => throw new NotSupportedException($"DJUI v6: node '{node.Id}' uses unsupported starType '{node.StarType}'.")
        };

        ApplyNodeFields(control, node, null, defaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, sceneScale);
        // 滚动容器恒裁切（滚动语义的一部分，不可关；与编辑器 normalize 兜底同语义，防未经编辑器的旧数据）
        if (control is PanelScrollable) control.ClipContent = true;
        ApplyInteraction(control, node.Interaction);
        ApplyEffects(control, node.Effects);
        session.Register(node.Id, control);
        if (bindBehaviors)
        {
            DjuiActionRouter.BindAction(control, node.Djui?.Action);
            DjuiAudioSystem.BindClickSound(control, node.Djui?.ClickSoundId);
            foreach (var binding in node.Djui?.Bindings ?? [])
                bindingRegistrations.Add(DjuiBindingSystem.RegisterBinding(control, binding.Key, binding.Value, node.Id, session));
        }

        if (recurse)
            foreach (var childNode in node.Children)
            {
                var child = BuildNode(childNode, session, defaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, bindingRegistrations);
                child.Parent = control;
            }
        return control;
    }

    /// <summary>
    /// CloneControl 构建核心：深拷贝源子树 → 全树 id 加防冲突后缀 → 逐节点走同一构建管线
    /// （不绑 action/音效/数据绑定——克隆体无行为，如同 new）→ 按源子树解算矩形 ApplyRect
    /// （局部矩形，克隆体初始与源完全重叠，父级/位置归调用方）。
    /// 克隆节点以新 id 登记进布局会话：不参与 relayout，但树销毁时 ClearBehaviors/特效清理覆盖克隆体（R5 同款竞态防护）。
    /// </summary>
    internal static Control BuildClone(DjuiNodeV6 source, DjuiLayoutSessionV6 session, string? defaultFont, DjuiImageVisualLayerV6 imageVisuals, DjuiProgressVisualLayerV6 progressVisuals, DjuiBorderVisualLayerV6 borderVisuals, DjuiButtonStateRegistryV6 buttonStates, string idSuffix, IReadOnlyDictionary<string, DjuiRectV6> solved, IReadOnlyDictionary<string, float>? sceneScales = null)
    {
        var node = DjuiDeepCloneV6.Node(source);
        ApplyCloneIds(node, idSuffix);
        return BuildCloneNode(node, source, session, defaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, solved, sceneScales, null);
    }

    // 克隆节点弱表：克隆 node 树本是用完即弃产物，存弱表后 SetImage(Control)
    // 可取到完整 appearance 排版参数（克隆体不参与 relayout，node 无失效问题；控件销毁后条目自清）
    private static readonly ConditionalWeakTable<Control, DjuiNodeV6> CloneNodeIndex = new();

    /// <summary>按克隆控件引用取回其节点模型（非克隆体返回 null）。</summary>
    internal static DjuiNodeV6? FindCloneNode(Control control)
        => CloneNodeIndex.TryGetValue(control, out var node) ? node : null;

    private static void ApplyCloneIds(DjuiNodeV6 node, string idSuffix)
    {
        node.Id += idSuffix;
        foreach (var child in node.Children) ApplyCloneIds(child, idSuffix);
    }

    private static Control BuildCloneNode(DjuiNodeV6 node, DjuiNodeV6 origin, DjuiLayoutSessionV6 session, string? defaultFont, DjuiImageVisualLayerV6 imageVisuals, DjuiProgressVisualLayerV6 progressVisuals, DjuiBorderVisualLayerV6 borderVisuals, DjuiButtonStateRegistryV6 buttonStates, IReadOnlyDictionary<string, DjuiRectV6> solved, IReadOnlyDictionary<string, float>? sceneScales, DjuiRectV6? parentRect)
    {
        // 克隆体不参与 relayout，场景画板字号缩放须在建树时一次到位（按克隆源 id 查累计缩放）
        var sceneScale = sceneScales != null && sceneScales.TryGetValue(origin.Id, out var scale) ? scale : 1f;
        var control = BuildNode(node, session, defaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, new List<IDisposable>(), bindBehaviors: false, recurse: false, sceneScale);
        CloneNodeIndex.AddOrUpdate(control, node);
        if (solved.TryGetValue(origin.Id, out var rect))
        {
            var local = parentRect is { } pr ? new DjuiRectV6(rect.X - pr.X, rect.Y - pr.Y, rect.Width, rect.Height) : rect;
            DjuiLayoutSessionV6.ApplyRect(control, local);
        }
        // BuildNode 初次建层时尚无解算宽高；克隆不走 authored Relayout，必须在返回前补齐绘制矩形。
        imageVisuals.RefreshGeometry(control);
        borderVisuals.RefreshGeometry(control);
        if (control is Progress progress) progressVisuals.RefreshGeometry(progress);
        DjuiRectV6? ownRect = solved.TryGetValue(origin.Id, out var own) ? own : null;
        for (var i = 0; i < node.Children.Count; i++)
        {
            var child = BuildCloneNode(node.Children[i], origin.Children[i], session, defaultFont, imageVisuals, progressVisuals, borderVisuals, buttonStates, solved, sceneScales, ownRect);
            child.Parent = control;
        }
        return control;
    }

    /// <summary>
    /// authored 字段应用（建树首放与 relayout 重放共用）。
    /// previous＝上一轮解析视图的同 id 节点：内容态字段（文本、字色、显隐、禁用、底色、进度值——业务运行期最常直接写在控件上的属性）
    /// 仅在 authored 值相对上一轮发生变化时才写入，未变化则保留控件上的运行态；previous 为 null（建树首放 / reapplyAuthored 重排）时全部写入。
    /// 几何与随缩放变化的属性（字号、描边、边框、图片/进度条绘制矩形）不受 previous 影响，每次重放照常刷新。
    /// </summary>
    private static void ApplyNodeFields(Control control, DjuiNodeV6 node, DjuiNodeV6? previous, string? defaultFont, DjuiImageVisualLayerV6 imageVisuals, DjuiProgressVisualLayerV6 progressVisuals, DjuiBorderVisualLayerV6 borderVisuals, DjuiButtonStateRegistryV6 buttonStates, float sceneScale = 1f)
    {
        // 控件 Name 取页面 JSON 的 name 字段——引擎 FindChild(name) / FindChildren(name) 的寻址依据（含克隆体）
        if (!string.IsNullOrWhiteSpace(node.Name)) control.Name = node.Name;
        ApplyBasic(control, node.Basic, previous?.Basic);
        ApplyTransformFields(control, node.Transform);
        ApplyAppearance(control, node.Appearance, previous?.Appearance);
        ApplyProgress(control, node.Progress, previous?.Progress);
        var isRadialProgress = control is Progress progress && IsRadial(progress);
        ApplyText(control, node.Text, defaultFont, sceneScale, previous?.Text);
        ApplyImageRefresh(control, node, imageVisuals, buttonStates);
        // 边框层在图片层之后挂载（描边盖图、仍在 authored 子项之下），relayout/SetImage 重放同构刷新
        borderVisuals.Apply(node.Id, control, node.Appearance, sceneScale);
        if (control is Progress target)
        {
            if (isRadialProgress) ApplyNativeProgressImage(target, node.Appearance);
            else progressVisuals.Apply(node.Id, target, node.Appearance);
        }
        ApplyLayout(control, node.Layout);
    }

    /// <summary>
    /// 运行期图片刷新（SetImage / image 绑定 / relayout 重放三方共用）：
    /// 非 Progress 走 imageVisuals.Apply（图片内容＋visual 矩形推导，矩形只吃 appearance 排版参数与
    /// 宿主当前宽高，不改宿主矩形＝只换图不动布局）；Button 再经 ApplyButton → buttonStates.Attach
    /// 刷新状态机 normal 图（hover/pressed/disabled 未配置的态自动跟随新底图）。
    /// Progress 静默跳过——进度条图片走专属视觉层，SetImageCore 入口处已拦截。
    /// </summary>
    internal static void ApplyImageRefresh(Control control, DjuiNodeV6 node,
        DjuiImageVisualLayerV6 imageVisuals, DjuiButtonStateRegistryV6 buttonStates)
    {
        if (control is Progress) return;
        imageVisuals.Apply(node.Id, control, node.Appearance);
        if (control is Button)
            ApplyButton(control, node.Button, node.Appearance, node.Transform, imageVisuals, buttonStates);
    }

    private static void ApplyInteraction(Control control, DjuiInteractionV6? interaction)
    {
        if (interaction == null) return;
        if (!string.IsNullOrEmpty(interaction.RoutedEvents) && Enum.TryParse<RoutedEvents>(interaction.RoutedEvents, out var routed)) control.RoutedEvents = routed;
        if (interaction.AllowDrag is bool allowDrag) control.AllowDrag = allowDrag;
        if (interaction.AllowDrop is bool allowDrop) control.AllowDrop = allowDrop;
        foreach (var behavior in interaction.Behaviors ?? [])
            if (behavior.Type == "TouchBehavior") control.AddTouchBehavior(behavior.ScaleFactor ?? 1f, behavior.EnablePressAnimation ?? false, behavior.EnableLongPress ?? false);
    }

    private static void ApplyEffects(Control control, DjuiEffectsV6? effects)
    {
        if (!string.IsNullOrEmpty(effects?.Preset)) DjuiEffectPresets.Apply(effects.Preset, control);
        else if (control is Button) DjuiEffectPresets.Apply("button_default", control);
    }

    private static void ApplyLayout(Control control, DjuiLayoutV6? layout)
    {
        if (layout == null) return;
        // Position/alignment/margin belong to the v6 solver. Applying authored layout margin here
        // would offset an already solved absolute rectangle a second time.
        if (layout.Padding is { Length: 4 } padding) control.Padding = new Thickness(padding[0], padding[1], padding[2], padding[3]);
        if (!string.IsNullOrEmpty(layout.HorizontalContentAlignment) && Enum.TryParse<HorizontalContentAlignment>(layout.HorizontalContentAlignment, out var horizontal))
            control.HorizontalContentAlignment = horizontal;
        if (!string.IsNullOrEmpty(layout.VerticalContentAlignment) && Enum.TryParse<VerticalContentAlignment>(layout.VerticalContentAlignment, out var vertical))
            control.VerticalContentAlignment = vertical;
    }

    /// <summary>Visible / Disabled 为内容态：authored 值未变则保留控件上的运行态（业务直接写 Visible / SetDisabled 的结果）。</summary>
    private static void ApplyBasic(Control control, DjuiBasicV6? basic, DjuiBasicV6? previous)
    {
        if (basic?.Visible is bool visible && previous?.Visible != visible) control.Visible = visible;
        if (basic?.Disabled is bool disabled && previous?.Disabled != disabled) control.Disabled = disabled;
        if (basic?.IsStatic is bool isStatic) control.IsStatic = isStatic;
    }

    private static void ApplyTransformFields(Control control, DjuiTransformV6? transform)
    {
        if (transform?.Rotation is float rotation) control.Rotation = rotation;
        if (transform?.Opacity is float opacity) control.Opacity = opacity;
        if (transform?.ZIndex is int zIndex) control.ZIndex = zIndex;
    }

    /// <summary>Background 为内容态（authored 值未变则保留运行态，如业务动态改的底色），其余外观属性照常应用。</summary>
    private static void ApplyAppearance(Control control, DjuiAppearanceV6? appearance, DjuiAppearanceV6? previous)
    {
        if (appearance == null) return;
        if (TryParseColor(appearance.Background, out var background) && previous?.Background != appearance.Background) control.Background = background;
        if (appearance.CornerRadius is float radius) control.CornerRadius = radius;
        if (appearance.ClipContent is bool clip) control.ClipContent = clip;
        if (appearance.Desaturated is bool desaturated) control.Desaturated = desaturated;
        if (appearance.ImageFlipX is bool flipX) control.ImageFlipX = flipX;
        if (appearance.ImageFlipY is bool flipY) control.ImageFlipY = flipY;
        if (appearance.SlicedEdges is { Length: 4 } edges) control.SlicedEdges = new Thickness(edges[0], edges[1], edges[2], edges[3]);
    }

    /// <summary>Text / TextColor 为内容态（authored 值未变则保留运行态）；字号/描边随 sceneScale 变化，每次照常应用。</summary>
    private static void ApplyText(Control control, DjuiTextV6? text, string? defaultFont, float sceneScale, DjuiTextV6? previous)
    {
        if (text == null) return;
        var font = string.IsNullOrEmpty(text.Font) ? defaultFont : text.Font;
        if (control is Label label) ApplyLabelText(label, text, font, sceneScale, previous);
        else if (control is Input input)
        {
            if (text.Text != null && previous?.Text != text.Text) input.Text = text.Text;
            if (!string.IsNullOrEmpty(font)) input.Font = font;
            if (text.FontSize is float size) input.FontSize = size * sceneScale;
            if (TryParseColor(text.TextColor, out var color) && previous?.TextColor != text.TextColor) input.TextColor = color;
            if (text.Bold is bool bold) input.Bold = bold;
        }
        else if (control is Button button && text.Text != null)
        {
            var buttonLabel = button.Children?.OfType<Label>().FirstOrDefault(child => child.Name == DjuiButtonStateV6.ButtonLabelName);
            if (buttonLabel == null)
            {
                buttonLabel = new Label { Name = DjuiButtonStateV6.ButtonLabelName, IsStatic = true };
                buttonLabel.FullScreen();
                buttonLabel.Parent = button;
            }
            ApplyLabelText(buttonLabel, text, font, sceneScale, previous);
        }
    }

    // 字号/描边补乘场景画板缩放（sceneScale）：画板子树内引擎只映射控件矩形，非矩形属性需自行缩放，
    // 否则场景页文字相对控件小一倍多（编辑器画布是整组缩放，字号跟随，两边须一致）。
    private static void ApplyLabelText(Label label, DjuiTextV6 text, string? font, float sceneScale, DjuiTextV6? previous)
    {
        if (text.Text != null && previous?.Text != text.Text) label.Text = text.Text;
        if (!string.IsNullOrEmpty(font)) label.Font = font;
        if (text.FontSize is float size) label.FontSize = size * sceneScale;
        if (TryParseColor(text.TextColor, out var color) && previous?.TextColor != text.TextColor) label.TextColor = color;
        if (text.StrokeSize is float strokeSize) label.StrokeSize = Math.Max(0, strokeSize * sceneScale);
        if (TryParseColor(text.StrokeColor, out var strokeColor)) label.StrokeColor = strokeColor;
        if (text.Bold is bool bold) label.Bold = bold;
        if (text.TextWrap is bool wrap) label.TextWrap = wrap;
        if (!string.IsNullOrEmpty(text.TextOverflow) && Enum.TryParse<TextTrimming>(text.TextOverflow, out var trimming)) label.TextTrimming = trimming;
    }

    private static void ApplyButton(Control control, DjuiButtonV6? button, DjuiAppearanceV6? appearance, DjuiTransformV6? transform, DjuiImageVisualLayerV6 imageVisuals, DjuiButtonStateRegistryV6 buttonStates)
    {
        // 引擎 Button 的 ImageHover/ImagePressed 在 v6 下不可用（图片画在 visual 子 Panel，宿主 Image 为空，
        // 且引擎没有 ImageDisabled），四态换图与禁用灰化全部由 DjuiButtonStateV6 在 visual 层自管。
        // 显式清空两态图（0.8.5）：无参构造走 DefaultTemplate，引擎默认 hover 图为蓝色高亮——
        // DJUI 未接管时会叠加显示，造成"单项变蓝"的歧义（2026-09-08 业务验收问题2）。
        if (control is not Button target) return;
        target.ImageHover = "";
        target.ImagePressed = "";
        buttonStates.Attach(target, button, appearance?.Image, transform?.Opacity ?? 1f, appearance?.Desaturated ?? false);
    }

    /// <summary>Value 为内容态（authored 值未变则保留运行态，如业务动态写的进度）；模式与朝向照常应用。</summary>
    private static void ApplyProgress(Control control, DjuiProgressV6? progress, DjuiProgressV6? previous)
    {
        if (control is not Progress target || progress == null) return;
        if (progress.Value is float value && previous?.Value != value) target.Value = value;
        if (!string.IsNullOrEmpty(progress.ProgressionMode) && Enum.TryParse<ProgressionMode>(progress.ProgressionMode, out var mode)) target.ProgressionMode = mode;
        if (progress.Rotation is float rotation) target.ProgressRotation = rotation;
    }

    private static bool IsRadial(Progress progress)
        => progress.ProgressionMode is ProgressionMode.Clockwise or ProgressionMode.CounterClockwise;

    /// <summary>放射状进度条原生路径应用（建树与 SetTint 运行期共用）。</summary>
    internal static void ApplyNativeProgressImage(Progress target, DjuiAppearanceV6? appearance)
    {
        target.Image = appearance?.Image ?? "";
        // 放射状进度条图在宿主自身（原生裁剪路径），染色直接落宿主 Background（同控件乘算）
        target.Background = TryParseColor(appearance?.ImageTint, out var tintColor) ? tintColor : null;
        target.SlicedEdges = appearance?.SlicedEdges is { Length: 4 } edges
            ? new Thickness(edges[0], edges[1], edges[2], edges[3])
            : new Thickness(0, 0, 0, 0);
        target.ClipContent = appearance?.ClipContent ?? false;
    }

    /// <summary>hex / rgba() 颜色串解析（background、imageTint 共用）。零异常实现，解析失败返回 false、color 为 White。</summary>
    internal static bool TryParseColor(string? raw, out Color color)
    {
        color = Color.White;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var value = raw.Trim();
        if (value[0] == '#')
            return TryParseHexColor(value, out color);

        var match = Regex.Match(value, @"^rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)(?:\s*,\s*([\d.]+))?\s*\)$", RegexOptions.IgnoreCase);
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var r)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var g)
            || !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var b))
            return false;

        var a = 255;
        if (match.Groups[4].Success)
        {
            if (!float.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var alpha) || !float.IsFinite(alpha))
                return false;
            a = alpha <= 1f ? Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255) : Math.Clamp((int)MathF.Round(alpha), 0, 255);
        }
        color = Color.FromArgb(a, Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
        return true;
    }

    private static bool TryParseHexColor(string value, out Color color)
    {
        color = Color.White;
        switch (value.Length)
        {
            case 4:
                if (!TryParseHexNibble(value[1], out var r4)
                    || !TryParseHexNibble(value[2], out var g4)
                    || !TryParseHexNibble(value[3], out var b4))
                    return false;
                color = Color.FromArgb(255, r4 * 17, g4 * 17, b4 * 17);
                return true;
            case 7:
                if (!TryParseHexByte(value[1], value[2], out var r)
                    || !TryParseHexByte(value[3], value[4], out var g)
                    || !TryParseHexByte(value[5], value[6], out var b))
                    return false;
                color = Color.FromArgb(255, r, g, b);
                return true;
            case 9:
                if (!TryParseHexByte(value[1], value[2], out var r9)
                    || !TryParseHexByte(value[3], value[4], out var g9)
                    || !TryParseHexByte(value[5], value[6], out var b9)
                    || !TryParseHexByte(value[7], value[8], out var a9))
                    return false;
                color = Color.FromArgb(a9, r9, g9, b9);
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseHexByte(char hi, char lo, out int value)
    {
        if (TryParseHexNibble(hi, out var h) && TryParseHexNibble(lo, out var l))
        {
            value = (h << 4) | l;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParseHexNibble(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }
}

#endif
