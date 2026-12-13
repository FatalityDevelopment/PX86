#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// Full Kelvin pixel shader for draws that may discard: depth declared unchanged.
#define KELVIN_DEPTH_UNCHANGED
layout(depth_unchanged) out float gl_FragDepth;
#include "KelvinFragment.glsl"
