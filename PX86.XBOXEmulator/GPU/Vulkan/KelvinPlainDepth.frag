#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// The common texture modes only, with depth export.
#define KELVIN_SAMPLED_ONLY
#define KELVIN_PLAIN
#include "KelvinFragment.glsl"
