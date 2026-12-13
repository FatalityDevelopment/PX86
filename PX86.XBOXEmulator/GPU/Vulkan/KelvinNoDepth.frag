#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// Full Kelvin pixel shader, no depth export: early depth test.
#define KELVIN_NO_DEPTH_EXPORT
#include "KelvinFragment.glsl"
