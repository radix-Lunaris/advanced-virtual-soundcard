// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include "asio.h"
namespace auralis {
struct SampleFormat { int bytes = 0, bits = 0; bool floating = false, bigEndian = false; };
inline SampleFormat Describe(ASIOSampleType type) {
    switch(type) {
    case ASIOSTInt16MSB: return {2,16,false,true}; case ASIOSTInt16LSB: return {2,16,false,false};
    case ASIOSTInt24MSB: return {3,24,false,true}; case ASIOSTInt24LSB: return {3,24,false,false};
    case ASIOSTInt32MSB: return {4,32,false,true}; case ASIOSTInt32LSB: return {4,32,false,false};
    case ASIOSTFloat32MSB: return {4,32,true,true}; case ASIOSTFloat32LSB: return {4,32,true,false};
    case ASIOSTFloat64MSB: return {8,64,true,true}; case ASIOSTFloat64LSB: return {8,64,true,false};
    case ASIOSTInt32MSB16: return {4,16,false,true}; case ASIOSTInt32LSB16: return {4,16,false,false};
    case ASIOSTInt32MSB18: return {4,18,false,true}; case ASIOSTInt32LSB18: return {4,18,false,false};
    case ASIOSTInt32MSB20: return {4,20,false,true}; case ASIOSTInt32LSB20: return {4,20,false,false};
    case ASIOSTInt32MSB24: return {4,24,false,true}; case ASIOSTInt32LSB24: return {4,24,false,false};
    default: return {};
    }
}
inline uint64_t ReadWord(const uint8_t* p, SampleFormat f) {
    uint64_t v=0; for(int i=0;i<f.bytes;++i) v |= uint64_t(p[i]) << ((f.bigEndian ? f.bytes-1-i:i)*8); return v;
}
inline void WriteWord(uint8_t* p, SampleFormat f,uint64_t v) {
    for(int i=0;i<f.bytes;++i) p[i]=uint8_t(v >> ((f.bigEndian ? f.bytes-1-i:i)*8));
}
inline float DecodeSample(const void* buffer, uint32_t frame, SampleFormat f) {
    const uint8_t* p=static_cast<const uint8_t*>(buffer)+uint64_t(frame)*f.bytes; uint64_t word=ReadWord(p,f);
    if(f.floating) {
        if(f.bytes==4) {uint32_t w=uint32_t(word);float v;std::memcpy(&v,&w,4);return std::isfinite(v)?v:0.f;}
        double v;std::memcpy(&v,&word,8);float converted=float(v);return std::isfinite(converted)?converted:0.f;
    }
    uint64_t mask=(uint64_t(1)<<f.bits)-1; word &= mask;
    int64_t signedValue=(word & (uint64_t(1)<<(f.bits-1))) ? int64_t(word|~mask):int64_t(word);
    return float(double(signedValue)/double(uint64_t(1)<<(f.bits-1)));
}
inline void EncodeSample(void* buffer,uint32_t frame,SampleFormat f,float sample) {
    if(!std::isfinite(sample)) sample=0.f;
    uint8_t* p=static_cast<uint8_t*>(buffer)+uint64_t(frame)*f.bytes;
    if(f.floating) {
        if(f.bytes==4) {uint32_t word;std::memcpy(&word,&sample,4);WriteWord(p,f,word);}
        else {double value=sample;uint64_t word;std::memcpy(&word,&value,8);WriteWord(p,f,word);} return;
    }
    double scale=double(uint64_t(1)<<(f.bits-1)); double clipped=std::clamp(double(sample),-1.,1.-1./scale);
    int64_t value=int64_t(std::llround(clipped*scale)); WriteWord(p,f,uint64_t(value));
}
}
