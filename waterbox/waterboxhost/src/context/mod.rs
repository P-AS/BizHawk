use lazy_static::lazy_static;
use crate::*;
use memory_block::{Protection, pal};
use host::{WaterboxHost};
use syscall_defs::SyscallNumber;

pub mod thunks;

// manually match these up with interop.s / interop_aarch64.S
const ORG: usize = 0x35f00000000;

const CALL_GUEST_SIMPLE_ADDR: usize = ORG + 0x100;
const CALL_GUEST_IMPL_ADDR: usize = ORG + 0x200;
const EXTCALL_THUNK_ADDR: usize = ORG + 0x300;
#[cfg(all(windows, target_arch = "x86_64"))]
const RUNTIME_TABLE_ADDR: usize = ORG + 0x800;

/// Fixed RW word holding the active Context* while a thread is inside aarch64 guest code.
/// Replaces x86_64's [gs:0x18] without touching tpidr_el0 or x18 (works on Linux, macOS, Windows).
#[cfg(target_arch = "aarch64")]
pub const INTEROP_SLOT_ADDR: usize = ORG + 0x10000;

/// Fixed RW word holding the active aarch64 guest thread pointer (256 MiB below 0x36f00000000).
/// Reached via adrp from guest code without touching tpidr_el0 (works on Linux, macOS, Windows).
#[cfg(target_arch = "aarch64")]
pub const TP_SLOT_ADDR: usize = 0x36ef0000000;

pub const CALLBACK_SLOTS: usize = 64;
/// Retrieves a function pointer suitable for sending to the guest that will cause
/// the host to callback to `slot` when called.  Slot must be less than CALLBACK_SLOTS
pub fn get_callback_ptr(slot: usize) -> usize{
	assert!(slot < CALLBACK_SLOTS);
	EXTCALL_THUNK_ADDR + slot * 16
}

/// Ensure written machine code is visible to instruction fetch (required on aarch64).
#[inline]
pub fn flush_icache(start: usize, size: usize) {
	#[cfg(all(target_arch = "aarch64", target_os = "linux"))]
	unsafe {
		// Clean data cache to Point of Unification and invalidate instruction cache
		let mut ctr: usize;
		std::arch::asm!("mrs {}, ctr_el0", out(reg) ctr, options(nomem, nostack, preserves_flags));
		let dline = 4usize << ((ctr >> 16) & 0xf);
		let iline = 4usize << (ctr & 0xf);
		let end = start + size;
		let mut p = start & !(dline - 1);
		while p < end {
			std::arch::asm!("dc cvau, {}", in(reg) p, options(nostack, preserves_flags));
			p += dline;
		}
		std::arch::asm!("dsb ish", options(nostack, preserves_flags));
		let mut p = start & !(iline - 1);
		while p < end {
			std::arch::asm!("ic ivau, {}", in(reg) p, options(nostack, preserves_flags));
			p += iline;
		}
		std::arch::asm!("dsb ish", "isb", options(nostack, preserves_flags));
	}
	#[cfg(all(target_arch = "aarch64", target_os = "macos"))]
	unsafe {
		extern "C" {
			fn sys_icache_invalidate(start: *mut std::ffi::c_void, len: usize);
		}
		sys_icache_invalidate(start as *mut std::ffi::c_void, size);
	}
	#[cfg(all(target_arch = "aarch64", windows))]
	unsafe {
		winapi::um::processthreadsapi::FlushInstructionCache(
			winapi::um::processthreadsapi::GetCurrentProcess(),
			start as *const winapi::ctypes::c_void,
			size,
		);
	}
	#[cfg(not(target_arch = "aarch64"))]
	let _ = (start, size);
}

fn init_interop_area() -> AddressRange {
	unsafe {
		#[cfg(target_arch = "x86_64")]
		let bytes = include_bytes!("interop.bin");
		#[cfg(all(target_arch = "aarch64", not(windows)))]
		let bytes = include_bytes!("interop_aarch64.bin");
		#[cfg(all(target_arch = "aarch64", windows))]
		let bytes = include_bytes!("interop_aarch64_win.bin");

		let map_size = host_align_up(bytes.len());
		let addr = pal::map_anon(
			AddressRange { start: ORG, size: map_size },
			Protection::RW).unwrap();
		addr.slice_mut()[0..bytes.len()].copy_from_slice(bytes);
		pal::protect(addr, Protection::RX).unwrap();
		flush_icache(addr.start, bytes.len());

		#[cfg(all(windows, target_arch = "x86_64"))]
		{
			let res = winapi::um::winnt::RtlAddFunctionTable(RUNTIME_TABLE_ADDR as *mut _, 2, ORG as u64);
			if res == 0 {
				panic!("RtlAddFunctionTable() failed");
			}
		}

		addr
	}
}

#[cfg(target_arch = "aarch64")]
fn init_aarch64_slots() -> (AddressRange, AddressRange) {
	let interop_slot = pal::map_anon(
		AddressRange { start: INTEROP_SLOT_ADDR, size: host_page_size() },
		Protection::RW,
	).expect("Failed to map aarch64 INTEROP_SLOT");
	let tp_slot = pal::map_anon(
		AddressRange { start: TP_SLOT_ADDR, size: host_page_size() },
		Protection::RW,
	).expect("Failed to map aarch64 TP_SLOT");
	(interop_slot, tp_slot)
}

lazy_static! {
	static ref INTEROP_AREA: AddressRange = init_interop_area();
}

#[cfg(target_arch = "aarch64")]
lazy_static! {
	static ref AARCH64_SLOTS: (AddressRange, AddressRange) = init_aarch64_slots();
}

// https://github.com/rust-lang/rust/issues/53605
#[repr(C)]
union FuncCast<T: Copy> {
	pub p: usize,
	pub f: T,
}

#[cfg(target_arch = "x86_64")]
type CallGuestSimpleFn = extern "sysv64" fn(entry_point: usize, context: &mut Context) -> usize;
#[cfg(target_arch = "aarch64")]
type CallGuestSimpleFn = extern "C" fn(entry_point: usize, context: &mut Context) -> usize;

/// Enter waterbox code with a function that takes 0 arguments
/// Returns the function's return value
const CALL_GUEST_SIMPLE: FuncCast<CallGuestSimpleFn> = FuncCast { p: CALL_GUEST_SIMPLE_ADDR };
/// Enter waterbox code with a function that takes 0 arguments
/// Returns the function's return value
pub fn call_guest_simple(entry_point: usize, context: &mut Context) -> usize{
	unsafe { (CALL_GUEST_SIMPLE.f)(entry_point, context) }
}

/// Allowed type for callback functions that Waterbox cores can make back into the real world.
#[cfg(target_arch = "x86_64")]
pub type ExternalCallback = extern "sysv64" fn(
	a1: usize, a2: usize, a3: usize, a4: usize, a5: usize, a6: usize) -> usize;
#[cfg(target_arch = "aarch64")]
pub type ExternalCallback = extern "C" fn(
	a1: usize, a2: usize, a3: usize, a4: usize, a5: usize, a6: usize) -> usize;

/// Allowed type of the syscall service function
#[cfg(target_arch = "x86_64")]
pub type SyscallCallback = extern "sysv64" fn(
	a1: usize, a2: usize, a3: usize, a4: usize, a5: usize, a6: usize, nr: SyscallNumber, h: &mut WaterboxHost) -> SyscallReturn;
#[cfg(target_arch = "aarch64")]
pub type SyscallCallback = extern "C" fn(
	a1: usize, a2: usize, a3: usize, a4: usize, a5: usize, a6: usize, nr: SyscallNumber, h: &mut WaterboxHost) -> SyscallReturn;

/// Structure used to track information for calls into waterbox code
/// Layout must be synced with interop.s / interop_aarch64.S
#[repr(C)]
pub struct Context {
	/// thread pointer as set by guest libc (pthread_self, set_thread_area)
	pub thread_area: usize,
	/// Used internally to track the host's most recent rsp when transitioned to Waterbox code.
	pub host_rsp: usize,
	/// Sets the guest's starting rsp, and used internally to track the guest's most recent rsp when transitioned to extcall or syscall
	/// can be changed by the host to return to a different guest thread
	pub guest_rsp: usize,
	/// Like `host_rsp`, but for the inactive first call when a second reentrant call is made to waterbox code.
	pub host_rsp_alt: usize,
	/// Like `guest_rsp`, but for the inactive first call when a second reentrant call is made to waterbox code.
	pub guest_rsp_alt: usize,
	/// syscall service function
	pub dispatch_syscall: SyscallCallback,
	/// This will be passed as the final parameter to dispatch_syscall, and is not otherwise used by the context tracking code
	pub host_ptr: usize,
	/// Host function pointers that will be called when the guest calls an extcall slot thunk (returned from `get_callback_ptr`)
	pub extcall_slots: [Option<ExternalCallback>; 64],
}
impl Context {
	/// Returns a suitably initialized context.  It's almost ready to use, but host_ptr must be set before each usage
	pub fn new(initial_guest_rsp: usize, initial_guest_rsp_alt: usize, dispatch_syscall: SyscallCallback) -> Context {
		Context {
			thread_area: 0,
			host_rsp: 0,
			guest_rsp: initial_guest_rsp,
			host_rsp_alt: 0,
			guest_rsp_alt: initial_guest_rsp_alt,
			dispatch_syscall,
			host_ptr: 0,
			extcall_slots: [None; 64]
		}
	}
}

#[cfg(all(unix, target_arch = "x86_64"))]
thread_local!(static TIB: Box<[usize; 4]> = Box::new([0usize; 4]));

/// Alternate signal stacks for host threads that don't already have one.
///
/// Dirty page tracking write protects guest stacks (cothread stacks, in particular), so the first push to a clean
/// stack page faults while sp itself points to unwritable memory.  The kernel can only deliver that SIGSEGV to
/// tripguard's handler on an alternate stack; without one, it kills the process.
/// Don't assume that the host runtime provides it: Mono does on x86_64, but not on aarch64.
#[cfg(unix)]
mod sigstack {
	use libc::*;
	use std::cell::RefCell;
	use std::mem::zeroed;
	use std::ptr::{null, null_mut};

	/// Generous, because faults that aren't ours are forwarded to the host runtime's handler on this same stack
	const SIZE: usize = 256 * 1024;

	struct AltStack(*mut c_void);
	impl AltStack {
		unsafe fn install() -> AltStack {
			let mem = mmap(null_mut(), SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
			assert!(mem != MAP_FAILED, "Failed to map alternate signal stack");
			let mut ss: stack_t = zeroed();
			ss.ss_sp = mem;
			ss.ss_size = SIZE;
			assert_eq!(sigaltstack(&ss, null_mut()), 0, "sigaltstack failed");
			AltStack(mem)
		}
	}
	impl Drop for AltStack {
		fn drop(&mut self) {
			unsafe {
				// something else may have replaced our stack in the meantime; if so, leave that one alone
				let mut current: stack_t = zeroed();
				if sigaltstack(null(), &mut current) != 0 {
					return
				}
				if current.ss_flags & SS_DISABLE == 0 && current.ss_sp == self.0 {
					let mut ss: stack_t = zeroed();
					ss.ss_flags = SS_DISABLE;
					ss.ss_size = SIZE; // macOS validates this even when disabling
					if sigaltstack(&ss, null_mut()) != 0 {
						return
					}
				}
				munmap(self.0, SIZE);
			}
		}
	}

	thread_local!(static ALT_STACK: RefCell<Option<AltStack>> = const { RefCell::new(None) });

	/// Give the current thread an alternate signal stack, if it has none
	pub fn ensure() {
		unsafe {
			let mut current: stack_t = zeroed();
			assert_eq!(sigaltstack(null(), &mut current), 0, "sigaltstack failed");
			if current.ss_flags & SS_DISABLE != 0 {
				ALT_STACK.with(|s| *s.borrow_mut() = Some(AltStack::install()));
			}
		}
	}
}

/// Prepares this host thread to be allowed to call guest code.  Noop if already called.
/// Only needs to happen once per host thread
pub fn prepare_thread() {
	// not per-thread setup, but setup that needs to happen anyway
	// todo: lazy_static isn't really the right idea here since we discard the value
	assert_eq!(INTEROP_AREA.start, ORG);

	#[cfg(target_arch = "aarch64")]
	{
		assert_eq!(AARCH64_SLOTS.0.start, INTEROP_SLOT_ADDR);
		assert_eq!(AARCH64_SLOTS.1.start, TP_SLOT_ADDR);
	}

	#[cfg(unix)]
	sigstack::ensure();

	// On x86_64:
	// We stomp over [gs:0x18] and use it for our own mini-TLS to track the stack marshalling
	// On windows, that's a (normally unused and free for the plundering?) field in TIB
	// On linux, that register is not normally in use, so we put some bytes there and then use it
	#[cfg(all(unix, target_arch = "x86_64"))]
	unsafe {
		use libc::*;
		let mut gs = 0usize;
		assert_eq!(syscall(SYS_arch_prctl, 0x1004 /*ARCH_GET_GS*/, &gs), 0);
		if gs == 0 {
			TIB.with(|b| {
				gs = b.as_ref() as *const usize as usize;
				assert_eq!(syscall(SYS_arch_prctl, 0x1001 /*ARCH_SET_GS*/, gs), 0);
			});
		}
	}
}

#[cfg(all(test, target_arch = "aarch64"))]
mod aarch64_tests {
	use super::*;
	use crate::syscall_defs::{SyscallNumber, SyscallReturn, syscall_ok};
	use std::mem::transmute;

	extern "C" fn test_syscall(
		a1: usize, a2: usize, _a3: usize, _a4: usize, _a5: usize, _a6: usize,
		nr: SyscallNumber, _h: &mut WaterboxHost
	) -> SyscallReturn {
		// nr == 205 -> set thread_area on a fake Context pointer passed in a2 for testing, or return a1 + nr
		let _ = a2;
		syscall_ok(a1 + nr.0 * 100)
	}

	extern "C" fn test_extcall(
		a1: usize, a2: usize, a3: usize, a4: usize, a5: usize, a6: usize
	) -> usize {
		a1 + a2 * 2 + a3 * 3 + a4 * 4 + a5 * 5 + a6 * 6
	}

	#[test]
	fn test_aarch64_interop_thunks_syscall_extcall() -> anyhow::Result<()> {
		prepare_thread();

		// Allocate a guest stack + alt stack + code page
		let stack_mem = pal::map_anon(AddressRange { start: 0, size: host_align_up(0x20000) }, Protection::RW)?;
		let code_mem = pal::map_anon(AddressRange { start: 0, size: host_align_up(0x4000) }, Protection::RW)?;

		let mut ctx = Context::new(stack_mem.start + 0x10000, stack_mem.start + 0x20000, test_syscall);
		ctx.thread_area = 0x1234_5678_9abc_def0;
		ctx.extcall_slots[3] = Some(test_extcall);

		unsafe {
			// Func 0 (+0x00): return *(u64*)TP_SLOT_ADDR (verifies TP_SLOT is synced on call_guest_simple!)
			let f0_addr = code_mem.start;
			let f0: [u32; 4] = [
				0xd2be0000, // movz x0, #0xf000, lsl #16
				0xf2c06dc0, // movk x0, #0x036e, lsl #32  -> 0x36ef0000000
				0xf9400000, // ldr  x0, [x0]
				0xd65f03c0, // ret
			];
			std::ptr::copy_nonoverlapping(f0.as_ptr() as *const u8, f0_addr as *mut u8, f0.len() * 4);

			// Func 1 (+0x40): sum 6 args (x0..x5), invoke syscall #7 with a1=sum, then invoke extcall slot 3
			// stp x29, x30, [sp, #-16]!
			// add x0, x0, x1; add x0, x0, x2; add x0, x0, x3; add x0, x0, x4; add x0, x0, x5
			// mov x8, #7
			// movz x16, #0x0080; movk x16, #0x035f, lsl #32
			// blr x16                    // x0 = sum + 700
			// mov x1, #10; mov x2, #20; mov x3, #30; mov x4, #40; mov x5, #50
			// movz x16, #0x0330; movk x16, #0x035f, lsl #32  // extcall slot 3 = 0x35f00000330
			// blr x16                    // x0 = (sum + 700) + 20 + 60 + 120 + 200 + 300 = sum + 1400
			// ldp x29, x30, [sp], #16
			// ret
			let f1_addr = code_mem.start + 0x40;
			let f1: [u32; 20] = [
				0xa9bf7bfd, // stp x29, x30, [sp, #-16]!
				0x8b010000, // add x0, x0, x1
				0x8b020000, // add x0, x0, x2
				0x8b030000, // add x0, x0, x3
				0x8b040000, // add x0, x0, x4
				0x8b050000, // add x0, x0, x5
				0xd28000e8, // mov x8, #7
				0xd2801010, // movz x16, #0x0080
				0xf2c06bf0, // movk x16, #0x035f, lsl #32
				0xd63f0200, // blr x16
				0xd2800141, // mov x1, #10
				0xd2800282, // mov x2, #20
				0xd28003c3, // mov x3, #30
				0xd2800504, // mov x4, #40
				0xd2800645, // mov x5, #50
				0xd2806610, // movz x16, #0x0330
				0xf2c06bf0, // movk x16, #0x035f, lsl #32
				0xd63f0200, // blr x16
				0xa8c17bfd, // ldp x29, x30, [sp], #16
				0xd65f03c0, // ret
			];
			std::ptr::copy_nonoverlapping(f1.as_ptr() as *const u8, f1_addr as *mut u8, f1.len() * 4);

			pal::protect(code_mem, Protection::RX)?;
			flush_icache(code_mem.start, 0x100);

			let tp_read = call_guest_simple(f0_addr, &mut ctx);
			assert_eq!(tp_read, 0x1234_5678_9abc_def0);

			let mut thunks = thunks::ThunkManager::new()?;
			let thunk_ptr = thunks.get_thunk_for_proc(f1_addr, &mut ctx as *mut Context)?;
			let func: extern "C" fn(usize, usize, usize, usize, usize, usize) -> usize = transmute(thunk_ptr);
			let res = func(1, 2, 3, 4, 5, 6);
			assert_eq!(res, 21 + 700 + 20 + 60 + 120 + 200 + 300);

			pal::unmap_anon(code_mem)?;
			pal::unmap_anon(stack_mem)?;
		}
		Ok(())
	}
}
