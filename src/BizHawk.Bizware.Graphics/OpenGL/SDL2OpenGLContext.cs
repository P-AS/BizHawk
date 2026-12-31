// #define DEBUG_OPENGL

using System.Runtime.InteropServices;

using Silk.NET.OpenGL;

using BizHawk.Common;
using BizHawk.Common.StringExtensions;

using static SDL2.SDL;

namespace BizHawk.Bizware.Graphics
{
	/// <summary>
	/// Wraps an OpenGL context (native Wayland EGL subsurface on Wayland Linux, SDL2 on X11/Windows)
	/// </summary>
	public class SDL2OpenGLContext : IDisposable
	{
		private const string LIBEGL = "libEGL.so.1";
		private const uint EGL_PLATFORM_WAYLAND_KHR = 0x31D8;
		private const uint EGL_OPENGL_API = 0x30A2;
		private const int EGL_RED_SIZE = 0x3024;
		private const int EGL_GREEN_SIZE = 0x3023;
		private const int EGL_BLUE_SIZE = 0x3022;
		private const int EGL_ALPHA_SIZE = 0x3021;
		private const int EGL_SURFACE_TYPE = 0x3033;
		private const int EGL_NONE = 0x3038;
		private const int EGL_RENDERABLE_TYPE = 0x3040;
		private const int EGL_HEIGHT = 0x3056;
		private const int EGL_WIDTH = 0x3057;
		private const int EGL_PBUFFER_BIT = 0x0001;
		private const int EGL_WINDOW_BIT = 0x0004;
		private const int EGL_OPENGL_BIT = 0x0008;
		private const int EGL_CONTEXT_MAJOR_VERSION = 0x3098;
		private const int EGL_CONTEXT_MINOR_VERSION = 0x30FB;
		private const int EGL_CONTEXT_OPENGL_PROFILE_MASK = 0x30FD;
		private const int EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT = 0x00000001;
		private const int EGL_CONTEXT_OPENGL_COMPATIBILITY_PROFILE_BIT = 0x00000002;

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglGetPlatformDisplay(uint platform, IntPtr native_display, IntPtr attrib_list);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglGetDisplay(IntPtr display_id);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglInitialize(IntPtr dpy, out int major, out int minor);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglBindAPI(uint api);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglChooseConfig(IntPtr dpy, int[] attrib_list, [Out] IntPtr[] configs, int config_size, out int num_config);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglCreateWindowSurface(IntPtr dpy, IntPtr config, IntPtr win, IntPtr attrib_list);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglCreatePbufferSurface(IntPtr dpy, IntPtr config, int[] attrib_list);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglDestroySurface(IntPtr dpy, IntPtr surface);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglCreateContext(IntPtr dpy, IntPtr config, IntPtr share_context, int[] attrib_list);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglDestroyContext(IntPtr dpy, IntPtr ctx);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglMakeCurrent(IntPtr dpy, IntPtr draw, IntPtr read, IntPtr ctx);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglGetCurrentContext();

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglSwapBuffers(IntPtr dpy, IntPtr surface);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglSwapInterval(IntPtr dpy, int interval);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr eglGetProcAddress([MarshalAs(UnmanagedType.LPStr)] string procname);

		[DllImport(LIBEGL, CallingConvention = CallingConvention.Cdecl)]
		private static extern int eglGetError();

		private static readonly bool UseWaylandEgl;
		private static readonly bool UseQuartzGL;
		private static readonly IntPtr EglDisplay;
		private static readonly IntPtr EglConfig;
		private static readonly bool EglSupportsPbuffer;

#pragma warning disable CA1065 // not sure how else to handle failure other than throwing with a good message
		static SDL2OpenGLContext()
		{
			if (OSTailoredCode.CurrentOS is OSTailoredCode.DistinctOS.macOS && QuartzGLImports.IsQuartzActive)
			{
				UseQuartzGL = true;
				return;
			}

			if (OSTailoredCode.IsUnixHost && WaylandImports.IsWaylandActive)
			{
				var wlDisplay = WaylandImports.mwf_wl_get_display();
				if (wlDisplay != IntPtr.Zero)
				{
					var dpy = eglGetPlatformDisplay(EGL_PLATFORM_WAYLAND_KHR, wlDisplay, IntPtr.Zero);
					if (dpy == IntPtr.Zero)
					{
						dpy = eglGetDisplay(wlDisplay);
					}

					if (dpy == IntPtr.Zero || eglInitialize(dpy, out _, out _) == 0)
					{
						throw new Exception($"Could not initialize Wayland EGL display! EGL Error: 0x{eglGetError():X}");
					}

					if (eglBindAPI(EGL_OPENGL_API) == 0)
					{
						throw new Exception($"Could not bind desktop OpenGL API on Wayland EGL! EGL Error: 0x{eglGetError():X}");
					}

					var configs = new IntPtr[1];
					int[] attribsWithPbuffer =
					{
						EGL_SURFACE_TYPE, EGL_WINDOW_BIT | EGL_PBUFFER_BIT,
						EGL_RENDERABLE_TYPE, EGL_OPENGL_BIT,
						EGL_RED_SIZE, 8,
						EGL_GREEN_SIZE, 8,
						EGL_BLUE_SIZE, 8,
						EGL_NONE,
					};
					if (eglChooseConfig(dpy, attribsWithPbuffer, configs, 1, out var numCfg) != 0 && numCfg > 0)
					{
						EglSupportsPbuffer = true;
					}
					else
					{
						int[] attribsWindowOnly =
						{
							EGL_SURFACE_TYPE, EGL_WINDOW_BIT,
							EGL_RENDERABLE_TYPE, EGL_OPENGL_BIT,
							EGL_RED_SIZE, 8,
							EGL_GREEN_SIZE, 8,
							EGL_BLUE_SIZE, 8,
							EGL_NONE,
						};
						if (eglChooseConfig(dpy, attribsWindowOnly, configs, 1, out numCfg) == 0 || numCfg == 0)
						{
							throw new Exception($"Could not choose Wayland EGL OpenGL config! EGL Error: 0x{eglGetError():X}");
						}

						EglSupportsPbuffer = false;
					}

					EglDisplay = dpy;
					EglConfig = configs[0];
					UseWaylandEgl = true;
					return;
				}
			}

			if (OSTailoredCode.IsUnixHost && OSTailoredCode.CurrentOS is not OSTailoredCode.DistinctOS.macOS)
			{
				// make sure that Linux uses the x11 video driver
				// we need this as mono winforms uses x11
				// and the user could potentially try to force the wayland video driver via env vars
				SDL_SetHintWithPriority("SDL_VIDEODRIVER", "x11", SDL_HintPriority.SDL_HINT_OVERRIDE);
				// try to use EGL if it is available
				// GLX is the old API, and is the more or less "deprecated" at this point, and potentially more buggy with some drivers
				// we do need to a bit more work, in case EGL is not actually available or potentially doesn't have desktop GL support
				SDL_SetHint(SDL_HINT_VIDEO_X11_FORCE_EGL, "1");
				// set EGL_PLATFORM, many users have reported crashes with SDL_GL_LoadLibrary
				// this is from EGL_PLATFORM being set to wayland by users to workaround wonky autodetection with nvidia drivers
				// this is made worse with SDL as it uses eglGetDisplay rather than eglGetPlatformDisplay
				// as such EGL assumes the display is a wayland display and proceeds to crash with that assumption
				Environment.SetEnvironmentVariable("EGL_PLATFORM", "x11");
			}

			// init SDL video
			if (SDL_Init(SDL_INIT_VIDEO) != 0)
			{
				throw new Exception($"Could not init SDL video! SDL Error: {SDL_GetError()}");
			}

			if (OSTailoredCode.IsUnixHost && OSTailoredCode.CurrentOS is not OSTailoredCode.DistinctOS.macOS)
			{
				// if we fail to load EGL, we'll just try again with GLX...
				var loadGlx = SDL_GL_LoadLibrary(null) != 0;

				if (!loadGlx)
				{
					try
					{
						// check if we can actually create a desktop GL context
						using var glContext = new SDL2OpenGLContext(3, 2, true);
						using var gl = GL.GetApi(GetGLProcAddress);
						var versionString = gl.GetStringS(StringName.Version);
						if (versionString.ContainsOrdinal("OpenGL ES"))
						{
							// driver ended up creating a GL ES context regardless
							// hopefully GLX works here
							loadGlx = true;
						}
						else
						{
							// check if we did in fact get at least GL 3.2
							var versionParts = versionString!.Split('.');
							var major = int.Parse(versionParts[0]);
							var minor = int.Parse(versionParts[1][0].ToString());
							loadGlx = major * 10 + minor < 32;
						}
					}
					catch
					{
						// failed to create a context, fallback to GLX
						loadGlx = true;
					}
				}

				if (loadGlx)
				{
					SDL_GL_UnloadLibrary();
					SDL_SetHint(SDL_HINT_VIDEO_X11_FORCE_EGL, "0");
					if (SDL_GL_LoadLibrary(null) != 0)
					{
						throw new Exception($"Could not load default OpenGL library! SDL Error: {SDL_GetError()}");
					}
				}
			}
			else
			{
				// load the default OpenGL library
				if (SDL_GL_LoadLibrary(null) != 0)
				{
					throw new Exception($"Could not load default OpenGL library! SDL Error: {SDL_GetError()}");
				}
			}

			// we will be turning a foreign window into an SDL window
			// we need this so it knows that it is capable of using OpenGL functions
			SDL_SetHintWithPriority(SDL_HINT_VIDEO_FOREIGN_WINDOW_OPENGL, "1", SDL_HintPriority.SDL_HINT_OVERRIDE);
			// don't allow windows events to be pumped
			// it's not needed and can be dangerous in some rare cases
			SDL_SetHintWithPriority(SDL_HINT_WINDOWS_ENABLE_MESSAGELOOP, "0", SDL_HintPriority.SDL_HINT_OVERRIDE);
		}
#pragma warning restore CA1065

#if DEBUG_OPENGL
		private static readonly DebugProc _debugProc = DebugCallback;
		private static void DebugCallback(GLEnum source, GLEnum type, int id, GLEnum severity, int length, IntPtr message, IntPtr userParam)
			=> Console.WriteLine($"{source} {type} {severity}: {Marshal.PtrToStringAnsi(message, length)}");
#endif

		private IntPtr _sdlWindow;
		private IntPtr _glContext;
		private IntPtr _wlSubsurface;
		private IntPtr _eglSurface;

		private static IntPtr CreateWaylandEglContext(int majorVersion, int minorVersion, bool coreProfile, bool shareContext)
		{
			_ = eglBindAPI(EGL_OPENGL_API);
			var share = shareContext ? eglGetCurrentContext() : IntPtr.Zero;
			int[] ctxAttribs =
			{
				EGL_CONTEXT_MAJOR_VERSION, majorVersion,
				EGL_CONTEXT_MINOR_VERSION, minorVersion,
				EGL_CONTEXT_OPENGL_PROFILE_MASK, coreProfile ? EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT : EGL_CONTEXT_OPENGL_COMPATIBILITY_PROFILE_BIT,
				EGL_NONE,
			};
			var ctx = eglCreateContext(EglDisplay, EglConfig, share, ctxAttribs);
			if (ctx == IntPtr.Zero)
			{
				throw new Exception($"Could not create Wayland EGL OpenGL {majorVersion}.{minorVersion} context! EGL Error: 0x{eglGetError():X}");
			}

			return ctx;
		}

		/// <exception cref="Exception">unmanaged call failed</exception>
		private static void SetAttributes(int majorVersion, int minorVersion, bool coreProfile, bool shareContext)
		{
			// set some sensible defaults
			SDL_GL_ResetAttributes();
			if (SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_RED_SIZE, 8) is not 0
				|| SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_GREEN_SIZE, 8) is not 0
				|| SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_BLUE_SIZE, 8) is not 0
				|| SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_ALPHA_SIZE, 0) is not 0
				|| SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_DOUBLEBUFFER, 1) is not 0)
			{
				throw new Exception($"Could not set GL attributes! SDL Error: {SDL_GetError()}");
			}

			if (SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_MAJOR_VERSION, majorVersion) != 0)
			{
				throw new Exception($"Could not set GL Major Version! SDL Error: {SDL_GetError()}");
			}

			if (SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_MINOR_VERSION, minorVersion) != 0)
			{
				throw new Exception($"Could not set GL Minor Version! SDL Error: {SDL_GetError()}");
			}

#if DEBUG_OPENGL
			if (SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_FLAGS, (int)SDL_GLcontext.SDL_GL_CONTEXT_DEBUG_FLAG) != 0)
			{
				throw new Exception($"Could not set GL Debug Flag! SDL Error: {SDL_GetError()}");
			}
#endif

			var profile = coreProfile
				? SDL_GLprofile.SDL_GL_CONTEXT_PROFILE_CORE
				: SDL_GLprofile.SDL_GL_CONTEXT_PROFILE_COMPATIBILITY;

			if (SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_PROFILE_MASK, profile) != 0)
			{
				throw new Exception($"Could not set GL profile! SDL Error: {SDL_GetError()}");
			}

			if (SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_SHARE_WITH_CURRENT_CONTEXT, shareContext ? 1 : 0) != 0)
			{
				throw new Exception($"Could not set share context attribute! SDL Error: {SDL_GetError()}");
			}
		}

		/// <exception cref="Exception">unmanaged call failed</exception>
		private void CreateContext()
		{
			_glContext = SDL_GL_CreateContext(_sdlWindow);
			if (_glContext == IntPtr.Zero)
			{
				throw new Exception($"Could not create GL Context! SDL Error: {SDL_GetError()}");
			}

#if DEBUG_OPENGL
			if (GetGLProcAddress("glDebugMessageCallback") != IntPtr.Zero)
			{
				using var gl = GL.GetApi(GetGLProcAddress);
				unsafe
				{
					gl.DebugMessageCallback(_debugProc, null);
				}
			}
#endif
		}

		/// <exception cref="Exception">unmanaged call failed</exception>
		public SDL2OpenGLContext(IntPtr nativeWindowhandle, int majorVersion, int minorVersion, bool coreProfile)
		{
			if (UseQuartzGL)
			{
				var ctrlId = unchecked((ulong)nativeWindowhandle.ToInt64());
				ulong topId = 0;
				if (QuartzGLImports.mwf_qz_gl_find_toplevel(ctrlId, out var foundTop, out _, out _, out _, out _) != 0)
				{
					topId = foundTop;
				}

				_glContext = QuartzGLImports.mwf_qz_gl_create(topId, ctrlId, majorVersion, minorVersion, coreProfile ? 1 : 0, share_with_current: 0);
				if (_glContext == IntPtr.Zero)
				{
					throw new Exception($"Could not create Quartz NSOpenGL {majorVersion}.{minorVersion} context for control handle 0x{ctrlId:X}");
				}

				MakeContextCurrent();
				return;
			}

			if (UseWaylandEgl)
			{
				var ctrlId = unchecked((ulong)nativeWindowhandle.ToInt64());
				ulong topId = 0;
				int x = 0, y = 0, w = 1, h = 1;
				if (WaylandImports.mwf_wl_egl_find_toplevel(ctrlId, out var foundTop, out var fx, out var fy, out var fw, out var fh) != 0)
				{
					topId = foundTop;
					x = fx;
					y = fy;
					w = Math.Max(1, fw);
					h = Math.Max(1, fh);
				}

				_wlSubsurface = WaylandImports.mwf_wl_egl_create(topId, ctrlId, x, y, w, h);
				if (_wlSubsurface == IntPtr.Zero)
				{
					throw new Exception($"Could not create Wayland EGL subsurface for control handle 0x{ctrlId:X}");
				}

				try
				{
					var wlEglWin = WaylandImports.mwf_wl_egl_get_native_window(_wlSubsurface);
					_eglSurface = eglCreateWindowSurface(EglDisplay, EglConfig, wlEglWin, IntPtr.Zero);
					if (_eglSurface == IntPtr.Zero)
					{
						throw new Exception($"Could not create Wayland EGL window surface! EGL Error: 0x{eglGetError():X}");
					}

					_glContext = CreateWaylandEglContext(majorVersion, minorVersion, coreProfile, shareContext: false);
					MakeContextCurrent();
				}
				catch
				{
					Dispose();
					throw;
				}

				return;
			}

			// Controls are not shared, they are the sharees
			SetAttributes(majorVersion, minorVersion, coreProfile, shareContext: false);

			_sdlWindow = SDL_CreateWindowFrom(nativeWindowhandle);
			if (_sdlWindow == IntPtr.Zero)
			{
				throw new Exception($"Could not create SDL Window! SDL Error: {SDL_GetError()}");
			}

			try
			{
				CreateContext();
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		/// <exception cref="Exception">unmanaged call failed</exception>
		public SDL2OpenGLContext(int majorVersion, int minorVersion, bool coreProfile)
		{
			if (UseQuartzGL)
			{
				_glContext = QuartzGLImports.mwf_qz_gl_create(0, 0, majorVersion, minorVersion, coreProfile ? 1 : 0, share_with_current: 1);
				if (_glContext == IntPtr.Zero)
				{
					throw new Exception($"Could not create offscreen Quartz NSOpenGL {majorVersion}.{minorVersion} context!");
				}

				MakeContextCurrent();
				return;
			}

			if (UseWaylandEgl)
			{
				try
				{
					if (EglSupportsPbuffer)
					{
						int[] pbufAttribs = { EGL_WIDTH, 1, EGL_HEIGHT, 1, EGL_NONE };
						_eglSurface = eglCreatePbufferSurface(EglDisplay, EglConfig, pbufAttribs);
					}

					_glContext = CreateWaylandEglContext(majorVersion, minorVersion, coreProfile, shareContext: true);
					MakeContextCurrent();
				}
				catch
				{
					Dispose();
					throw;
				}

				return;
			}

			// offscreen contexts are shared (as we want to send texture from it over to our control's context)
			// make sure to set the current graphics control context before creating this context
			SetAttributes(majorVersion, minorVersion, coreProfile, shareContext: true);

			_sdlWindow = SDL_CreateWindow(null, SDL_WINDOWPOS_UNDEFINED, SDL_WINDOWPOS_UNDEFINED, 1, 1,
				SDL_WindowFlags.SDL_WINDOW_OPENGL | SDL_WindowFlags.SDL_WINDOW_HIDDEN);
			if (_sdlWindow == IntPtr.Zero)
			{
				throw new Exception($"Could not create SDL Window! SDL Error: {SDL_GetError()}");
			}

			try
			{
				CreateContext();
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		public void Dispose()
		{
			if (UseQuartzGL)
			{
				if (_glContext != IntPtr.Zero)
				{
					QuartzGLImports.mwf_qz_gl_destroy(_glContext);
					_glContext = IntPtr.Zero;
				}

				return;
			}

			if (UseWaylandEgl)
			{
				if (_glContext != IntPtr.Zero)
				{
					if (eglGetCurrentContext() == _glContext)
					{
						_ = eglMakeCurrent(EglDisplay, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
					}

					_ = eglDestroyContext(EglDisplay, _glContext);
					_glContext = IntPtr.Zero;
				}

				if (_eglSurface != IntPtr.Zero)
				{
					_ = eglDestroySurface(EglDisplay, _eglSurface);
					_eglSurface = IntPtr.Zero;
				}

				if (_wlSubsurface != IntPtr.Zero)
				{
					WaylandImports.mwf_wl_egl_destroy(_wlSubsurface);
					_wlSubsurface = IntPtr.Zero;
				}

				return;
			}

			if (_glContext != IntPtr.Zero)
			{
				SDL_GL_DeleteContext(_glContext);
				_glContext = IntPtr.Zero;
			}

			if (_sdlWindow != IntPtr.Zero)
			{
				SDL_DestroyWindow(_sdlWindow);
				_sdlWindow = IntPtr.Zero;
			}
		}

		public bool IsCurrent => UseQuartzGL
			? QuartzGLImports.mwf_qz_gl_is_current(_glContext) != 0
			: UseWaylandEgl
				? eglGetCurrentContext() == _glContext
				: SDL_GL_GetCurrentContext() == _glContext;

		/// <exception cref="Exception">unmanaged call failed</exception>
		public void MakeContextCurrent()
		{
			if (UseQuartzGL)
			{
				QuartzGLImports.mwf_qz_gl_make_current(_glContext);
				return;
			}

			if (UseWaylandEgl)
			{
				if (eglMakeCurrent(EglDisplay, _eglSurface, _eglSurface, _glContext) == 0)
				{
					throw new Exception($"Failed to set Wayland EGL context current! EGL Error: 0x{eglGetError():X}");
				}

				return;
			}

			// no-op if already current
			if (SDL_GL_MakeCurrent(_sdlWindow, _glContext) != 0)
			{
				throw new Exception($"Failed to set context to current! SDL error: {SDL_GetError()}");
			}
		}

		/// <exception cref="Exception">unmanaged call failed</exception>
		public static void MakeNoneCurrent()
		{
			if (UseQuartzGL)
			{
				QuartzGLImports.mwf_qz_gl_make_current(IntPtr.Zero);
				return;
			}

			if (UseWaylandEgl)
			{
				if (eglMakeCurrent(EglDisplay, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0)
				{
					throw new Exception($"Failed to clear Wayland EGL context! EGL Error: 0x{eglGetError():X}");
				}

				return;
			}

			// no-op if nothing is current
			if (SDL_GL_MakeCurrent(IntPtr.Zero, IntPtr.Zero) != 0)
			{
				throw new Exception($"Failed to clear current context! SDL error: {SDL_GetError()}");
			}
		}

		public static IntPtr GetGLProcAddress(string proc)
			=> UseQuartzGL
				? QuartzGLImports.mwf_qz_gl_get_proc_address(proc)
				: UseWaylandEgl ? eglGetProcAddress(proc) : SDL_GL_GetProcAddress(proc);

		public void SetVsync(bool state)
		{
			if (!IsCurrent)
			{
				throw new InvalidOperationException("Tried to set Vsync on non-active context");
			}

			if (UseQuartzGL)
			{
				QuartzGLImports.mwf_qz_gl_set_vsync(_glContext, state ? 1 : 0);
				return;
			}

			if (UseWaylandEgl)
			{
				_ = eglSwapInterval(EglDisplay, state ? 1 : 0);
				return;
			}

			_ = SDL_GL_SetSwapInterval(state ? 1 : 0);
		}

		public void SwapBuffers()
		{
			if (!IsCurrent)
			{
				throw new InvalidOperationException("Tried to swap buffers on non-active context");
			}

			if (UseQuartzGL)
			{
				QuartzGLImports.mwf_qz_gl_swap_buffers(_glContext);
				return;
			}

			if (UseWaylandEgl)
			{
				if (_eglSurface != IntPtr.Zero)
				{
					_ = eglSwapBuffers(EglDisplay, _eglSurface);
				}

				return;
			}

			SDL_GL_SwapWindow(_sdlWindow);
		}
	}
}
