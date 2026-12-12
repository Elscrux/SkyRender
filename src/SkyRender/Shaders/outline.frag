#version 330 core

// Outline pass. Flat color; the rim's visibility comes from the stencil test
// (the hull only paints where the mesh's own surface did not mark the stencil).
//
// ASCII-only (see GlShaderProgram class remarks for why).

out vec4 FragColor;

uniform vec3 u_color;

void main()
{
    FragColor = vec4(u_color, 1.0);
}
