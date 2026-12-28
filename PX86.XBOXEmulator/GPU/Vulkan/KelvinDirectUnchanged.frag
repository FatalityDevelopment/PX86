#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// One 2D texture and no combiner program, may discard: depth declared unchanged.
#define KELVIN_SAMPLED_ONLY
#define KELVIN_PLAIN
#define KELVIN_DIRECT
#define KELVIN_DEPTH_UNCHANGED
layout(depth_unchanged) out float gl_FragDepth;
#include "KelvinFragment.glsl"
