using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL4;

namespace SkyRender;

/// <summary>
/// Compiles and links an OpenGL shader program from vertex + fragment source.
/// Caches uniform locations for fast access.
/// </summary>
/// <remarks>
/// SHADER EDITING WARNING: GLSL source files (.vert/.frag) MUST be pure ASCII,
/// including inside comments. The NVIDIA GLSL compiler (and others) reject any
/// non-ASCII byte and surface it as a misleading "unexpected $end at token &lt;EOF&gt;"
/// error with no line number. Common culprits pasted in by editors/AI tools:
/// em-dash (—, U+2014), en-dash (–), curly quotes (“ ” ‘ ’), ellipsis (…),
/// non-breaking space (U+00A0). Use plain hyphens and straight ASCII quotes.
/// Do NOT remove this note, even when cleaning up unrelated debug code.
/// </remarks>
public class GlShaderProgram : IDisposable
{
    public int Handle { get; private set; }

    private readonly Dictionary<string, int> _uniformLocations = new();
    private bool _disposed;

    public GlShaderProgram(string vertexSource, string fragmentSource)
    {
        int vertexShader = CompileShader(ShaderType.VertexShader, vertexSource);
        int fragmentShader = CompileShader(ShaderType.FragmentShader, fragmentSource);

        Handle = GL.CreateProgram();
        GL.AttachShader(Handle, vertexShader);
        GL.AttachShader(Handle, fragmentShader);
        GL.LinkProgram(Handle);

        GL.GetProgram(Handle, GetProgramParameterName.LinkStatus, out int success);
        if (success == 0)
        {
            string log = GL.GetProgramInfoLog(Handle);
            throw new Exception("Shader program link failed: " + log);
        }

        GL.DetachShader(Handle, vertexShader);
        GL.DetachShader(Handle, fragmentShader);
        GL.DeleteShader(vertexShader);
        GL.DeleteShader(fragmentShader);
    }

    public void Use()
    {
        // Uniform setters rely on the program being bound; track the current program so
        // Set* on alternating programs (per-mesh shader vs MDI variant) rebinds only when
        // needed instead of trusting the caller to have used the right one last.
        if (_currentProgram != Handle)
        {
            GL.UseProgram(Handle);
            _currentProgram = Handle;
        }
    }

    /// <summary>Clears the current-program tracker (new context or program teardown).</summary>
    public static void ResetCurrentProgram() => _currentProgram = 0;
    private static int _currentProgram;

    public int GetUniformLocation(string name)
    {
        if (_uniformLocations.TryGetValue(name, out int loc))
            return loc;
        loc = GL.GetUniformLocation(Handle, name);
        _uniformLocations[name] = loc;
        return loc;
    }

    // Per-location last-set values. GL uniform state lives on the program object, so the
    // cache stays valid across Use() calls; a redundant glUniform* is skipped when the
    // value did not change. Keyed by location (not name) so the per-draw hot path avoids
    // the name dictionary entirely. Scalar int/float caches are separate because
    // GL.Uniform1 dispatches on the CLR type (Uniform1i vs Uniform1f).
    private readonly Dictionary<int, int> _lastInt = new();
    private readonly Dictionary<int, float> _lastFloat = new();
    private readonly Dictionary<int, (float, float)> _lastV2 = new();
    private readonly Dictionary<int, (float, float, float)> _lastV3 = new();
    private readonly Dictionary<int, (float, float, float, float)> _lastV4 = new();
    private readonly Dictionary<int, OpenTK.Mathematics.Matrix4> _lastM4 = new();
    private readonly Dictionary<int, OpenTK.Mathematics.Matrix3> _lastM3 = new();

    /// <summary>Drops the cached uniform values so the next set of every uniform is
    /// pushed. Needed after anything outside these setters may have touched the
    /// program's uniforms (there is none today; kept as a safety valve).</summary>
    public void InvalidateUniformCache()
    {
        _lastInt.Clear();
        _lastFloat.Clear();
        _lastV2.Clear();
        _lastV3.Clear();
        _lastV4.Clear();
        _lastM4.Clear();
        _lastM3.Clear();
    }

    public void SetBool(string name, bool value) => SetInt(name, value ? 1 : 0);

    public void SetInt(string name, int value)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastInt.TryGetValue(loc, out int last) && last == value) return;
        GL.Uniform1(loc, value);
        _lastInt[loc] = value;
    }

    public void SetFloat(string name, float value)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastFloat.TryGetValue(loc, out float last) && last == value) return;
        GL.Uniform1(loc, value);
        _lastFloat[loc] = value;
    }

    public void SetVector2(string name, float x, float y)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastV2.TryGetValue(loc, out var last) && last == (x, y)) return;
        GL.Uniform2(loc, x, y);
        _lastV2[loc] = (x, y);
    }

    public void SetVector3(string name, float x, float y, float z)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastV3.TryGetValue(loc, out var last) && last == (x, y, z)) return;
        GL.Uniform3(loc, x, y, z);
        _lastV3[loc] = (x, y, z);
    }

    public void SetVector4(string name, float x, float y, float z, float w)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastV4.TryGetValue(loc, out var last) && last == (x, y, z, w)) return;
        GL.Uniform4(loc, x, y, z, w);
        _lastV4[loc] = (x, y, z, w);
    }

    /// <summary>Convenience overload for the section-clip plane, which the renderer
    /// carries as a <see cref="OpenTK.Mathematics.Vector4"/> of (normal.xyz, -distance).</summary>
    public void SetVector4(string name, OpenTK.Mathematics.Vector4 v) =>
        SetVector4(name, v.X, v.Y, v.Z, v.W);

    public void SetMatrix4(string name, ref OpenTK.Mathematics.Matrix4 matrix)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastM4.TryGetValue(loc, out var last) && last == matrix) return;
        GL.UniformMatrix4(loc, false, ref matrix);
        _lastM4[loc] = matrix;
    }

    public void SetMatrix3(string name, ref OpenTK.Mathematics.Matrix3 matrix)
    {
        Use();
        int loc = GetUniformLocation(name);
        if (_lastM3.TryGetValue(loc, out var last) && last == matrix) return;
        GL.UniformMatrix3(loc, false, ref matrix);
        _lastM3[loc] = matrix;
    }

    private static int CompileShader(ShaderType type, string source)
    {
        int shader = GL.CreateShader(type);
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);

        GL.GetShader(shader, ShaderParameter.CompileStatus, out int success);
        if (success == 0)
        {
            string log = GL.GetShaderInfoLog(shader);
            throw new Exception($"{type} compilation failed: {log}");
        }

        return shader;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            GL.DeleteProgram(Handle);
            _disposed = true;
        }
    }

    /// <summary>
    /// Loads a vertex+fragment shader program by file name (e.g. "basic.vert",
    /// "basic.frag"). Source is read via <see cref="ModuleResourceLocator.ReadShaderSource"/>,
    /// which prefers an on-disk copy under <paramref name="shaderDirectory"/> and
    /// falls back to the copy embedded in this assembly.
    /// </summary>
    public static GlShaderProgram Load(string? shaderDirectory, string vertFileName, string fragFileName)
    {
        string vertSrc = ModuleResourceLocator.ReadShaderSource(shaderDirectory, vertFileName);
        string fragSrc = ModuleResourceLocator.ReadShaderSource(shaderDirectory, fragFileName);
        return new GlShaderProgram(vertSrc, fragSrc);
    }

    /// <summary>
    /// As <see cref="Load"/>, with the sources' leading <c>#version</c> line replaced by
    /// <paramref name="version"/> and <paramref name="defines"/> (one "#define/#extension"
    /// per line, newline-terminated) injected after it — a variant of the same shader
    /// (e.g. the MDI path's build of basic.vert, which needs #version 460 for
    /// gl_DrawID/gl_BaseInstance where the 3.3 original compiles without them).
    /// </summary>
    public static GlShaderProgram LoadWithDefines(string? shaderDirectory, string vertFileName,
        string fragFileName, string version, string defines)
    {
        string vertSrc = ReplaceVersion(ModuleResourceLocator.ReadShaderSource(shaderDirectory, vertFileName), version, defines);
        string fragSrc = ReplaceVersion(ModuleResourceLocator.ReadShaderSource(shaderDirectory, fragFileName), version, defines);
        return new GlShaderProgram(vertSrc, fragSrc);
    }

    private static string ReplaceVersion(string source, string version, string defines)
    {
        int nl = source.IndexOf('\n');
        if (nl < 0 || !source.StartsWith("#version", StringComparison.Ordinal)) return version + "\n" + defines + source;
        return version + "\n" + defines + source[(nl + 1)..];
    }
}
