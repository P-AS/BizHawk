#![cfg(test)]

#[cfg(target_arch = "x86_64")]
use core::arch::asm;
use std::mem::transmute;
use super::*;

type TestResult = anyhow::Result<()>;

struct TibSave {
	#[cfg(target_arch = "x86_64")]
	stack_top: usize,
	#[cfg(target_arch = "x86_64")]
	stack_bottom: usize,
}

impl TibSave {
	fn new() -> TibSave {
		context::prepare_thread();
		#[cfg(target_arch = "x86_64")]
		{
			let mut res = TibSave {
				stack_top: 0,
				stack_bottom: 0,
			};
			// nt will decline to call ntdll!KiUserExceptionDispatcher if it doesn't like rsp.  The most
			// obvious example of this is if [rsp] is not writable, which is why we have the whole RWStack nonsense.
			// But it seems there can be other issues if you hit a fault handler for a non-stack location while the
			// stack has not yet been unguarded (see test_regular_fault_on_new_stack).  So we add garbage values to TIB
			// stack extents to fix things up.

			// In normal, non-test code, this TIB manipulation happens in interop.s
			unsafe {
				asm!("mov {}, gs:0x08", out(reg) res.stack_top);
				asm!("mov {}, gs:0x10", out(reg) res.stack_bottom);
				asm!("mov gs:0x08, {}", in(reg) -1isize);
				asm!("mov gs:0x10, {}", in(reg) 0isize);
			}
			res
		}
		#[cfg(not(target_arch = "x86_64"))]
		{
			TibSave {}
		}
	}
}
impl Drop for TibSave {
	fn drop(&mut self) {
		#[cfg(target_arch = "x86_64")]
		unsafe {
			asm!("mov gs:0x08, {}", in(reg) self.stack_top);
			asm!("mov gs:0x10, {}", in(reg) self.stack_bottom);
		}		
	}
}


/// new / drop, activate / deactivate
#[test]
fn test_create() {
	// these tests don't test much anymore...
	drop(MemoryBlock::new(AddressRange { start: 0x36300000000, size: 0x50000 }));
	drop(MemoryBlock::new(AddressRange { start: 0x36b00000000, size: 0x2000 }));
	{
		let mut b = MemoryBlock::new(AddressRange { start: 0x36100000000, size: 0x65000 });
		b.activate();
		b.deactivate();
		b.activate();
		b.deactivate();
	}
	{
		let mut b = MemoryBlock::new(AddressRange { start: 0x36e00000000, size: 0x5000 });
		b.activate();
		b.deactivate();
		b.activate();
	}
}

/// simple test of dirt detection
#[test]
fn test_dirty() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36f00000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		b.mmap_fixed(addr, Protection::RW, true)?;
		let ptr = b.addr.slice_mut();
		ptr[0x2003] = 5;
		assert!(b.pages[2].dirty);
		Ok(())
	}
}

/// dirt detection away from the start of a block
#[test]
fn test_offset() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36f00000000, size: 0x20000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		b.mmap_fixed(AddressRange { start: 0x36f00003000, size: 0x1000 }, Protection::RW, true)?;
		let ptr = b.addr.slice_mut();
		ptr[0x3663] = 12;
		assert!(b.pages[3].dirty);
		Ok(())
	}
}

/// dirt detection in RWStack area when $rsp does not point there, and it was just a conventional write
#[test]
fn test_stk_norm() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36200000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		b.mmap_fixed(addr, Protection::RWStack, true)?;
		let ptr = b.addr.slice_mut();
		ptr[0xeeee] = 0xee;
		ptr[0x44] = 0x44;

		b.get_stack_dirty();

		assert!(b.pages[0].dirty);
		assert!(b.pages[14].dirty);
		assert_eq!(ptr[0x8000], 0);

		b.get_stack_dirty();

		// This is an unfair test, but it's just documenting the current limitations of the system.
		// Ideally, page 8 would be clean because we read from it but did not write to it.
		// Due to limitations of RWStack tracking on windows, it is dirty.
		#[cfg(windows)]
		assert!(b.pages[8].dirty);
		#[cfg(unix)]
		assert!(!b.pages[8].dirty);

		Ok(())
	}
}

/// dirt detection in RWStack area when $rsp points there
#[test]
fn test_stack() -> TestResult {
	use std::convert::TryInto;
	unsafe {
		let _t = TibSave::new();

		let addr = AddressRange { start: 0x36f00000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		b.mmap_fixed(addr, Protection::RW, true)?;
		let ptr = b.addr.slice_mut();

		#[cfg(target_arch = "x86_64")]
		{
			let mut i = 0;
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xe0 ; i += 1; // mov rax,rsp
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xfc ; i += 1; // mov rsp,rdi
			ptr[i] = 0x50 ; i += 1; // push rax
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xc4 ; i += 1; // mov rsp,rax
			ptr[i] = 0xb0 ; i += 1; ptr[i] = 0x2a ; i += 1; // mov al,0x2a
			ptr[i] = 0xc3 ; // ret
		}
		#[cfg(target_arch = "aarch64")]
		{
			let code: [u32; 7] = [
				0x910003e9, // mov x9, sp
				0x9100001f, // mov sp, x0
				0xd10043ff, // sub sp, sp, #16
				0xf90007e9, // str x9, [sp, #8]
				0x9100013f, // mov sp, x9
				0x52800540, // mov w0, #42
				0xd65f03c0, // ret
			];
			std::ptr::copy_nonoverlapping(code.as_ptr() as *const u8, ptr.as_mut_ptr(), code.len() * 4);
		}

		b.mprotect(AddressRange { start: 0x36f00000000, size: 0x1000 }, Protection::RX)?;
		b.mprotect(AddressRange { start: 0x36f00008000, size: 0x8000 }, Protection::RWStack)?;
		let tmp_rsp = addr.end();
		#[cfg(target_arch = "x86_64")]
		let res = transmute::<usize, extern "sysv64" fn(rsp: usize) -> u8>(addr.start)(tmp_rsp);
		#[cfg(target_arch = "aarch64")]
		let res = transmute::<usize, extern "C" fn(rsp: usize) -> u8>(addr.start)(tmp_rsp);
		assert_eq!(res, 42);

		b.deactivate();
		b.activate();

		b.get_stack_dirty();

		assert!(b.pages[0].dirty);
		if group_pages() == 1 {
			assert!(!b.pages[1].dirty);
			assert!(!b.pages[14].dirty);
		} else if group_pages() <= 4 {
			assert!(!b.pages[4].dirty);
			assert!(!b.pages[11].dirty);
		}
		assert!(b.pages[15].dirty);
		
		let real_rsp = isize::from_le_bytes(ptr[addr.size - 8..].try_into().unwrap());
		let current_rsp = &real_rsp as *const isize as isize;
		assert!((real_rsp - current_rsp).abs() < 0x10000);
		Ok(())
	}
}

/// Same as test_stack, but on a thread that starts out without an alternate signal stack.
/// Rust gives its own threads one, but Mono on aarch64 does not, and without it the kernel has nowhere
/// to put the signal frame when $rsp itself points to a write protected page.
#[cfg(unix)]
#[test]
fn test_stack_no_host_altstack() {
	std::thread::spawn(|| {
		unsafe {
			let mut ss: libc::stack_t = std::mem::zeroed();
			ss.ss_flags = libc::SS_DISABLE;
			ss.ss_size = libc::SIGSTKSZ;
			assert_eq!(libc::sigaltstack(&ss, std::ptr::null_mut()), 0);
		}
		test_stack().unwrap();
	}).join().unwrap();
}

/// regular dirt detection, but we're on a usermode stack that has not yet been guard tripped (windows)
#[test]
fn test_regular_fault_on_new_stack() -> TestResult {
	unsafe {
		let _t = TibSave::new();

		let addr = AddressRange { start: 0x36f00000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		b.mmap_fixed(addr, Protection::RW, true)?;
		let ptr = b.addr.slice_mut();

		#[cfg(target_arch = "x86_64")]
		{
			let mut i = 0;
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xe0 ; i += 1; // mov rax,rsp
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xfc ; i += 1; // mov rsp,rdi
			// Important:  Intentionally make no writes or reads from our stack area before tripping this access violation.
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0x06 ; i += 1; // mov [rsi],rax
			ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xc4 ; i += 1; // mov rsp,rax
			ptr[i] = 0xc3 ; // ret
		}
		#[cfg(target_arch = "aarch64")]
		{
			let code: [u32; 6] = [
				0x910003e9, // mov x9, sp
				0x9100001f, // mov sp, x0
				0xf9000029, // str x9, [x1]
				0x9100013f, // mov sp, x9
				0xaa0903e0, // mov x0, x9
				0xd65f03c0, // ret
			];
			std::ptr::copy_nonoverlapping(code.as_ptr() as *const u8, ptr.as_mut_ptr(), code.len() * 4);
		}

		let data_off = if cfg!(all(target_os = "macos", target_arch = "aarch64")) { host_page_size() } else { 0x1000 };
		b.mprotect(AddressRange { start: 0x36f00000000, size: 0x1000 }, Protection::RX)?;
		b.mprotect(AddressRange { start: 0x36f00000000 + data_off, size: 0x1000 }, Protection::RW)?;
		b.mprotect(AddressRange { start: 0x36f00008000, size: 0x8000 }, Protection::RWStack)?;
		let tmp_rsp = addr.end();
		let dest_ptr: usize = 0x36f00000000 + data_off;
		#[cfg(target_arch = "x86_64")]
		let res = transmute::<_, extern "sysv64" fn(rsp: usize, dest: usize) -> isize>(addr.start)(tmp_rsp, dest_ptr);
		#[cfg(target_arch = "aarch64")]
		let res = transmute::<_, extern "C" fn(rsp: usize, dest: usize) -> isize>(addr.start)(tmp_rsp, dest_ptr);

		b.get_stack_dirty();

		assert!(b.pages[0].dirty);
		assert!(b.pages[data_off >> PAGESHIFT].dirty);
		if group_pages() == 1 {
			assert!(!b.pages[2].dirty);
		} else if group_pages() <= 4 && data_off == 0x1000 {
			assert!(!b.pages[4].dirty);
		}

		let real_rsp = *transmute::<_, *mut isize>(dest_ptr);
		let current_rsp = &real_rsp as *const isize as isize;
		assert!((real_rsp - current_rsp).abs() < 0x10000);
		assert_eq!(real_rsp, res);
		Ok(())
	}
}

#[test]
fn test_state_basic() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36c00000000, size: 0x4000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();
		b.mmap_fixed(addr, Protection::RW, true)?;
		ptr[0x0000] = 20;
		ptr[0x1000] = 40;
		ptr[0x2000] = 60;
		ptr[0x3000] = 80;
		b.deactivate();
		b.activate();
		b.deactivate();

		b.seal()?;
		let mut state0 = Vec::new();
		b.save_state(&mut state0)?;

		// no pages should be in the state
		assert!(state0.len() < 0x1000);

		b.activate();

		ptr[0x1000] = 100;
		ptr[0x3000] = 44;

		b.deactivate();

		let mut state1 = Vec::new();
		b.save_state(&mut state1)?;

		// two pages should be in the state (or up to group_pages() on larger host pages)
		assert!(state1.len() > 0x2000);
		assert!(state1.len() < 0x1000 * (std::cmp::max(2, group_pages()) + 1));

		b.load_state(&mut state0.as_slice())?;

		b.activate();

		assert_eq!(ptr[0x0000], 20);
		assert_eq!(ptr[0x1000], 40);
		assert_eq!(ptr[0x2000], 60);
		assert_eq!(ptr[0x3000], 80);

		b.deactivate();

		b.load_state(&mut state1.as_slice())?;

		b.activate();

		assert_eq!(ptr[0x0000], 20);
		assert_eq!(ptr[0x1000], 100);
		assert_eq!(ptr[0x2000], 60);
		assert_eq!(ptr[0x3000], 44);

		b.deactivate();

		Ok(())
	}
}

#[test]
fn test_state_unreadable() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36c00000000, size: 0x1000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();
		b.mmap_fixed(addr, Protection::RW, true)?;
		b.seal()?;

		ptr[200] = 200;
		ptr[500] = 100;
		b.mprotect(addr, Protection::None)?;
		let mut state0 = Vec::new();
		b.save_state(&mut state0)?;

		b.mprotect(addr, Protection::RW)?;
		ptr[300] = 50;
		ptr[600] = 11;
		b.mprotect(addr, Protection::None)?;
		let mut state1 = Vec::new();
		b.save_state(&mut state1)?;

		b.load_state(&mut state0.as_slice())?;
		b.mprotect(addr, Protection::R)?;
		assert_eq!(ptr[200], 200);
		assert_eq!(ptr[500], 100);
		assert_eq!(ptr[300], 0);
		assert_eq!(ptr[600], 0);

		b.load_state(&mut state1.as_slice())?;
		b.mprotect(addr, Protection::R)?;
		assert_eq!(ptr[200], 200);
		assert_eq!(ptr[500], 100);
		assert_eq!(ptr[300], 50);
		assert_eq!(ptr[600], 11);

		Ok(())
	}
}

#[test]
fn test_thready_stack() -> TestResult {
	use std::sync::{Arc, Barrier};
	use std::thread;

	let barrier = Arc::new(Barrier::new(16));
	let mut ress = Vec::<thread::JoinHandle<TestResult>>::new();
	for i in 0..16 {
		let blocker = barrier.clone();
		ress.push(thread::spawn(move|| {
			unsafe {
				let _t = TibSave::new();

				let addr = AddressRange { start: 0x36000000000 + i * 0x100000000, size: PAGESIZE * 8 };
				let mut b = MemoryBlock::new(addr);
				b.activate();

				blocker.wait();
				let code_size = if cfg!(all(target_os = "macos", target_arch = "aarch64")) { host_page_size() } else { PAGESIZE };
				let code_prot = if cfg!(all(target_os = "macos", target_arch = "aarch64")) { Protection::RW } else { Protection::RWX };
				b.mmap_fixed(addr, code_prot, true)?;
				b.mprotect(AddressRange { start: addr.start + code_size, size: addr.size - code_size }, Protection::RWStack)?;

				let ptr = b.addr.slice_mut();
				#[cfg(target_arch = "x86_64")]
				{
					let mut i = 0;
					ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xe0 ; i += 1; // mov rax,rsp
					ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xfc ; i += 1; // mov rsp,rdi
					ptr[i] = 0x50 ; i += 1; // push rax
					ptr[i] = 0x48 ; i += 1; ptr[i] = 0x89 ; i += 1; ptr[i] = 0xc4 ; i += 1; // mov rsp,rax
					ptr[i] = 0xb0 ; i += 1; ptr[i] = 0x2a ; i += 1; // mov al,0x2a
					ptr[i] = 0xc3 ; // ret
				}
				#[cfg(target_arch = "aarch64")]
				{
					let code: [u32; 7] = [
						0x910003e9, // mov x9, sp
						0x9100001f, // mov sp, x0
						0xd10043ff, // sub sp, sp, #16
						0xf90007e9, // str x9, [sp, #8]
						0x9100013f, // mov sp, x9
						0x52800540, // mov w0, #42
						0xd65f03c0, // ret
					];
					std::ptr::copy_nonoverlapping(code.as_ptr() as *const u8, ptr.as_mut_ptr(), code.len() * 4);
				}
				if cfg!(all(target_os = "macos", target_arch = "aarch64")) {
					b.mprotect(AddressRange { start: addr.start, size: code_size }, Protection::RX)?;
				}

				b.seal()?;

				assert!(!b.pages[0].dirty);
				assert!(!b.pages[7].dirty);
				let tmp_rsp = addr.end();
				#[cfg(target_arch = "x86_64")]
				let res = transmute::<usize, extern "sysv64" fn(rsp: usize) -> u8>(addr.start)(tmp_rsp);
				#[cfg(target_arch = "aarch64")]
				let res = transmute::<usize, extern "C" fn(rsp: usize) -> u8>(addr.start)(tmp_rsp);
				assert_eq!(res, 42);

				b.get_stack_dirty();
	
				if group_pages() <= 4 {
					assert!(!b.pages[0].dirty);
				}
				assert!(b.pages[7].dirty);

				Ok(())
			}
		}));
	}
	for h in ress {
		match h.join() {
			Ok(v) => v,
			Err(_) => return Err(anyhow!("Thread error")),
		}?
	}

	Ok(())
}

#[test]
fn test_state_invisible() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36400000000, size: 0x4000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();
		b.mmap_fixed(addr, Protection::RW, true)?;
		ptr[0x0055] = 11;
		ptr[0x1055] = 22;
		b.mark_invisible(AddressRange { start: 0x36400001000, size: 0x2000 })?;
		ptr[0x2055] = 33;
		ptr[0x3055] = 44;

		b.seal()?;

		ptr[0x0055] = 0x11;
		ptr[0x1055] = 0x22;
		ptr[0x2055] = 0x33;
		ptr[0x3055] = 0x44;

		let mut state0 = Vec::new();
		b.save_state(&mut state0)?;

		// two pages should be in the state
		assert!(state0.len() > 0x2000);
		assert!(state0.len() < 0x3000);

		ptr[0x0055] = 0x55;
		ptr[0x1055] = 0x66;
		ptr[0x2055] = 0x77;
		ptr[0x3055] = 0x88;

		b.load_state(&mut state0.as_slice())?;

		assert_eq!(ptr[0x0055], 0x11);
		// Some current cores require this behavior, where the invisible values are actually left untouched.
		// (VB for config settings?)
		// In the long term, it might be nice to redefine things so that invisible means invisible and ephemeral,
		// and forcibly zero any active invisible page on loadstate.
		assert_eq!(ptr[0x1055], 0x66);
		assert_eq!(ptr[0x2055], 0x77);
		assert_eq!(ptr[0x3055], 0x44);

		Ok(())
	}
}

// Snapshot loss in normal memory:
// If memory was allocated and had non-zero values in it when originally sealed, but then was deallocated
// without ever being written to, that deallocation has to store the old state in the snapshot.  This used
// to work but was broken when mirror addresses were added.
#[test]
fn test_state_snapshot_loss_norm() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36a00000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();
		b.mmap_fixed(addr, Protection::RW, true)?;
		ptr[0xfff2] = 2;

		b.seal()?;

		let mut state0 = Vec::new();
		b.save_state(&mut state0)?;

		b.munmap(addr)?;

		b.load_state(&mut state0.as_slice())?;
		assert_eq!(ptr[0xfff2], 2);

		Ok(())
	}
}

// Snapshot loss in stack memory (windows only):
// On Windows, we must pregrab snapshots for all stack area when it is allocated, because we can't reliably
// handler it.  But this also has to rehappen when we seal the memory and potentially wipe the old snapshot.
#[test]
fn test_state_snapshot_loss_stack() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36d00000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();
		b.mmap_fixed(addr, Protection::RWStack, true)?;
		ptr[0xfff2] = 2;

		b.seal()?;

		let mut state0 = Vec::new();
		b.save_state(&mut state0)?;
		// no pages should be in the state
		assert!(state0.len() < 0x1000);

		ptr[0xfff3] = 3;

		b.load_state(&mut state0.as_slice())?;
		assert_eq!(ptr[0xfff2], 2);
		assert_eq!(ptr[0xfff3], 0);

		Ok(())
	}
}

#[test]
fn test_dontneed() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36500000000, size: 0x10000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		b.seal()?;
		let ptr = b.addr.slice_mut();

		b.mmap_fixed(addr, Protection::RW, true)?;
		for i in 0..addr.size {
			ptr[i] = i as u8;
		}
		let addr2 = AddressRange { start: addr.start + 0x3000, size: 0x5000 };
		b.madvise_dontneed(addr2)?;
		let ptr2 = addr2.slice_mut();
		for i in 0..addr2.size {
			assert_eq!(ptr2[i], 0);
		}

		let mut state0 = Vec::new();
		b.save_state(&mut state0)?;
		assert!(state0.len() < 0xc000);

		Ok(())
	}
}

#[test]
fn test_remap_nomove() -> TestResult {
	let addr = AddressRange { start: 0x36600000000, size: 0x10000 };
	let mut b = MemoryBlock::new(addr);
	b.activate();

	b.mmap_fixed(AddressRange { start: addr.start, size: 0x4000 }, Protection::RWX, true)?;
	b.mremap_nomove(AddressRange { start: addr.start, size: 0x4000 }, 0x6000)?;
	assert_eq!(b.pages[3].status, PageAllocation::Allocated(Protection::RWX));
	assert_eq!(b.pages[5].status, PageAllocation::Allocated(Protection::RWX));
	b.mremap_nomove(AddressRange { start: addr.start, size: 0x6000 }, 0x3000)?;
	assert_eq!(b.pages[2].status, PageAllocation::Allocated(Protection::RWX));
	assert_eq!(b.pages[3].status, PageAllocation::Free);
	assert_eq!(b.pages[5].status, PageAllocation::Free);

	Ok(())
}

#[test]
fn test_mmap_move() -> TestResult {
	let addr = AddressRange { start: 0x36700000000, size: 0x10000 };
	let mut b = MemoryBlock::new(addr);
	b.activate();
	
	let p0 = b.mmap_movable(0x10000, Protection::RW, addr)?;
	assert_eq!(p0, 0x36700000000);
	b.munmap(AddressRange { start: 0x36700002000, size: 0x2000 })?;
	b.munmap(AddressRange { start: 0x3670000a000, size: 0x1000 })?;
	
	let p1: usize = b.mmap_movable(0x1000, Protection::RW, addr)?;
	assert_eq!(p1, 0x3670000a000); // fit in smallest hole

	Ok(())
}

#[test]
fn test_mremap_move_expand() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36800000000, size: 0x4000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();

		let initial_addr = AddressRange { start: 0x36800002000, size: 0x1000 };
		b.mmap_fixed(initial_addr, Protection::RW, true)?;
		ptr[0x2004] = 11;
		let p1 = b.mremap_maymove(initial_addr, 0x2000, addr)?;
		assert_eq!(p1, addr.start);
		assert_eq!(ptr[4], 11);
		b.mmap_fixed(initial_addr, Protection::RW, true)?;
		assert_eq!(ptr[0x2004], 0);
	}
	Ok(())
}

#[test]
fn test_mremap_move_shrink() -> TestResult {
	unsafe {
		let addr = AddressRange { start: 0x36900000000, size: 0x4000 };
		let mut b = MemoryBlock::new(addr);
		b.activate();
		let ptr = b.addr.slice_mut();

		let initial_addr = AddressRange { start: 0x36900001000, size: 0x3000 };
		b.mmap_fixed(initial_addr, Protection::RW, true)?;
		ptr[0x1004] = 11;
		let p1 = b.mremap_maymove(initial_addr, 0x1000, addr)?;
		assert_eq!(p1, addr.start);
		assert_eq!(ptr[4], 11);
		b.mmap_fixed(initial_addr, Protection::RW, true)?;
		assert_eq!(ptr[0x1004], 0);
	}
	Ok(())
}
