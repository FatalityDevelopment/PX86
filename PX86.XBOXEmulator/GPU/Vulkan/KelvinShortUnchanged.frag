#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// 2D textures and a formula instead of the combiner program, may discard: depth declared unchanged.
#define KELVIN_SAMPLED_ONLY
#define KELVIN_SHORT
#define KELVIN_DEPTH_UNCHANGED
layout(depth_unchanged) out float gl_FragDepth;
#include "KelvinFragment.glsl"
