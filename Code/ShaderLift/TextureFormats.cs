using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;
using System;
using System.Collections.Generic;

using System.Linq;

namespace Frostbite3.ShaderLift;

/// <summary>
/// Frostbite records colour space per texture, in the pixel format of the .res; s&amp;box fixes it per
/// slot. So a slot takes its colour space from the textures that really land in it: what materials
/// assign if any do, otherwise the texture baked into the shader. Names decide nothing here, because
/// they cannot: T_Asphalt_WornMask_01_D is BC1_SRGB and T_Default_Noise_D is BC4_UNORM.
/// harvest\texture_formats.csv comes from frosty_texture_formats; harvest\material_textures.csv is a
/// scan of the project's .vmat files, as shader,slot,texture,material.
/// </summary>
public static class TextureFormats
{
    static Dictionary<string, string> s_byPath, s_byLeaf;
    static Dictionary<string, Dictionary<string, int>> s_slots;
    public static int Decided, Mixed, Unknown;

    /// <summary>Forget the tables, for a run against different inputs.</summary>
    public static void Reset() { s_byPath = null; s_byLeaf = null; s_slots = null; }

    static string Clean(string p)
    {
        p = p.Replace((char)92, (char)47).ToLowerInvariant();
        return p.EndsWith(".png") || p.EndsWith(".tga") || p.EndsWith(".dds") || p.EndsWith(".jpg") ? p.Substring(0, p.Length - 4) : p;
    }

    static string LeafOf(string p) => p.Substring(p.LastIndexOf('/') + 1);

    static void Load()
    {
        if (s_byPath != null) return;

        // Built aside and published last: a throw here must fail the run, not leave a half table
        // that the next shader takes for a finished one.
        var byPath = new Dictionary<string, string>();
        var byLeaf = new Dictionary<string, string>();
        var slots = new Dictionary<string, Dictionary<string, int>>();

        foreach (var line in LiftContext.LinesOrEmpty("textures", "texture_formats.csv").Skip(1))
        {
            var c = line.Split(',');
            if (c.Length < 2 || c[1] == "ERROR") continue;
            string path = Clean(c[0]), leaf = LeafOf(path);
            byPath[path] = c[1];

            // A leaf shared by textures of different encoding proves nothing, so it answers nothing.
            if (!byLeaf.TryGetValue(leaf, out var other)) byLeaf[leaf] = c[1];
            else if (other != null && IsSrgb(other) != IsSrgb(c[1])) byLeaf[leaf] = null;
        }

        foreach (var line in LiftContext.LinesOrEmpty("textures", "material_textures.csv"))
        {
            var c = line.Split(',');
            if (c.Length < 3) continue;
            string shader = LeafOf(c[0]);
            if (shader.EndsWith(".shader")) shader = shader.Substring(0, shader.Length - 7);
            string key = shader + "|" + c[1].ToLowerInvariant();
            if (!slots.TryGetValue(key, out var slot)) slots[key] = slot = new();
            string tex = Clean(c[2]);
            slot[tex] = slot.GetValueOrDefault(tex) + 1;
        }

        if (byPath.Count == 0)   // slots may be empty: the mount has no materials scanned yet
            throw new InvalidOperationException("texture format tables are empty: " + byPath.Count + " textures, " + slots.Count + " slots");

        s_byLeaf = byLeaf; s_slots = slots; s_byPath = byPath;
    }

    static bool IsSrgb(string format) => format.IndexOf("SRGB", StringComparison.OrdinalIgnoreCase) >= 0;

    static string Find(string path)
    {
        path = Clean(path);
        if (s_byPath.TryGetValue(path, out var f)) return f;
        return s_byLeaf.TryGetValue(LeafOf(path), out f) ? f : null;
    }

    /// <summary>A texture's own Frostbite pixel format (BC1_SRGB, BC5_UNORM, ...), or null if the dump has no row for it.</summary>
    public static string FormatOf(string path)
    {
        Load();
        return Find(path);
    }

    /// <summary>
    /// Whether an array slot's texture is sRGB. Arrays are built from raw pixels at runtime with no
    /// sRGB view, so unlike a slot this decides whether the shader has to decode what it reads.
    /// </summary>
    public static bool IsSrgbArray(Tex t)
    {
        Load();
        var format = string.IsNullOrEmpty(t.Asset) ? null : Find(t.Asset);
        return format != null && IsSrgb(format);
    }

    /// <summary>Null when Frostbite's data says nothing about this slot, so the name rule stands.</summary>
    public static (bool? srgb, string why, string conflict) Decide(string shaderLeaf, Tex t)
    {
        Load();
        if (t.Array) return (null, null, null);

        if (s_slots.TryGetValue(shaderLeaf.ToLowerInvariant() + "|" + t.Name.ToLowerInvariant(), out var slot))
        {
            int srgb = 0, linear = 0; string example = null;
            foreach (var (tex, count) in slot)
            {
                var format = Find(tex);
                if (format == null) continue;
                example ??= format;
                if (IsSrgb(format)) srgb += count; else linear += count;
            }
            if (srgb + linear > 0)
            {
                bool useSrgb = srgb >= linear;
                string conflict = srgb > 0 && linear > 0 ? t.Name + ": " + srgb + " sRGB, " + linear + " linear material(s) share this slot" : null;
                return (useSrgb, example + " in materials", conflict);
            }
        }

        if (!string.IsNullOrEmpty(t.Asset))
        {
            var format = Find(t.Asset);
            if (format != null) return (IsSrgb(format), format + " baked", null);
        }
        return (null, null, null);
    }
}
