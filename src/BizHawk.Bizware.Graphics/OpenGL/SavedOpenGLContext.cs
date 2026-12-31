using BizHawk.Common;

using static SDL2.SDL;

namespace BizHawk.Bizware.Graphics
{
	/// <summary>
	/// Helper ref struct for tempoarily saving the current OpenGL context and restoring it
	/// </summary>
	public readonly ref struct SavedOpenGLContext
	{
		private readonly bool _useQuartz;
		private readonly IntPtr _sdlWindow, _glContext;

		public SavedOpenGLContext()
		{
			_useQuartz = OSTailoredCode.CurrentOS is OSTailoredCode.DistinctOS.macOS && QuartzGLImports.IsQuartzActive;
			if (_useQuartz)
			{
				_sdlWindow = IntPtr.Zero;
				_glContext = QuartzGLImports.mwf_qz_gl_save_current();
			}
			else
			{
				_sdlWindow = SDL_GL_GetCurrentWindow();
				_glContext = SDL_GL_GetCurrentContext();
			}
		}

		public void Dispose()
		{
			if (_useQuartz)
			{
				QuartzGLImports.mwf_qz_gl_restore_current(_glContext);
			}
			else
			{
				_ = SDL_GL_MakeCurrent(_sdlWindow, _glContext);
			}
		}
	}
}
