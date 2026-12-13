#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
// Decoded/attachment images only: no software texture sampler.
#define KELVIN_SAMPLED_ONLY
#include "KelvinFragment.glsl"
