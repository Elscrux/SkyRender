#version 330 core

// Outline composite: lays the outline pass's color buffer (the painted rim over
// transparent black) over the scene with plain alpha blending. The rim was
// rendered into a linear (non-sRGB) buffer, so the value sampled here is linear
// and the framebuffer's sRGB encode (active on the host target) applies on the
// final write, exactly as if the rim had been drawn there directly.
//
// ASCII-only (see GlShaderProgram class remarks for why).

in vec2 v_uv;

out vec4 FragColor;

uniform sampler2D u_outline;

void main()
{
    FragColor = texture(u_outline, v_uv);
}
