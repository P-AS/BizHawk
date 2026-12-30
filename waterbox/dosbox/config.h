#pragma once

#include "dosbox-x/config.h"

#if defined(__aarch64__) || defined(_M_ARM64)
#undef C_DYNAMIC_X86
#define C_DYNAMIC_X86 0

#undef C_FPU_X86
#define C_FPU_X86 0

#undef C_HAVE_LINUX_KVM
#define C_HAVE_LINUX_KVM 0

#undef C_TARGETCPU
#define C_TARGETCPU ARMV8LE
#endif
