// Minimal C wrapper around Rubber Band's RubberBandLiveShifter (mono) so it can be called from C# via P/Invoke.
// Rubber Band Library: Copyright 2007-2024 Particular Programs Ltd., GPL v2+ (see README.md in this folder).
#include "rubberband/RubberBandLiveShifter.h"

using namespace RubberBand;

#define RBL_EXPORT extern "C" __declspec(dllexport)

RBL_EXPORT void *rbl_create(int sampleRate, int channels, int options)
{
    try { return new RubberBandLiveShifter((size_t)sampleRate, (size_t)channels, options); }
    catch (...) { return nullptr; }
}

RBL_EXPORT void rbl_destroy(void *p) { delete static_cast<RubberBandLiveShifter *>(p); }
RBL_EXPORT void rbl_reset(void *p) { static_cast<RubberBandLiveShifter *>(p)->reset(); }
RBL_EXPORT void rbl_set_pitch(void *p, double scale) { static_cast<RubberBandLiveShifter *>(p)->setPitchScale(scale); }
RBL_EXPORT void rbl_set_formant(void *p, double scale) { static_cast<RubberBandLiveShifter *>(p)->setFormantScale(scale); }
RBL_EXPORT int rbl_block_size(void *p) { return (int)static_cast<RubberBandLiveShifter *>(p)->getBlockSize(); }
RBL_EXPORT int rbl_start_delay(void *p) { return (int)static_cast<RubberBandLiveShifter *>(p)->getStartDelay(); }

// Processes exactly rbl_block_size() mono frames. `in` and `out` must not overlap.
RBL_EXPORT void rbl_shift_mono(void *p, const float *in, float *out)
{
    const float *ip[1] = { in };
    float *op[1] = { out };
    static_cast<RubberBandLiveShifter *>(p)->shift(ip, op);
}
