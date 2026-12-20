// DJUI Runtime - manual zero-reflection deep clone for protocol v6 models (no #if CLIENT, no LINQ)
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace DjuiRuntime;

internal static class DjuiDeepCloneV6
{
    public static DjuiPageV6 Page(DjuiPageV6 s) => s is null ? null! : new DjuiPageV6
    {
        ProtocolVersion = s.ProtocolVersion,
        SchemaVersion = s.SchemaVersion,
        PageId = s.PageId,
        Kind = s.Kind,
        LocalSize = s.LocalSize is null ? null : Size(s.LocalSize),
        Window = s.Window is null ? null : WindowConfig(s.Window),
        Root = s.Root is null ? null! : Node(s.Root),
        Responsive = s.Responsive is null ? null : PageResponsive(s.Responsive),
    };

    public static DjuiSizeV6 Size(DjuiSizeV6 s) => new()
    {
        Width = s.Width,
        Height = s.Height,
    };

    public static DjuiWindowConfigV6 WindowConfig(DjuiWindowConfigV6 s) => new()
    {
        Mode = s.Mode,
        Transition = s.Transition is null ? null : Transition(s.Transition),
    };

    public static DjuiTransitionV6 Transition(DjuiTransitionV6 s) => new()
    {
        Open = s.Open,
        Close = s.Close,
    };

    public static DjuiPageResponsiveV6 PageResponsive(DjuiPageResponsiveV6 s) => new()
    {
        Wide = s.Wide is null ? null! : WideOverrides(s.Wide),
    };

    public static DjuiWideOverridesV6 WideOverrides(DjuiWideOverridesV6 s) => new()
    {
        Overrides = CloneOverridesDict(s.Overrides) ?? new Dictionary<string, Dictionary<string, JsonElement>>(),
    };

    public static DjuiNodeV6 Node(DjuiNodeV6 s) => s is null ? null! : new DjuiNodeV6
    {
        Id = s.Id,
        StarType = s.StarType,
        Name = s.Name,
        Basic = s.Basic is null ? null : Basic(s.Basic),
        Transform = s.Transform is null ? null : Transform(s.Transform),
        Anchor = s.Anchor is null ? null : Anchor(s.Anchor),
        Stretch = s.Stretch is null ? null : Stretch(s.Stretch),
        AspectRatio = s.AspectRatio is null ? null : AspectRatio(s.AspectRatio),
        SceneFrame = s.SceneFrame is null ? null : SceneFrame(s.SceneFrame),
        Appearance = s.Appearance is null ? null : Appearance(s.Appearance),
        Text = s.Text is null ? null : Text(s.Text),
        Button = s.Button is null ? null : Button(s.Button),
        Progress = s.Progress is null ? null : Progress(s.Progress),
        Layout = s.Layout is null ? null : Layout(s.Layout),
        Interaction = s.Interaction is null ? null : Interaction(s.Interaction),
        Effects = s.Effects is null ? null : Effects(s.Effects),
        Djui = s.Djui is null ? null : Extensions(s.Djui),
        WidthStretchRatio = s.WidthStretchRatio,
        HeightStretchRatio = s.HeightStretchRatio,
        WidthCompactRatio = s.WidthCompactRatio,
        HeightCompactRatio = s.HeightCompactRatio,
        TemplateRef = s.TemplateRef,
        TemplateOverrides = CloneOverridesDict(s.TemplateOverrides),
        TemplateLocalSize = s.TemplateLocalSize is null ? null : Size(s.TemplateLocalSize),
        Children = CloneNodeList(s.Children),
    };

    public static DjuiBasicV6 Basic(DjuiBasicV6 s) => new()
    {
        Visible = s.Visible,
        Disabled = s.Disabled,
        IsStatic = s.IsStatic,
    };

    public static DjuiTransformV6 Transform(DjuiTransformV6 s) => new()
    {
        X = s.X,
        Y = s.Y,
        Width = s.Width,
        Height = s.Height,
        Rotation = s.Rotation,
        Scale = CloneFloatArray(s.Scale),
        Opacity = s.Opacity,
        ZIndex = s.ZIndex,
    };

    public static DjuiAnchorV6 Anchor(DjuiAnchorV6 s) => new()
    {
        Target = s.Target,
        Side = s.Side,
        SafeEdges = CloneStringList(s.SafeEdges),
    };

    public static DjuiStretchV6 Stretch(DjuiStretchV6 s) => new()
    {
        Style = s.Style,
        Margins = s.Margins,
    };

    public static DjuiAspectRatioV6 AspectRatio(DjuiAspectRatioV6 s) => new()
    {
        Mode = s.Mode,
        Ratio = s.Ratio,
    };

    public static DjuiSceneFrameV6 SceneFrame(DjuiSceneFrameV6 s) => new()
    {
        BackgroundId = s.BackgroundId,
        Artboard = s.Artboard is null ? null! : Size(s.Artboard),
    };

    public static DjuiAppearanceV6 Appearance(DjuiAppearanceV6 s) => new()
    {
        Image = s.Image,
        Background = s.Background,
        ImageTint = s.ImageTint,
        ImageMask = s.ImageMask,
        SlicedEdges = CloneFloatArray(s.SlicedEdges),
        ImageBlurLevel = s.ImageBlurLevel,
        ImageFit = s.ImageFit,
        FocalX = s.FocalX,
        FocalY = s.FocalY,
        SourceSize = s.SourceSize is null ? null : Size(s.SourceSize),
        BorderThickness = s.BorderThickness,
        BorderColor = s.BorderColor,
        CornerRadius = s.CornerRadius,
        ClipContent = s.ClipContent,
        Desaturated = s.Desaturated,
        ImageFlipX = s.ImageFlipX,
        ImageFlipY = s.ImageFlipY,
    };

    public static DjuiTextV6 Text(DjuiTextV6 s) => new()
    {
        Text = s.Text,
        FontSize = s.FontSize,
        TextColor = s.TextColor,
        StrokeSize = s.StrokeSize,
        StrokeColor = s.StrokeColor,
        Bold = s.Bold,
        Font = s.Font,
        TextWrap = s.TextWrap,
        TextOverflow = s.TextOverflow,
    };

    public static DjuiButtonV6 Button(DjuiButtonV6 s) => new()
    {
        ImageHover = s.ImageHover,
        ImagePressed = s.ImagePressed,
        ImageDisabled = s.ImageDisabled,
    };

    public static DjuiProgressV6 Progress(DjuiProgressV6 s) => new()
    {
        Value = s.Value,
        ProgressionMode = s.ProgressionMode,
        Rotation = s.Rotation,
    };

    public static DjuiLayoutV6 Layout(DjuiLayoutV6 s) => new()
    {
        Margin = CloneFloatArray(s.Margin),
        Padding = CloneFloatArray(s.Padding),
        AutoSize = s.AutoSize,
        FlowOrientation = s.FlowOrientation,
        Spacing = CloneSpacingArray(s.Spacing),
        HorizontalAlignment = s.HorizontalAlignment,
        VerticalAlignment = s.VerticalAlignment,
        HorizontalContentAlignment = s.HorizontalContentAlignment,
        VerticalContentAlignment = s.VerticalContentAlignment,
        GridFlow = s.GridFlow,
        FlowDirection = s.FlowDirection,
        GridCount = s.GridCount,
        ContentOffset = CloneFloatArray(s.ContentOffset),
        ChildOrder = s.ChildOrder,
        AutoRelayout = s.AutoRelayout,
    };

    public static DjuiInteractionV6 Interaction(DjuiInteractionV6 s) => new()
    {
        RoutedEvents = s.RoutedEvents,
        AllowDrag = s.AllowDrag,
        AllowDrop = s.AllowDrop,
        Behaviors = CloneBehaviorList(s.Behaviors),
    };

    public static DjuiTouchBehaviorV6 TouchBehavior(DjuiTouchBehaviorV6 s) => s is null ? null! : new DjuiTouchBehaviorV6
    {
        Type = s.Type,
        ScaleFactor = s.ScaleFactor,
        EnablePressAnimation = s.EnablePressAnimation,
        EnableLongPress = s.EnableLongPress,
    };

    public static DjuiEffectsV6 Effects(DjuiEffectsV6 s) => new()
    {
        Preset = s.Preset,
    };

    public static DjuiExtensionsV6 Extensions(DjuiExtensionsV6 s) => new()
    {
        Action = s.Action,
        ClickSoundId = s.ClickSoundId,
        Bindings = CloneStringDict(s.Bindings),
        Locked = s.Locked,
    };

    private static float[]? CloneFloatArray(float[]? src)
    {
        if (src is null) return null;
        var dst = new float[src.Length];
        if (src.Length > 0) Array.Copy(src, dst, src.Length);
        return dst;
    }

    // Aligns with DjuiSpacingArrayConverter: 0 -> [0,0], 1 -> [v,v], >=2 -> [v0,v1]
    private static float[]? CloneSpacingArray(float[]? src)
    {
        if (src is null) return null;
        return src.Length switch
        {
            0 => new[] { 0f, 0f },
            1 => new[] { src[0], src[0] },
            _ => new[] { src[0], src[1] },
        };
    }

    private static List<string> CloneStringList(List<string>? src)
    {
        if (src is null) return null!;
        var dst = new List<string>(src.Count);
        for (var i = 0; i < src.Count; i++) dst.Add(src[i]);
        return dst;
    }

    private static List<DjuiNodeV6> CloneNodeList(List<DjuiNodeV6>? src)
    {
        if (src is null) return null!;
        var dst = new List<DjuiNodeV6>(src.Count);
        for (var i = 0; i < src.Count; i++) dst.Add(Node(src[i]));
        return dst;
    }

    private static List<DjuiTouchBehaviorV6>? CloneBehaviorList(List<DjuiTouchBehaviorV6>? src)
    {
        if (src is null) return null;
        var dst = new List<DjuiTouchBehaviorV6>(src.Count);
        for (var i = 0; i < src.Count; i++) dst.Add(TouchBehavior(src[i]));
        return dst;
    }

    private static Dictionary<string, string>? CloneStringDict(Dictionary<string, string>? src)
    {
        if (src is null) return null;
        var dst = new Dictionary<string, string>(src.Count, src.Comparer);
        foreach (var kv in src) dst.Add(kv.Key, kv.Value);
        return dst;
    }

    private static Dictionary<string, Dictionary<string, JsonElement>>? CloneOverridesDict(
        Dictionary<string, Dictionary<string, JsonElement>>? src)
    {
        if (src is null) return null;
        var dst = new Dictionary<string, Dictionary<string, JsonElement>>(src.Count, src.Comparer);
        foreach (var kv in src)
        {
            if (kv.Value is null)
            {
                dst.Add(kv.Key, null!);
                continue;
            }
            var inner = new Dictionary<string, JsonElement>(kv.Value.Count, kv.Value.Comparer);
            foreach (var innerKv in kv.Value) inner.Add(innerKv.Key, innerKv.Value);
            dst.Add(kv.Key, inner);
        }
        return dst;
    }
}
