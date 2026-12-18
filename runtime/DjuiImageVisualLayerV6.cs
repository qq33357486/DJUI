// DJUI Runtime - protocol v6 internal image visual sublayer
#if CLIENT

using GameUI.Control;

namespace DjuiRuntime;

/// <summary>
/// Manages non-authored image children. StarEngine's public Texture API exposes only Path,
/// so contain/cover use appearance.sourceSize as the synchronous intrinsic-size contract.
/// </summary>
internal sealed class DjuiImageVisualLayerV6 : IDisposable, IThinker
{
    internal const string ReservedNamePrefix = "__djui.v6.visual.image.";
    private readonly Dictionary<Control, State> _visuals = new();
    private readonly HashSet<string> _warnedMissingSourceSize = new(StringComparer.Ordinal);
    private bool _disposed;

    public bool DoesThink { get; set; } = true;

    public DjuiImageVisualLayerV6() => Game.RegisterThinker(this);

    private sealed class State(Panel visual, string nodeId)
    {
        public Panel Visual { get; } = visual;
        public string NodeId { get; } = nodeId;
        public DjuiAppearanceV6? Appearance { get; set; }
        public float LastWidth { get; set; } = float.NaN;
        public float LastHeight { get; set; } = float.NaN;
        public bool HasApplied { get; set; }
        public string? LastImageTint { get; set; }
        public bool LastFlipX { get; set; }
        public bool LastFlipY { get; set; }
        public float LastEdgeL { get; set; }
        public float LastEdgeT { get; set; }
        public float LastEdgeR { get; set; }
        public float LastEdgeB { get; set; }
        public bool LastClipContent { get; set; }
        public bool HasGeometry { get; set; }
        public float LastRectX { get; set; }
        public float LastRectY { get; set; }
        public float LastRectW { get; set; }
        public float LastRectH { get; set; }
    }

    public void Apply(string nodeId, Control authored, DjuiAppearanceV6? appearance)
    {
        var image = appearance?.Image;
        if (string.IsNullOrWhiteSpace(image))
        {
            Remove(authored);
            authored.ClipContent = appearance?.ClipContent ?? false;
            return;
        }

        // The authored control remains layout/control only; rendering lives in one persistent static child.
        if (!string.IsNullOrEmpty(authored.Image)) authored.Image = "";
        if (!_visuals.TryGetValue(authored, out var state))
        {
            var created = new Panel { Name = ReservedNamePrefix + nodeId, IsStatic = true };
            state = new State(created, nodeId);
            created.Parent = authored;
            _visuals.Add(authored, state);
        }
        state.Appearance = appearance;
        var visual = state.Visual;

        var desaturated = appearance?.Desaturated ?? false;
        if (!state.HasApplied || !string.Equals(visual.Image, image, StringComparison.Ordinal))
            visual.Image = image;
        if (!state.HasApplied || visual.Desaturated != desaturated)
            visual.Desaturated = desaturated;
        // 图片染色：引擎乘算 tint 只发生在同一 Control 的 Background×Image 之间（跨控件不作用，
        // 1003 探针实测），必须写在画图的 visual 子层上而不是宿主。空/非法＝撤销染色。
        var tint = appearance?.ImageTint;
        if (!state.HasApplied || !string.Equals(state.LastImageTint, tint, StringComparison.Ordinal))
        {
            visual.Background = DjuiTreeBuilderV6.TryParseColor(tint, out var tintColor)
                ? tintColor
                : null;
            state.LastImageTint = tint;
        }
        var flipX = appearance?.ImageFlipX ?? false;
        var flipY = appearance?.ImageFlipY ?? false;
        if (!state.HasApplied || state.LastFlipX != flipX)
        {
            visual.ImageFlipX = flipX;
            state.LastFlipX = flipX;
        }
        if (!state.HasApplied || state.LastFlipY != flipY)
        {
            visual.ImageFlipY = flipY;
            state.LastFlipY = flipY;
        }
        // 图片实际绘制在 visual 子节点；九宫格边距也必须落在该节点，
        // 不能只设置宿主 authored（宿主自身 Image 已被清空）。
        var el = appearance?.SlicedEdges is { Length: 4 } edges ? edges[0] : 0f;
        var et = appearance?.SlicedEdges is { Length: 4 } ? appearance.SlicedEdges[1] : 0f;
        var er = appearance?.SlicedEdges is { Length: 4 } ? appearance.SlicedEdges[2] : 0f;
        var eb = appearance?.SlicedEdges is { Length: 4 } ? appearance.SlicedEdges[3] : 0f;
        if (!state.HasApplied || state.LastEdgeL != el || state.LastEdgeT != et || state.LastEdgeR != er || state.LastEdgeB != eb)
        {
            visual.SlicedEdges = new Thickness(el, et, er, eb);
            state.LastEdgeL = el;
            state.LastEdgeT = et;
            state.LastEdgeR = er;
            state.LastEdgeB = eb;
        }

        // cover/圆角需要宿主裁剪；尺寸同步只更新矩形，不回退业务后续设置的裁剪属性。
        var clipContent = string.Equals(appearance?.ImageFit, "cover", StringComparison.Ordinal)
            || (appearance?.CornerRadius ?? 0f) > 0f || (appearance?.ClipContent ?? false);
        if (!state.HasApplied || state.LastClipContent != clipContent)
        {
            authored.ClipContent = clipContent;
            state.LastClipContent = clipContent;
        }
        state.HasApplied = true;

        RefreshGeometry(authored);
    }

    // 仅重算图片矩形：不重放 normal 图、灰度、染色或宿主显隐/透明度，保持按钮当前状态。
    internal void RefreshGeometry(Control authored)
    {
        if (_disposed || !authored.IsValid || !_visuals.TryGetValue(authored, out var state)) return;
        var visual = state.Visual;
        if (!visual.IsValid) return;
        var appearance = state.Appearance;
        var fit = appearance?.ImageFit ?? "stretch";
        var cover = string.Equals(fit, "cover", StringComparison.Ordinal);
        var parentWidth = Math.Max(0, authored.Width);
        var parentHeight = Math.Max(0, authored.Height);
        state.LastWidth = parentWidth;
        state.LastHeight = parentHeight;
        var x = 0f;
        var y = 0f;
        var width = parentWidth;
        var height = parentHeight;
        var source = appearance?.SourceSize;
        if (!string.Equals(fit, "stretch", StringComparison.Ordinal) && source is { Width: > 0, Height: > 0 })
        {
            var scale = cover
                ? MathF.Max(parentWidth / source.Width, parentHeight / source.Height)
                : MathF.Min(parentWidth / source.Width, parentHeight / source.Height);
            width = source.Width * scale;
            height = source.Height * scale;
            var focalX = Math.Clamp(appearance?.FocalX ?? 0.5f, 0, 1);
            var focalY = Math.Clamp(appearance?.FocalY ?? 0.5f, 0, 1);
            x = (parentWidth - width) * focalX;
            y = (parentHeight - height) * focalY;
        }
        else if (!string.Equals(fit, "stretch", StringComparison.Ordinal) && _warnedMissingSourceSize.Add(state.NodeId + "\n" + appearance?.Image))
        {
            Game.Logger.LogWarning("DJUI v6: node {NodeId} uses imageFit={ImageFit} without positive appearance.sourceSize; falling back to stretch because StarEngine does not expose synchronous intrinsic texture dimensions.", state.NodeId, fit);
        }

        if (state.HasGeometry
            && state.LastRectX == x
            && state.LastRectY == y
            && state.LastRectW == width
            && state.LastRectH == height)
            return;
        state.HasGeometry = true;
        state.LastRectX = x;
        state.LastRectY = y;
        state.LastRectW = width;
        state.LastRectH = height;
        DjuiLayoutSessionV6.ApplyRect(visual, new DjuiRectV6(x, y, width, height));
    }

    public void Think(int delta)
    {
        if (_disposed) return;
        // 与线性进度条同样按设定宽高同步，不依赖布局后的 OnSizeChanged（隐藏/未挂树也要同步）。
        List<Control>? invalid = null;
        foreach (var (authored, state) in _visuals)
        {
            if (!authored.IsValid || !state.Visual.IsValid)
            {
                (invalid ??= new()).Add(authored);
                continue;
            }
            if (state.LastWidth != Math.Max(0, authored.Width) || state.LastHeight != Math.Max(0, authored.Height))
                RefreshGeometry(authored);
        }
        if (invalid != null) foreach (var authored in invalid) _visuals.Remove(authored);
    }

    /// <summary>取回宿主对应的 visual 子 Panel（未创建图片层时为 null）。按钮状态机用它切换状态图。</summary>
    internal Panel? GetVisual(Control authored) => _visuals.TryGetValue(authored, out var state) ? state.Visual : null;

    private void Remove(Control authored)
    {
        authored.Image = "";
        if (!_visuals.Remove(authored, out var state)) return;
        state.Visual.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DoesThink = false;
        Game.UnregisterThinker(this);
        foreach (var state in _visuals.Values) if (state.Visual.IsValid) state.Visual.Dispose();
        _visuals.Clear();
        _warnedMissingSourceSize.Clear();
    }
}

#endif
