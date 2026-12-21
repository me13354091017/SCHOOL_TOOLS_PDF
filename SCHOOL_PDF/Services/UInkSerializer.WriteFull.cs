using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services;

// UInk 1.1 完整级写入辅助：HDR 颜色、扩展 Ink/Shape 外观、对象层元数据、Media。
public static partial class UInkSerializer
{
    private static void WriteColorFull(MpWriter writer, UInkColor color)
    {
        var fallback = color.Fallback;
        uint fb = (uint)((fallback.R << 16) | (fallback.G << 8) | fallback.B);
        bool extended = color.HasExtended && color.Space is "srgb" or "scrgb"
            && color.Components is { Length: 3 } && color.Components.All(v => IsFinite(v));
        if (!extended)
        {
            writer.WriteMap(1);
            writer.WriteString("fallback");
            writer.WriteUInt32(fb);
            return;
        }
        writer.WriteMap(3);
        writer.WriteString("fallback");
        writer.WriteUInt32(fb);
        writer.WriteString("space");
        writer.WriteString(color.Space);
        writer.WriteString("components");
        writer.WriteArray(3);
        foreach (var c in color.Components)
            writer.WriteFloat32(c);
    }

    private sealed class RichWritePoint
    {
        public double X, Y, Width;
        public UInkColor? Color;
        public double? Opacity;
    }

    private static void WriteRichStrokeBlock(MpWriter writer, UInkInk ink, ref int contentId, double coord)
    {
        if (ink.Points.Count == 0) return;
        var clone = ink.Clone();
        if (Math.Abs(coord - 1) > 1e-9)
            clone.Scale(coord, coord);

        int inkType = clone.InkType is 0 or 1 or 2 or 3 ? clone.InkType : 1;
        bool hasNib = clone.Nib.Shape != 0 || clone.Nib.Orientation != 0
            || Math.Abs(clone.Nib.Aspect - 1.0) > 1e-6;
        bool hasCap = clone.Cap is >= 1 and <= 2;
        bool rol = clone.RenderOnlyWhenLatest;
        int keyCount = 8 + (hasNib ? 1 : 0) + (hasCap ? 1 : 0) + (rol ? 1 : 0);
        int undoId = contentId;

        writer.WriteMap(keyCount);
        writer.WriteString("type"); writer.WriteUInt16(3);
        writer.WriteString("contentId"); writer.WriteUInt32((uint)contentId);
        writer.WriteString("undoId"); writer.WriteUInt32((uint)undoId);
        writer.WriteString("inkType"); writer.WriteInt32(inkType);
        writer.WriteString("color"); WriteColorFull(writer, clone.Color);
        writer.WriteString("opacity"); writer.WriteFloat32((float)Math.Clamp(clone.Opacity, 0, 1));
        writer.WriteString("texture"); writer.WriteInt32(clone.Texture);
        if (hasNib)
        {
            writer.WriteString("nib");
            writer.WriteMap(3);
            writer.WriteString("shape"); writer.WriteInt32(clone.Nib.Shape);
            writer.WriteString("aspect"); writer.WriteFloat32((float)Math.Max(1e-4, clone.Nib.Aspect));
            writer.WriteString("orientation"); writer.WriteInt32(clone.Nib.Orientation);
        }
        if (hasCap)
        {
            writer.WriteString("cap"); writer.WriteInt32(clone.Cap);
        }
        if (rol)
        {
            writer.WriteString("renderOnlyWhenLatest"); writer.WriteBool(true);
        }
        writer.WriteString("points");
        writer.WriteArray(clone.Points.Count);
        double prevX = 0, prevY = 0;
        for (int i = 0; i < clone.Points.Count; i++)
        {
            var p = clone.Points[i];
            bool anchor = p.Color is not null && p.Opacity is not null;
            writer.WriteMap(anchor ? 5 : 3);
            writer.WriteString("x");
            writer.WriteFloat32(i == 0 ? (float)p.X : (float)(p.X - prevX));
            writer.WriteString("y");
            writer.WriteFloat32(i == 0 ? (float)p.Y : (float)(p.Y - prevY));
            writer.WriteString("width");
            writer.WriteFloat32((float)Math.Max(0.05, p.Width));
            if (anchor)
            {
                writer.WriteString("color"); WriteColorFull(writer, p.Color!);
                writer.WriteString("opacity"); writer.WriteFloat32((float)Math.Clamp(p.Opacity!.Value, 0, 1));
            }
            prevX = p.X;
            prevY = p.Y;
        }
        contentId++;
    }

    private static void WriteObjectMeta(MpWriter writer, UInkShape s)
    {
        writer.WriteString("object");
        if (s.ObjectPartRef)
        {
            writer.WriteMap(2);
            writer.WriteString("ref");
            writer.WriteString(s.ObjectRefId ?? s.ObjectId ?? "");
            writer.WriteString("partIndex");
            writer.WriteInt32(s.ObjectPartIndex ?? 0);
            return;
        }
        int keys = 3; // id, revision, partCount
        bool hasPreset = !string.IsNullOrEmpty(s.ObjectPreset);
        bool hasTransform = s.ObjectTransform is { Length: 6 };
        bool hasConstruction = s.ObjectConstruction is not null;
        bool hasStyle = s.ObjectStyle is not null;
        bool hasAux = s.ObjectAux != 0;
        if (hasPreset) keys++;
        if (hasTransform) keys++;
        if (hasConstruction) keys++;
        if (hasStyle) keys++;
        if (hasAux) keys++;
        writer.WriteMap(keys);
        writer.WriteString("id"); writer.WriteString(s.ObjectId ?? "");
        writer.WriteString("revision"); writer.WriteInt32((int)(s.ObjectRevision ?? 1));
        if (hasPreset)
        {
            writer.WriteString("preset"); writer.WriteString(s.ObjectPreset);
        }
        writer.WriteString("partCount"); writer.WriteInt32(s.ObjectPartCount ?? 1);
        if (hasTransform)
        {
            writer.WriteString("transform");
            writer.WriteArray(6);
            foreach (var v in s.ObjectTransform!) writer.WriteFloat32((float)v);
        }
        if (hasConstruction)
        {
            writer.WriteString("construction");
            WriteMpValue(writer, s.ObjectConstruction);
        }
        if (hasStyle)
        {
            writer.WriteString("style");
            WriteMpValue(writer, s.ObjectStyle);
        }
        if (hasAux)
        {
            writer.WriteString("aux"); writer.WriteInt32(s.ObjectAux);
        }
    }

    private static void WriteMpValue(MpWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteBool(false);
                break;
            case bool b:
                writer.WriteBool(b);
                break;
            case string s:
                writer.WriteString(s);
                break;
            case int i:
                writer.WriteInt32(i);
                break;
            case short sh:
                writer.WriteInt32(sh);
                break;
            case byte by:
                writer.WriteInt32(by);
                break;
            case uint ui:
                writer.WriteUInt32(ui);
                break;
            case long l:
                writer.WriteInt32(checked((int)l));
                break;
            case ulong ul:
                writer.WriteUInt64(ul);
                break;
            case float f:
                writer.WriteFloat32(f);
                break;
            case double d:
                writer.WriteFloat32((float)d);
                break;
            case IDictionary<string, object?> map:
                writer.WriteMap(map.Count);
                foreach (var kv in map)
                {
                    writer.WriteString(kv.Key);
                    WriteMpValue(writer, kv.Value);
                }
                break;
            case IList<object?> list:
                writer.WriteArray(list.Count);
                foreach (var item in list) WriteMpValue(writer, item);
                break;
            case byte[] bytes:
                writer.WriteBinary(bytes);
                break;
            default:
                writer.WriteString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                break;
        }
    }

    private static void WriteMediaBlock(MpWriter writer, UInkMedia media, ref int contentId, double coord)
    {
        var m = media.Clone();
        if (Math.Abs(coord - 1) > 1e-9)
            m.Scale(coord, coord);
        bool hasSize = m.Width > 0 && m.Height > 0;
        bool hasCrop = m.Crop is { Width: > 0, Height: > 0 };
        bool hasPageCount = m.PageCount is not null;
        bool hasPageIndex = m.PageIndex is not null;
        bool hasAudio = m.IsAudio;
        int keys = 5 + 2 + 1 + 1; // type/contentId/undoId/path/mimeType + transform/opacity + fit + width,height? adjust
        keys = 5;
        if (hasSize) keys += 2;
        keys += 2; // transform, opacity
        keys += 1; // fit
        if (hasCrop) keys += 1;
        if (hasPageCount) keys += 1;
        if (hasPageIndex) keys += 1;
        if (hasAudio)
        {
            keys += 3;
            if (m.Autoplay) keys++;
            if (m.Loop) keys++;
            if (Math.Abs(m.StartTime) > 1e-9) keys++;
            if (Math.Abs(m.PlaybackRate - 1.0) > 1e-9) keys++;
        }
        if (m.RenderOnlyWhenLatest) keys += 1;

        int undoId = contentId;
        writer.WriteMap(keys);
        writer.WriteString("type"); writer.WriteUInt16(4);
        writer.WriteString("contentId"); writer.WriteUInt32((uint)contentId);
        writer.WriteString("undoId"); writer.WriteUInt32((uint)undoId);
        writer.WriteString("path"); writer.WriteString(m.Path);
        writer.WriteString("mimeType"); writer.WriteString(m.MimeType);
        if (hasSize)
        {
            writer.WriteString("width"); writer.WriteFloat32((float)m.Width);
            writer.WriteString("height"); writer.WriteFloat32((float)m.Height);
        }
        writer.WriteString("transform");
        writer.WriteArray(6);
        foreach (var v in m.Transform) writer.WriteFloat32((float)v);
        writer.WriteString("opacity"); writer.WriteFloat32((float)Math.Clamp(m.Opacity, 0, 1));
        writer.WriteString("fit"); writer.WriteInt32(m.Fit);
        if (hasCrop)
        {
            writer.WriteString("crop");
            writer.WriteMap(4);
            writer.WriteString("x"); writer.WriteFloat32((float)m.Crop!.X);
            writer.WriteString("y"); writer.WriteFloat32((float)m.Crop.Y);
            writer.WriteString("width"); writer.WriteFloat32((float)m.Crop.Width);
            writer.WriteString("height"); writer.WriteFloat32((float)m.Crop.Height);
        }
        if (hasPageCount)
        {
            writer.WriteString("pageCount"); writer.WriteInt32(m.PageCount!.Value);
        }
        if (hasPageIndex)
        {
            writer.WriteString("pageIndex"); writer.WriteInt32(m.PageIndex!.Value);
        }
        if (hasAudio)
        {
            writer.WriteString("volume"); writer.WriteFloat32((float)Math.Clamp(m.Volume, 0, 1));
            writer.WriteString("startTime"); writer.WriteFloat32((float)Math.Max(0, m.StartTime));
            writer.WriteString("playbackRate"); writer.WriteFloat32((float)Math.Max(0.01, m.PlaybackRate));
            if (m.Autoplay)
            {
                writer.WriteString("autoplay"); writer.WriteBool(true);
            }
            if (m.Loop)
            {
                writer.WriteString("loop"); writer.WriteBool(true);
            }
        }
        if (m.RenderOnlyWhenLatest)
        {
            writer.WriteString("renderOnlyWhenLatest"); writer.WriteBool(true);
        }
        contentId++;
    }
}