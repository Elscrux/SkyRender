using System;
using Avalonia.Input;
using ImGuiNET;
using OpenTK.Graphics.OpenGL4;

namespace SkyRender.CellDemo.Avalonia;

/// <summary>
/// Dear ImGui's OpenGL 3 backend for the demo's viewport: renders ImGui's draw data into the
/// same context the scene draws in (after the scene, before the present), and feeds the
/// control's input events into ImGui's IO. The landscape tool's window lives here — the tool
/// state itself stays on the viewport session, which this renderer's host reads and writes
/// directly (both run on the GL thread, so the settings need no marshalling).
///
/// <para>Units: display size and mouse positions are DIPs (the control's bounds), and
/// <see cref="NewFrame"/>'s framebuffer scale is the render scaling — ImGui's standard
/// high-DPI pattern, so the font rasterizes at the display's density.</para>
/// </summary>
public sealed class ImGuiRenderer : IDisposable
{
    private int _vao, _vbo, _ebo, _program, _fontTexture;
    private int _projLocation, _textureLocation;
    private bool _initialized;
    private float _width, _height;

    /// <summary>True when the pointer is over an ImGui window (or one is being dragged):
    /// the control must not forward the event to the viewport's input sink.</summary>
    public bool WantCaptureMouse => ImGui.GetIO().WantCaptureMouse;

    /// <summary>True when ImGui wants the keyboard (a text field has focus): the control
    /// must not forward keys to the viewport's input sink.</summary>
    public bool WantCaptureKeyboard => ImGui.GetIO().WantCaptureKeyboard;

    public void Init()
    {
        if (_initialized) return;
        _initialized = true;

        ImGui.CreateContext();
        var io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasVtxOffset;

        // The font atlas: build the pixels, upload as an RGBA texture.
        io.Fonts.AddFontDefault();
        io.Fonts.GetTexDataAsRGBA32(out IntPtr pixels, out int w, out int h, out _);
        _fontTexture = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _fontTexture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba, w, h, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, pixels);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        io.Fonts.SetTexID((IntPtr)_fontTexture);
        io.Fonts.ClearTexData();

        _program = GL.CreateProgram();
        int vs = Compile(ShaderType.VertexShader, """
            #version 330
            uniform mat4 ProjMtx;
            in vec2 Position;
            in vec2 UV;
            in vec4 Color;
            out vec2 Frag_UV;
            out vec4 Frag_Color;
            void main() { Frag_UV = UV; Frag_Color = Color; gl_Position = ProjMtx * vec4(Position, 0, 1); }
            """);
        int fs = Compile(ShaderType.FragmentShader, """
            #version 330
            uniform sampler2D Texture;
            in vec2 Frag_UV;
            in vec4 Frag_Color;
            out vec4 Out_Color;
            void main() { Out_Color = Frag_Color * texture(Texture, Frag_UV); }
            """);
        GL.AttachShader(_program, vs);
        GL.AttachShader(_program, fs);
        GL.LinkProgram(_program);
        GL.GetProgram(_program, GetProgramParameterName.LinkStatus, out int linked);
        if (linked == 0) throw new InvalidOperationException("ImGui shader link failed: " + GL.GetProgramInfoLog(_program));
        GL.DetachShader(_program, vs);
        GL.DetachShader(_program, fs);
        GL.DeleteShader(vs);
        GL.DeleteShader(fs);
        _projLocation = GL.GetUniformLocation(_program, "ProjMtx");
        _textureLocation = GL.GetUniformLocation(_program, "Texture");

        _vao = GL.GenVertexArray();
        _vbo = GL.GenBuffer();
        _ebo = GL.GenBuffer();
        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _ebo);
        // ImDrawVert: pos (2f), uv (2f), colour (4 × ubyte) — 20 bytes.
        int stride = 20;
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, 8);
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 4, VertexAttribPointerType.UnsignedByte, true, stride, 16);
        GL.BindVertexArray(0);
    }

    private static int Compile(ShaderType type, string source)
    {
        int shader = GL.CreateShader(type);
        GL.ShaderSource(shader, source);
        GL.CompileShader(shader);
        GL.GetShader(shader, ShaderParameter.CompileStatus, out int ok);
        if (ok == 0) throw new InvalidOperationException($"ImGui {type} compile failed: " + GL.GetShaderInfoLog(shader));
        return shader;
    }

    /// <summary>Begins a frame: display size (DIPs), delta time and the framebuffer scale
    /// (the render scaling — fonts rasterize at the display's density).</summary>
    public void NewFrame(float deltaTime, float widthDips, float heightDips, float framebufferScale)
    {
        _width = widthDips;
        _height = heightDips;
        var io = ImGui.GetIO();
        io.DisplaySize = new System.Numerics.Vector2(widthDips, heightDips);
        io.DisplayFramebufferScale = new System.Numerics.Vector2(framebufferScale, framebufferScale);
        io.DeltaTime = deltaTime > 0 ? deltaTime : 1f / 60f;
        ImGui.NewFrame();
    }

    /// <summary>Ends the frame and draws it. Call with the scene's framebuffer bound, after
    /// the scene. Saves the GL state it changes and restores it before returning: the
    /// scene's render arms depth test, cull face and blend once at init and relies on them
    /// staying set across frames, so a leaked disable here would render every later frame
    /// without depth testing (water and overlays drawing over everything).</summary>
    public void Render()
    {
        ImGui.Render();
        var data = ImGui.GetDrawData();
        if (data.CmdListsCount == 0) return;

        bool blendWas = GL.IsEnabled(EnableCap.Blend);
        GL.GetInteger(GetPName.BlendSrcRgb, out int blendSrcWas);
        GL.GetInteger(GetPName.BlendDstRgb, out int blendDstWas);
        bool depthWas = GL.IsEnabled(EnableCap.DepthTest);
        bool cullWas = GL.IsEnabled(EnableCap.CullFace);
        bool scissorWas = GL.IsEnabled(EnableCap.ScissorTest);

        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.CullFace);
        GL.Enable(EnableCap.ScissorTest);

        float fbWidth = _width * data.FramebufferScale.X;
        float fbHeight = _height * data.FramebufferScale.Y;
        GL.UseProgram(_program);
        var proj = System.Numerics.Matrix4x4.CreateOrthographicOffCenter(0f, fbWidth, fbHeight, 0f, -1f, 1f);
        GL.UniformMatrix4(_projLocation, 1, false, ref proj.M11);
        GL.Uniform1(_textureLocation, 0);
        GL.ActiveTexture(TextureUnit.Texture0);
        GL.BindVertexArray(_vao);

        for (int n = 0; n < data.CmdListsCount; n++)
        {
            var cl = data.CmdLists[n];
            int vertexBytes = cl.VtxBuffer.Size * 20;
            GL.NamedBufferData(_vbo, vertexBytes, cl.VtxBuffer.Data, BufferUsageHint.StreamDraw);
            int indexBytes = cl.IdxBuffer.Size * sizeof(ushort);
            GL.NamedBufferData(_ebo, indexBytes, cl.IdxBuffer.Data, BufferUsageHint.StreamDraw);

            for (int i = 0; i < cl.CmdBuffer.Size; i++)
            {
                var cmd = cl.CmdBuffer[i];
                if (cmd.UserCallback != IntPtr.Zero) continue;
                GL.BindTexture(TextureTarget.Texture2D, (int)cmd.GetTexID());
                // ImGui's clip rect is top-left origin in framebuffer pixels; GL's scissor is
                // bottom-left, so flip Y.
                float x = cmd.ClipRect.X, y = fbHeight - cmd.ClipRect.W;
                float w = cmd.ClipRect.Z - cmd.ClipRect.X, h = cmd.ClipRect.W - cmd.ClipRect.Y;
                GL.Scissor((int)x, (int)y, (int)w, (int)h);
                GL.DrawElementsBaseVertex(PrimitiveType.Triangles, (int)cmd.ElemCount,
                    DrawElementsType.UnsignedShort, (IntPtr)(cmd.IdxOffset * sizeof(ushort)),
                    (int)cmd.VtxOffset);
            }
        }

        GL.BindVertexArray(0);
        GL.UseProgram(0);

        // Hand the state back exactly as the scene left it.
        if (scissorWas) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
        if (depthWas) GL.Enable(EnableCap.DepthTest);
        if (cullWas) GL.Enable(EnableCap.CullFace);
        if (blendWas)
            GL.BlendFunc((BlendingFactor)blendSrcWas, (BlendingFactor)blendDstWas);
        else
            GL.Disable(EnableCap.Blend);
    }

    // ---- input: the control forwards its events here before the session's sink ----

    public void PointerMove(float xDips, float yDips) =>
        ImGui.GetIO().AddMousePosEvent(xDips, yDips);

    public void MouseButton(bool left, bool middle, bool right, bool down)
    {
        var io = ImGui.GetIO();
        io.AddMouseButtonEvent(0, left && down);
        io.AddMouseButtonEvent(1, right && down);
        io.AddMouseButtonEvent(2, middle && down);
    }

    public void Wheel(float deltaX, float deltaY) => ImGui.GetIO().AddMouseWheelEvent(deltaX, deltaY);

    public void ForwardKey(Key key, bool down)
    {
        var mapped = Map(key);
        if (mapped is { } k) ImGui.GetIO().AddKeyEvent(k, down);
        // ImGui's InputText draws from character events, not key events: without these the
        // tool window's search box accepts Backspace and Enter but never types a letter.
        // Avalonia marks the key handled while ImGui captures the keyboard, which suppresses
        // its TextInput event, so the character is derived from the key here. Only key-down
        // inserts (key-up would double every character under OS key repeat).
        if (!down || !ImGui.GetIO().WantCaptureKeyboard) return;
        if (Character(key) is { } ch) ImGui.GetIO().AddInputCharacter(ch);
    }

    /// <summary>A typed character, for ImGui's InputText fields (the tool window's search
    /// box).</summary>
    public void ForwardCharacter(char ch) => ImGui.GetIO().AddInputCharacter(ch);

    private static char? Character(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            var lower = (char)('a' + (key - Key.A));
            return ImGui.GetIO().KeyShift ? char.ToUpperInvariant(lower) : lower;
        }
        if (key is >= Key.D0 and <= Key.D9)
            return (char)('0' + (key - Key.D0));
        return key switch
        {
            Key.Space => ' ',
            Key.OemComma => ',',
            Key.OemMinus => '-',
            Key.OemPeriod => '.',
            Key.OemSemicolon => ';',
            Key.OemPlus => '+',
            Key.OemOpenBrackets => '[',
            Key.OemCloseBrackets => ']',
            Key.OemBackslash => '\\',
            Key.OemTilde => '`',
            Key.OemQuotes => '\'',
            Key.OemQuestion => '/',
            _ => null,
        };
    }

    private static ImGuiKey? Map(Key key) => key switch
    {
        Key.Tab => ImGuiKey.Tab,
        Key.Left => ImGuiKey.LeftArrow,
        Key.Right => ImGuiKey.RightArrow,
        Key.Up => ImGuiKey.UpArrow,
        Key.Down => ImGuiKey.DownArrow,
        Key.PageUp => ImGuiKey.PageUp,
        Key.PageDown => ImGuiKey.PageDown,
        Key.Home => ImGuiKey.Home,
        Key.End => ImGuiKey.End,
        Key.Insert => ImGuiKey.Insert,
        Key.Delete => ImGuiKey.Delete,
        Key.Back => ImGuiKey.Backspace,
        Key.Space => ImGuiKey.Space,
        Key.Enter => ImGuiKey.Enter,
        Key.Escape => ImGuiKey.Escape,
        Key.OemComma => ImGuiKey.Comma,
        Key.OemMinus => ImGuiKey.Minus,
        Key.OemPeriod => ImGuiKey.Period,
        Key.OemSemicolon => ImGuiKey.Semicolon,
        Key.OemPlus => ImGuiKey.Equal,
        Key.OemOpenBrackets => ImGuiKey.LeftBracket,
        Key.OemCloseBrackets => ImGuiKey.RightBracket,
        Key.OemBackslash => ImGuiKey.Backslash,
        Key.LeftCtrl => ImGuiKey.LeftCtrl,
        Key.RightCtrl => ImGuiKey.RightCtrl,
        Key.LeftShift => ImGuiKey.LeftShift,
        Key.RightShift => ImGuiKey.RightShift,
        Key.LeftAlt => ImGuiKey.LeftAlt,
        Key.RightAlt => ImGuiKey.RightAlt,
        Key.D0 => ImGuiKey._0,
        Key.D1 => ImGuiKey._1,
        Key.D2 => ImGuiKey._2,
        Key.D3 => ImGuiKey._3,
        Key.D4 => ImGuiKey._4,
        Key.D5 => ImGuiKey._5,
        Key.D6 => ImGuiKey._6,
        Key.D7 => ImGuiKey._7,
        Key.D8 => ImGuiKey._8,
        Key.D9 => ImGuiKey._9,
        Key.A => ImGuiKey.A,
        Key.B => ImGuiKey.B,
        Key.C => ImGuiKey.C,
        Key.D => ImGuiKey.D,
        Key.E => ImGuiKey.E,
        Key.F => ImGuiKey.F,
        Key.G => ImGuiKey.G,
        Key.H => ImGuiKey.H,
        Key.I => ImGuiKey.I,
        Key.J => ImGuiKey.J,
        Key.K => ImGuiKey.K,
        Key.L => ImGuiKey.L,
        Key.M => ImGuiKey.M,
        Key.N => ImGuiKey.N,
        Key.O => ImGuiKey.O,
        Key.P => ImGuiKey.P,
        Key.Q => ImGuiKey.Q,
        Key.R => ImGuiKey.R,
        Key.S => ImGuiKey.S,
        Key.T => ImGuiKey.T,
        Key.U => ImGuiKey.U,
        Key.V => ImGuiKey.V,
        Key.W => ImGuiKey.W,
        Key.X => ImGuiKey.X,
        Key.Y => ImGuiKey.Y,
        Key.Z => ImGuiKey.Z,
        Key.F1 => ImGuiKey.F1,
        Key.F2 => ImGuiKey.F2,
        Key.F3 => ImGuiKey.F3,
        Key.F4 => ImGuiKey.F4,
        Key.F5 => ImGuiKey.F5,
        Key.F6 => ImGuiKey.F6,
        Key.F7 => ImGuiKey.F7,
        Key.F8 => ImGuiKey.F8,
        Key.F9 => ImGuiKey.F9,
        Key.F10 => ImGuiKey.F10,
        Key.F11 => ImGuiKey.F11,
        Key.F12 => ImGuiKey.F12,
        _ => null,
    };

    public void Dispose()
    {
        if (!_initialized) return;
        _initialized = false;
        GL.DeleteBuffer(_vbo);
        GL.DeleteBuffer(_ebo);
        GL.DeleteVertexArray(_vao);
        GL.DeleteProgram(_program);
        GL.DeleteTexture(_fontTexture);
        ImGui.DestroyContext();
    }
}
