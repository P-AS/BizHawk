
use super::MemoryBlock;
use std::sync::Mutex;
use crate::*;
use super::*;
use lazy_static::lazy_static;

lazy_static! {
	static ref GLOBAL_DATA: Mutex<GlobalData> = Mutex::new(GlobalData {
		initialized: false,
		active_blocks: Vec::new(),
	});
}

struct GlobalData {
	initialized: bool,
	active_blocks: Vec<MemoryBlockRef>, 
}

pub unsafe fn register(block: *mut MemoryBlock) {
	let mut data = GLOBAL_DATA.lock().unwrap();
	if !data.initialized {
		trip_pal::initialize();
		data.initialized = true;
	}
	data.active_blocks.push(MemoryBlockRef(block));
}

pub unsafe fn unregister(block: *mut MemoryBlock) {
	let mut data = GLOBAL_DATA.lock().unwrap();
	let pos = data.active_blocks.iter().position(|x| x.0 == block);
	match pos {
		Some(index) => {
			data.active_blocks.remove(index);
		},
		None => {
			panic!("Tried to unregister MemoryBlock which was not registered")
		}
	}
}

enum TripResult {
	Handled,
	NotHandled,
}

unsafe fn trip(addr: usize) -> TripResult {
	let data = GLOBAL_DATA.lock().unwrap();
	let memory_block = match data.active_blocks
		.iter()
		.find(|x| (*x.0).addr.contains(addr)) {
			Some(x) => &mut *x.0,
			None => return TripResult::NotHandled,
		};
	let pi = (addr - memory_block.addr.start) >> PAGESHIFT;
	if !memory_block.pages[pi].status.writable() {
		crate::breakpoint();
		return TripResult::NotHandled
	}
	// On hosts with page size > 4 KiB (e.g., 16 KiB on Apple Silicon / Asahi Linux),
	// making the host page writable releases dirty tracking for every logically-writable
	// clean page sharing that host page, so snapshot and mark dirty all of them now.
	let n = group_pages();
	let first = pi & !(n - 1);
	let end = std::cmp::min(first + n, memory_block.pages.len());
	for qi in first..end {
		let p = &mut memory_block.pages[qi];
		if p.status.writable() && !p.dirty {
			let maddr = memory_block.mirror.start + (qi << PAGESHIFT);
			p.maybe_snapshot(maddr);
			p.dirty = true;
		}
	}
	match memory_block.refresh_group_protection(pi) {
		Ok(()) => TripResult::Handled,
		_ => {
			crate::breakpoint();
			std::process::abort();
		}
	}
}

#[cfg(windows)]
mod trip_pal {
	use super::*;
	use winapi::um::errhandlingapi::*;
	use winapi::um::winnt::*;
	use winapi::vc::excpt::*;

	pub fn initialize() {
		unsafe extern "system" fn handler(p_info: *mut EXCEPTION_POINTERS) -> i32 {
			let p_record = &*(*p_info).ExceptionRecord;
			let flags = p_record.ExceptionInformation[0];
			match p_record.ExceptionCode {
				STATUS_ACCESS_VIOLATION if (flags & 1) != 0 => (), // write exception
				STATUS_GUARD_PAGE_VIOLATION => {
					// guard exception

					// If this is ours, it's from a cothread stack.  If we're on a cothread
					// stack right now, we need to return without taking our lock because
					// the stack used in handler() and everything it calls might move onto
					// another page and trip again which would deadlock us.  (Alternatively,
					// this might be the second trip in a row while already servicing another one.)
					// This does not cause determinism issues because of get_stack_dirty() and the
					// windows specific code in set_protections().

					// The only problem here is that we might be swallowing a completely unrelated guard
					// exception by returning before checking whether it was in a waterbox block;
					// in which case we'll find out what we broke eventually.
					return EXCEPTION_CONTINUE_EXECUTION 
				},
				_ => return EXCEPTION_CONTINUE_SEARCH
			}
			let fault_address = p_record.ExceptionInformation[1] as usize;
			match trip(fault_address) {
				TripResult::Handled => EXCEPTION_CONTINUE_EXECUTION,
				TripResult::NotHandled => EXCEPTION_CONTINUE_SEARCH,
			}
		}
		unsafe {
			let res = AddVectoredExceptionHandler(1 /* CALL_FIRST */, Some(handler));
			assert!(!res.is_null(), "AddVectoredExceptionHandler failed");
		}
	}
}

#[cfg(unix)]
mod trip_pal {
	use libc::*;
	use super::*;

	type SaHandler = unsafe extern "C" fn(i32) -> ();
	type SaSigaction = unsafe extern "C" fn(i32, *const siginfo_t, *const ucontext_t) -> ();
	static mut SA_OLD: Option<Box<sigaction>> = None;
	// macOS delivers SIGBUS (not SIGSEGV) for protection violations on mapped memory,
	// which is exactly the fault the tripguard catches, so we hook it as well.
	#[cfg(target_os = "macos")]
	static mut SA_OLD_BUS: Option<Box<sigaction>> = None;

	#[cfg(target_arch = "x86_64")]
	unsafe fn is_write_fault(ucontext: *const ucontext_t) -> bool {
		(*ucontext).uc_mcontext.gregs[REG_ERR as usize] & 2 != 0
	}

	#[cfg(all(target_os = "linux", target_arch = "aarch64"))]
	unsafe fn is_write_fault(ucontext: *const ucontext_t) -> bool {
		// Linux aarch64 places ESR_EL1 inside uc_mcontext.__reserved as an esr_context record
		// with magic 0x45535201 (ESR_MAGIC). Data abort EC is 0x24 or 0x25; WnR (write) is bit 6.
		// libc::mcontext_t marks __reserved private, so mirror the stable Linux ABI layout here.
		#[repr(C, align(16))]
		struct LinuxA64Mcontext {
			fault_address: u64,
			regs: [u64; 31],
			sp: u64,
			pc: u64,
			pstate: u64,
			_pad: u64,
			reserved: [u8; 4096],
		}
		const _: () = assert!(std::mem::size_of::<LinuxA64Mcontext>() == std::mem::size_of::<mcontext_t>());

		#[repr(C)]
		struct A64Ctx {
			magic: u32,
			size: u32,
		}
		const ESR_MAGIC: u32 = 0x45535201;
		let mc = &*(&(*ucontext).uc_mcontext as *const mcontext_t as *const LinuxA64Mcontext);
		let base = mc.reserved.as_ptr();
		let total = mc.reserved.len();
		let mut off = 0usize;
		while off + std::mem::size_of::<A64Ctx>() <= total {
			let hdr = &*(base.add(off) as *const A64Ctx);
			if hdr.magic == 0 || hdr.size == 0 {
				break;
			}
			if hdr.magic == ESR_MAGIC && off + std::mem::size_of::<A64Ctx>() + 8 <= total {
				let mut esr = 0u64;
				std::ptr::copy_nonoverlapping(
					base.add(off + std::mem::size_of::<A64Ctx>()),
					&mut esr as *mut u64 as *mut u8,
					8,
				);
				let ec = ((esr >> 26) & 0x3f) as u32;
				return (ec == 0x24 || ec == 0x25) && (esr & (1u64 << 6)) != 0;
			}
			off += hdr.size as usize;
		}
		false
	}

	#[cfg(all(target_os = "macos", target_arch = "aarch64"))]
	unsafe fn is_write_fault(ucontext: *const ucontext_t) -> bool {
		let esr = (*(*ucontext).uc_mcontext).__es.__esr;
		let ec = (esr >> 26) & 0x3f;
		(ec == 0x24 || ec == 0x25) && (esr & (1u32 << 6)) != 0
	}

	pub fn initialize() {
		use std::mem::{transmute, zeroed};

		unsafe extern "C" fn handler(sig: i32, info: *const siginfo_t, ucontext: *const ucontext_t) {
			let fault_address = (*info).si_addr() as usize;
			let write = is_write_fault(ucontext);
			let rethrow = !write || match trip(fault_address) {
				TripResult::NotHandled => true,
				_ => false
			};
			if rethrow {
				#[cfg(target_os = "macos")]
				let sa_old = if sig == SIGBUS { SA_OLD_BUS.as_ref().unwrap() } else { SA_OLD.as_ref().unwrap() };
				#[cfg(not(target_os = "macos"))]
				let sa_old = SA_OLD.as_ref().unwrap();
				if sa_old.sa_flags & SA_SIGINFO != 0 {
					transmute::<usize, SaSigaction>(sa_old.sa_sigaction)(sig, info, ucontext);
				} else {
					transmute::<usize, SaHandler>(sa_old.sa_sigaction)(sig);
				}
			}
		}
		unsafe {
			SA_OLD = Some(Box::new(zeroed()));
			let mut sa = sigaction {
				sa_mask: zeroed(),
				sa_sigaction: transmute::<SaSigaction, usize>(handler),
				sa_flags: SA_ONSTACK | SA_SIGINFO,
				#[cfg(target_os = "linux")]
				sa_restorer: None,
			};
			sigfillset(&mut sa.sa_mask);
			assert!(sigaction(SIGSEGV, &sa, &mut **SA_OLD.as_mut().unwrap() as *mut sigaction) == 0, "sigaction failed");
			#[cfg(target_os = "macos")]
			{
				SA_OLD_BUS = Some(Box::new(zeroed()));
				assert!(sigaction(SIGBUS, &sa, &mut **SA_OLD_BUS.as_mut().unwrap() as *mut sigaction) == 0, "sigaction SIGBUS failed");
			}
		}
	}
}
