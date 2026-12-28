#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// One 2D texture and no combiner program, with depth export.
#define KELVIN_SAMPLED_ONLY
#define KELVIN_PLAIN
#define KELVIN_DIRECT
#include "KelvinFragment.glsl"
