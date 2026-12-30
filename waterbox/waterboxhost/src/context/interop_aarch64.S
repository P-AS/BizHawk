// Cross-OS AArch64 interop area for WaterboxHost (Linux, macOS, Windows ARM64).
// Mapped RX at ORG = 0x35f00000000.
//
// Fixed offsets (matching context/mod.rs):
//   0x080  guest_syscall      guest calls with blr; nr in x8, args in x0-x5
//   0x100  call_guest_simple  host C: (entry_point: x0, context: x1)
//   0x200  call_guest_impl    thunks enter here: x9 = context, x10 = entry, args in x0-x7
//   0x300  extcall thunks     64 slots x 16 bytes (0x300..0x700)
//   0x700  extcall_common + helpers
//
// Cross-OS guarantees:
//   - Never touches x18 (Windows TEB / macOS platform register).
//   - Never touches tpidr_el0 (macOS overwrites it on context switch).
//   - Active Context* lives at INTEROP_SLOT = 0x35f00010000 (RW page).
//   - Guest thread pointer lives at TP_SLOT = 0x36ef0000000 (RW page, 256 MiB below 0x36f00000000).
//   - On Windows (#ifdef _WIN32), widens TEB StackBase/StackLimit ([x18+8]/[x18+16]) while in guest.

.section .text

.equ CTX_THREAD_AREA,      0x00
.equ CTX_HOST_RSP,         0x08
.equ CTX_GUEST_RSP,        0x10
.equ CTX_HOST_RSP_ALT,     0x18
.equ CTX_GUEST_RSP_ALT,    0x20
.equ CTX_DISPATCH_SYSCALL, 0x28
.equ CTX_HOST_PTR,         0x30
.equ CTX_EXTCALL_SLOTS,    0x38

.macro load_interop_slot reg
	movz \reg, #0x0001, lsl #16
	movk \reg, #0x035f, lsl #32
.endm

.macro load_tp_slot reg
	movz \reg, #0xf000, lsl #16
	movk \reg, #0x036e, lsl #32
.endm

.macro sync_tp_from_ctx ctxreg, tmpreg1, tmpreg2
	ldr \tmpreg1, [\ctxreg, #CTX_THREAD_AREA]
	load_tp_slot \tmpreg2
	str \tmpreg1, [\tmpreg2]
.endm

start:
	.space 0x80 - (. - start)

// ---- 0x080: guest_syscall ----
.global guest_syscall
guest_syscall:
	stp x29, x30, [sp, #-16]!

	load_interop_slot x17
	ldr x16, [x17]                  // x16 = Context*
	str xzr, [x17]                  // clear active Context* while in host

	mov x17, sp
	str x17, [x16, #CTX_GUEST_RSP]  // save guest SP
	ldr x17, [x16, #CTX_HOST_RSP]
	mov sp, x17                     // switch to host SP

	str x16, [sp, #-16]!            // save Context* on host stack

	// dispatch_syscall(x0..x5, x6 = nr, x7 = host_ptr)
	mov x6, x8
	ldr x7, [x16, #CTX_HOST_PTR]
	ldr x17, [x16, #CTX_DISPATCH_SYSCALL]
	blr x17

	ldr x16, [sp], #16              // restore Context*

	sync_tp_from_ctx x16, x17, x15  // publish (possibly updated) thread_area to TP_SLOT

	load_interop_slot x17
	str x16, [x17]                  // restore active Context*

	ldr x17, [x16, #CTX_GUEST_RSP]  // restore (possibly thread-switched) guest SP
	mov sp, x17

	ldp x29, x30, [sp], #16
	b return_zeroed

	.space 0x100 - (. - start)

// ---- 0x100: call_guest_simple(entry_point: x0, context: x1) ----
.global call_guest_simple
call_guest_simple:
	mov x10, x0
	mov x9, x1
	b call_guest_impl

	.space 0x200 - (. - start)

// ---- 0x200: call_guest_impl (x9 = Context*, x10 = guest entry, x0-x7 = args) ----
.global call_guest_impl
call_guest_impl:
	// Handle reentrancy (host called back into guest from an extcall/syscall)
	ldr x11, [x9, #CTX_HOST_RSP]
	cbz x11, 1f
	ldr x12, [x9, #CTX_HOST_RSP_ALT]
	cbz x12, 0f
	brk #0                          // both host stacks exhausted
0:
	str x11, [x9, #CTX_HOST_RSP_ALT]
	ldr x11, [x9, #CTX_GUEST_RSP]
	ldr x12, [x9, #CTX_GUEST_RSP_ALT]
	str x12, [x9, #CTX_GUEST_RSP]
	str x11, [x9, #CTX_GUEST_RSP_ALT]
1:
	// Save host frame + callee-saved registers (x19..x30, d8..d15, plus optional Windows TEB bounds)
	sub sp, sp, #176
	stp x29, x30, [sp, #0]
	bl save_host_callee_regs

	// Publish guest thread pointer and active Context*
	sync_tp_from_ctx x9, x11, x12
	load_interop_slot x11
	str x9, [x11]

	// Save host SP and switch to guest SP
	mov x11, sp
	str x11, [x9, #CTX_HOST_RSP]
	ldr x11, [x9, #CTX_GUEST_RSP]
	mov sp, x11

	// Zero non-argument registers so no host pointers leak into guest savestates
	bl zero_guest_entry_regs

	// Enter guest function
	blr x10

	// Return from guest (x0 holds return value)
	load_interop_slot x17
	ldr x16, [x17]
	str xzr, [x17]

	mov x17, sp
	str x17, [x16, #CTX_GUEST_RSP]
	ldr x17, [x16, #CTX_HOST_RSP]
	mov sp, x17
	str xzr, [x16, #CTX_HOST_RSP]

	// Restore outer reentrancy frame if any
	ldr x17, [x16, #CTX_HOST_RSP_ALT]
	cbz x17, 2f
	str x17, [x16, #CTX_HOST_RSP]
	str xzr, [x16, #CTX_HOST_RSP_ALT]
	ldr x17, [x16, #CTX_GUEST_RSP_ALT]
	ldr x15, [x16, #CTX_GUEST_RSP]
	str x17, [x16, #CTX_GUEST_RSP]
	str x15, [x16, #CTX_GUEST_RSP_ALT]
2:
	bl restore_host_callee_regs
	ldp x29, x30, [sp, #0]
	add sp, sp, #176
	ret

	.space 0x300 - (. - start)

// ---- 0x300: 64 extcall thunks (16 bytes each -> 0x300..0x700) ----
.macro guest_extcall_thunk slot
	mov x9, #\slot
	b extcall_common
	nop
	nop
.endm

.global guest_extcall_thunks
guest_extcall_thunks:
.set slot_idx, 0
.rept 64
	guest_extcall_thunk slot_idx
	.set slot_idx, slot_idx + 1
.endr

// ---- 0x700: extcall_common and out-of-line helpers ----
	.space 0x700 - (. - start)

extcall_common:
	stp x29, x30, [sp, #-16]!

	load_interop_slot x17
	ldr x16, [x17]
	str xzr, [x17]

	mov x17, sp
	str x17, [x16, #CTX_GUEST_RSP]
	ldr x17, [x16, #CTX_HOST_RSP]
	mov sp, x17

	str x16, [sp, #-16]!

	add x17, x16, #CTX_EXTCALL_SLOTS
	ldr x17, [x17, x9, lsl #3]
	blr x17

	ldr x16, [sp], #16

	sync_tp_from_ctx x16, x17, x15

	load_interop_slot x17
	str x16, [x17]

	ldr x17, [x16, #CTX_GUEST_RSP]
	mov sp, x17

	ldp x29, x30, [sp], #16

return_zeroed:
	mov x1, xzr
	mov x2, xzr
	mov x3, xzr
	mov x4, xzr
	mov x5, xzr
	mov x6, xzr
	mov x7, xzr
	mov x8, xzr
	mov x9, xzr
	mov x10, xzr
	mov x11, xzr
	mov x12, xzr
	mov x13, xzr
	mov x14, xzr
	mov x15, xzr
	mov x16, xzr
	mov x17, xzr
	// Never touch x18!
	movi v0.2d, #0
	movi v1.2d, #0
	movi v2.2d, #0
	movi v3.2d, #0
	movi v4.2d, #0
	movi v5.2d, #0
	movi v6.2d, #0
	movi v7.2d, #0
	// d8-d15 are callee-saved in AAPCS64; zero v16-v31
	movi v16.2d, #0
	movi v17.2d, #0
	movi v18.2d, #0
	movi v19.2d, #0
	movi v20.2d, #0
	movi v21.2d, #0
	movi v22.2d, #0
	movi v23.2d, #0
	movi v24.2d, #0
	movi v25.2d, #0
	movi v26.2d, #0
	movi v27.2d, #0
	movi v28.2d, #0
	movi v29.2d, #0
	movi v30.2d, #0
	movi v31.2d, #0
	ret

save_host_callee_regs:
	stp x19, x20, [sp, #16]
	stp x21, x22, [sp, #32]
	stp x23, x24, [sp, #48]
	stp x25, x26, [sp, #64]
	stp x27, x28, [sp, #80]
	stp d8,  d9,  [sp, #96]
	stp d10, d11, [sp, #112]
	stp d12, d13, [sp, #128]
	stp d14, d15, [sp, #144]
#ifdef _WIN32
	// Widen TEB StackBase/StackLimit ([x18+8], [x18+16]) while running on guest stack
	ldr x11, [x18, #8]
	ldr x12, [x18, #16]
	stp x11, x12, [sp, #160]
	mov x11, #-1
	str x11, [x18, #8]
	str xzr, [x18, #16]
#endif
	ret

restore_host_callee_regs:
#ifdef _WIN32
	ldp x11, x12, [sp, #160]
	str x11, [x18, #8]
	str x12, [x18, #16]
#endif
	ldp d14, d15, [sp, #144]
	ldp d12, d13, [sp, #128]
	ldp d10, d11, [sp, #112]
	ldp d8,  d9,  [sp, #96]
	ldp x27, x28, [sp, #80]
	ldp x25, x26, [sp, #64]
	ldp x23, x24, [sp, #48]
	ldp x21, x22, [sp, #32]
	ldp x19, x20, [sp, #16]
	ret

zero_guest_entry_regs:
	mov x8, xzr
	mov x9, xzr
	mov x11, xzr
	mov x12, xzr
	mov x13, xzr
	mov x14, xzr
	mov x15, xzr
	mov x16, xzr
	mov x17, xzr
	// Never touch x18!
	mov x19, xzr
	mov x20, xzr
	mov x21, xzr
	mov x22, xzr
	mov x23, xzr
	mov x24, xzr
	mov x25, xzr
	mov x26, xzr
	mov x27, xzr
	mov x28, xzr
	mov x29, xzr
	.irp n, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31
	movi v\n\().2d, #0
	.endr
	ret

	.space 0x1000 - (. - start)
