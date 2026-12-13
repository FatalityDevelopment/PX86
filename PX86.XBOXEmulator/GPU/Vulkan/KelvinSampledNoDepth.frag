#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// Decoded/attachment images only, no depth export: early depth test.
#define KELVIN_SAMPLED_ONLY
#define KELVIN_NO_DEPTH_EXPORT
#include "KelvinFragment.glsl"
