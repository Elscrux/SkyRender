using OpenTK.Graphics.OpenGL4;

namespace SkyRender;

/// <summary>
/// What the current GL context can do, queried once per context. Phase 2 of the
/// dense-scene work gates its GL 4.3+/4.4+ paths on this; the GL 3.3 fallback paths
/// (offscreen tools, older drivers) stay the default wherever a capability is absent.
/// Call <see cref="Refresh"/> on the GL thread after making a context current;
/// <see cref="GlRenderer.Initialize"/> does it for the renderer's context.
/// </summary>
public static class GlCapabilities
{
    public static int VersionMajor { get; private set; }
    public static int VersionMinor { get; private set; }
    /// <summary>The GL_RENDERER string, for diagnostics.</summary>
    public static string Renderer { get; private set; } = "";

    /// <summary>GL_ARB_multi_draw_indirect: one call drives many draws from a buffer
    /// of indirect commands (the MDI batching path).</summary>
    public static bool HasMultiDrawIndirect { get; private set; }
    /// <summary>GL_ARB_bindless_texture: resident texture handles set as uniforms or
    /// per-draw data, removing per-draw texture binds.</summary>
    public static bool HasBindlessTextures { get; private set; }
    /// <summary>GL_ARB_shader_storage_buffer_object (core 4.3): readable/writable
    /// shader buffers, used for per-draw data and compute culling.</summary>
    public static bool HasShaderStorageBuffers { get; private set; }
    /// <summary>GL_ARB_shader_draw_parameters: gl_DrawID in the shader, used to index
    /// per-draw data under MDI.</summary>
    public static bool HasShaderDrawParameters { get; private set; }
    /// <summary>GL_ARB_shader_base_instance: gl_BaseInstance in the shader, the batch's
    /// offset into the per-draw data under MDI.</summary>
    public static bool HasShaderBaseInstance { get; private set; }

    /// <summary>Core 4.3 or newer (SSBOs, compute shaders, gl_DrawID via
    /// ARB_shader_draw_parameters semantics).</summary>
    public static bool IsAtLeast43 => VersionMajor > 4 || (VersionMajor == 4 && VersionMinor >= 3);
    /// <summary>Core 4.6 or newer.</summary>
    public static bool IsAtLeast46 => VersionMajor > 4 || (VersionMajor == 4 && VersionMinor >= 6);

    private static bool _hasExtensions;

    /// <summary>Re-reads the capabilities of the current context. GL thread only.</summary>
    public static void Refresh()
    {
        string version = GL.GetString(StringName.Version) ?? "";
        Renderer = GL.GetString(StringName.Renderer) ?? "";

        // "4.6.0 NVIDIA 566.36" / "3.3.0 Mesa 24.0" / "4.6.0 Compatibility Profile Context".
        // Leading non-digits (some drivers prefix "OpenGL ES ") are skipped.
        VersionMajor = 0;
        VersionMinor = 0;
        int i = 0;
        while (i < version.Length && (version[i] < '0' || version[i] > '9')) i++;
        int j = i;
        while (j < version.Length && (char.IsDigit(version[j]) || version[j] == '.')) j++;
        var parts = version[i..j].Split('.');
        if (parts.Length >= 1 && int.TryParse(parts[0], out int major)) VersionMajor = major;
        if (parts.Length >= 2 && int.TryParse(parts[1], out int minor)) VersionMinor = minor;

        _hasExtensions = HasExtension("GL_ARB_multi_draw_indirect");
        HasMultiDrawIndirect = _hasExtensions;
        HasBindlessTextures = HasExtension("GL_ARB_bindless_texture");
        HasShaderStorageBuffers = IsAtLeast43 || HasExtension("GL_ARB_shader_storage_buffer_object");
        HasShaderDrawParameters = IsAtLeast43 || HasExtension("GL_ARB_shader_draw_parameters");
        HasShaderBaseInstance = IsAtLeast46 || HasExtension("GL_ARB_shader_base_instance");
    }

    private static bool HasExtension(string name)
    {
        if (VersionMajor == 0 && VersionMinor == 0) return false;
        // glGetStringi is the core way from 3.0; the concatenated glGetString
        // string is deprecated and modern drivers (NVIDIA) return it empty.
        GL.GetInteger(GetPName.NumExtensions, out int count);
        for (uint k = 0; k < (uint)count; k++)
            if (GL.GetString(StringNameIndexed.Extensions, (int)k) == name) return true;
        return false;
    }
}
