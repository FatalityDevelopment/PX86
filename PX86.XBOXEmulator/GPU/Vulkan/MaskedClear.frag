#version 450
// Channel-masked clear of a scaled color attachment: the pipeline's color write
// mask keeps the channels the guest clear does not write.
layout(push_constant, std430) uniform Clear { vec4 color; } pc;
layout(location = 0) out vec4 outColor;
void main() { outColor = pc.color; }
