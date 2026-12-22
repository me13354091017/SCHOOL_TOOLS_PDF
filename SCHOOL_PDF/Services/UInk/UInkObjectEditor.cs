using System;
using System.Collections.Generic;
using System.Linq;
using SchoolPdf.Models;

namespace SchoolPdf.Services.UInk;

/// <summary>UInk 标准/完整级图形对象编辑：对象整体移动、删除，以及按注册预设 construction 重建后替换全部部件。</summary>
public static class UInkObjectEditor
{
    public static UInkObjectGroup? FindGroup(PageModel page, UInkShape shape)
    {
        if (!string.IsNullOrEmpty(shape.ObjectGroupId))
        {
            var byId = page.ObjectGroups.FirstOrDefault(g => g.Id == shape.ObjectGroupId);
            if (byId is not null) return byId;
        }
        return page.ObjectGroups.FirstOrDefault(g => g.Parts.Contains(shape));
    }

    public static bool CanEditPreset(UInkObjectGroup group)
        => UInkPresetRegistry.IsKnown(group.Preset) && group.Construction is { Count: > 0 };

    /// <summary>按新 construction/style 重建对象，替换整组部件并递增 revision（保持部件连续）。</summary>
    public static bool TryReplacePreset(PageModel page, UInkObjectGroup group,
        Dictionary<string, object?> construction, Dictionary<string, object?>? style, out string error)
    {
        error = "";
        if (!CanEditPreset(group))
        {
            error = UInkPresetRegistry.IsKnown(group.Preset)
                ? "该对象缺少有效 construction，只能整体编辑"
                : "该对象没有可编辑的注册预设参数，只能整体编辑";
            return false;
        }
        var candidate = new UInkObjectGroup
        {
            Id = group.Id,
            Revision = Math.Max(1, group.Revision) + 1,
            Preset = group.Preset,
            PartCount = group.PartCount,
            Transform = group.Transform is { Length: 6 } t ? (double[])t.Clone() : new double[] { 1, 0, 0, 1, 0, 0 },
            Construction = CloneMap(construction),
            Style = style is null ? null : CloneMap(style),
            Aux = group.Aux,
            Root = group.Root
        };
        if (!UInkPresetRegistry.TryRebuild(candidate, out var newParts, out error))
            return false;
        if (newParts.Count == 0)
        {
            error = "预设重建没有生成任何部件";
            return false;
        }
        if (group.Root is null || page.Shapes.IndexOf(group.Root) < 0)
        {
            error = "找不到对象首个部件";
            return false;
        }

        ApplyGroupMetadata(newParts, candidate, group.Root.UndoId);
        var oldSet = new HashSet<UInkShape>(group.Parts);
        if (group.Root is not null) oldSet.Add(group.Root);
        var ordered = new List<UInkShape>(page.Shapes.Count - oldSet.Count + newParts.Count);
        bool inserted = false;
        foreach (var shape in page.Shapes.ToList())
        {
            if (oldSet.Contains(shape))
            {
                if (!inserted && ReferenceEquals(shape, group.Root))
                {
                    ordered.AddRange(newParts);
                    inserted = true;
                }
                continue;
            }
            ordered.Add(shape);
        }
        if (!inserted)
        {
            error = "对象部件不连续，无法替换";
            return false;
        }
        page.Shapes.Clear();
        foreach (var shape in ordered)
            page.Shapes.Add(shape);

        group.Revision = candidate.Revision;
        group.PartCount = newParts.Count;
        group.Transform = candidate.Transform;
        group.Construction = candidate.Construction;
        group.Style = candidate.Style;
        group.Parts = newParts;
        group.Root = newParts[0];
        return true;
    }

    private static void ApplyGroupMetadata(List<UInkShape> parts, UInkObjectGroup group, int undoId)
    {
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            part.ObjectGroupId = group.Id;
            part.ObjectId = group.Id;
            part.ObjectRevision = group.Revision;
            part.ObjectPreset = group.Preset;
            part.ObjectPartCount = parts.Count;
            part.ObjectPartIndex = i;
            part.ObjectTransform = group.Transform is { Length: 6 } t ? (double[])t.Clone() : new double[] { 1, 0, 0, 1, 0, 0 };
            part.ObjectConstruction = CloneMap(group.Construction);
            part.ObjectStyle = group.Style is null ? null : CloneMap(group.Style);
            part.ObjectAux = group.Aux;
            part.ObjectPartRef = i > 0;
            part.ObjectRefId = i > 0 ? group.Id : null;
            part.UndoId = undoId;
            part.ContentId = (group.Root?.ContentId ?? 0) + i;
            part.ObjectMalformed = false;
        }
    }

    public static Dictionary<string, object?> CloneMap(Dictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in source)
            copy[kv.Key] = CloneValue(kv.Value);
        return copy;
    }

    private static object? CloneValue(object? value) => value switch
    {
        Dictionary<string, object?> map => CloneMap(map),
        List<object?> list => list.Select(CloneValue).ToList(),
        byte[] bytes => (byte[])bytes.Clone(),
        _ => value
    };

    /// <summary>对象整体移动：所有部件几何立即平移，同时平移编辑器 transform 的平移分量。</summary>
    public static void TranslateGroup(UInkObjectGroup group, double dx, double dy)
    {
        if (Math.Abs(dx) < 1e-12 && Math.Abs(dy) < 1e-12) return;
        foreach (var part in group.Parts)
            part.Translate(dx, dy);
        if (group.Transform is { Length: 6 } t)
        {
            t[4] += dx;
            t[5] += dy;
        }
        else if (UInkPresetRegistry.IsKnown(group.Preset))
        {
            group.Transform = new[] { 1.0, 0.0, 0.0, 1.0, dx, dy };
        }
        foreach (var part in group.Parts)
            part.ObjectTransform = group.Transform is { Length: 6 } tr ? (double[])tr.Clone() : null;
        if (group.Root is not null)
            group.Root.ObjectTransform = group.Transform is { Length: 6 } tro ? (double[])tro.Clone() : null;
    }

    public static void BumpRevision(UInkObjectGroup group)
    {
        group.Revision = Math.Max(1, group.Revision) + 1;
        foreach (var part in group.Parts)
            part.ObjectRevision = group.Revision;
        if (group.Root is not null)
            group.Root.ObjectRevision = group.Revision;
    }

    /// <summary>删除整个对象（或一个独立图形），保持其他图形顺序不变。</summary>
    public static bool DeleteShapeOrGroup(PageModel page, UInkShape shape)
    {
        var group = FindGroup(page, shape);
        if (group is not null)
        {
            var remove = new HashSet<UInkShape>(group.Parts);
            if (group.Root is not null) remove.Add(group.Root);
            var remaining = page.Shapes.Where(s => !remove.Contains(s)).ToList();
            page.Shapes.Clear();
            foreach (var item in remaining)
                page.Shapes.Add(item);
            page.ObjectGroups.Remove(group);
            return true;
        }
        return page.Shapes.Remove(shape);
    }
}
