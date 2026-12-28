#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// 2D textures and a formula instead of the combiner program, with depth export.
#define KELVIN_SAMPLED_ONLY
#define KELVIN_SHORT
#include "KelvinFragment.glsl"
