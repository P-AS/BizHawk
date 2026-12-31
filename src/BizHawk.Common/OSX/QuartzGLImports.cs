using System.Runtime.InteropServices;

namespace BizHawk.Common
{
	public static class QuartzGLImports
	{
		private const string LIBQZ = "libmwf_quartz.dylib";

		private static bool? _isQuartzActive;

		public static bool IsQuartzActive
		{
			get
			{
				if (_isQuartzActive.HasValue)
				{
					return _isQuartzActive.Value;
				}

				if (OSTailoredCode.CurrentOS != OSTailoredCode.DistinctOS.macOS
					|| Environment.GetEnvironmentVariable("MONO_MWF_MAC_FORCE_X11") is not null)
				{
					_isQuartzActive = false;
					return false;
				}

				try
				{
					if (mwf_qz_is_active() != 0 || mwf_qz_init() != 0)
					{
						_isQuartzActive = true;
						return true;
					}
				}
				catch (DllNotFoundException)
				{
				}
				catch (EntryPointNotFoundException)
				{
				}

				_isQuartzActive = false;
				return false;
			}
		}

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_qz_init();

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_qz_is_active();

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_qz_gl_find_toplevel(
			ulong control_hwnd_id,
			out ulong out_toplevel_id,
			out int out_x,
			out int out_y,
			out int out_w,
			out int out_h);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_qz_gl_get_physical_size(
			ulong control_hwnd_id,
			out int out_w,
			out int out_h,
			out uint out_scale_120);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern IntPtr mwf_qz_gl_create(
			ulong toplevel_hwnd_id,
			ulong control_hwnd_id,
			int major,
			int minor,
			int core_profile,
			int share_with_current);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_qz_gl_destroy(IntPtr ctx);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_qz_gl_make_current(IntPtr ctx);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_qz_gl_is_current(IntPtr ctx);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_qz_gl_set_vsync(IntPtr ctx, int interval);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_qz_gl_swap_buffers(IntPtr ctx);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern IntPtr mwf_qz_gl_get_proc_address([MarshalAs(UnmanagedType.LPStr)] string name);

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern IntPtr mwf_qz_gl_save_current();

		[DllImport(LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_qz_gl_restore_current(IntPtr saved);
	}
}
