using System.Runtime.InteropServices;

namespace BizHawk.Common
{
	/// <summary>Implementors are able to provide pointers to functions in dynamically-linked libraries, which are loaded through some undefined mechanism.</summary>
	public interface IImportResolver
	{
		IntPtr GetProcAddrOrZero(string entryPoint);

		/// <exception cref="InvalidOperationException">could not find symbol</exception>
		IntPtr GetProcAddrOrThrow(string entryPoint);
	}

	public class DynamicLibraryImportResolver : IDisposable, IImportResolver
	{
		/// <summary>
		/// Maps a bare library name to the host's conventional filename:
		/// <c>name.dll</c> on Windows, <c>libname.dylib</c> on macOS, and <c>libname.so</c> on Linux/BSD.
		/// </summary>
		public static string PlatformFileName(string baseName) => OSTailoredCode.CurrentOS switch
		{
			OSTailoredCode.DistinctOS.Windows => $"{baseName}.dll",
			OSTailoredCode.DistinctOS.macOS => $"lib{baseName}.dylib",
			_ => $"lib{baseName}.so", // Linux/BSD
		};

		private IntPtr _p;

		public readonly bool HasLimitedLifetime;

		/// <param name="dllName">Bare library name, or an explicit filename/path (including versioned sonames).</param>
		/// <param name="hasLimitedLifetime">will never be unloaded iff false (like <see cref="DllImportAttribute">[DllImport]</see>)</param>
		public DynamicLibraryImportResolver(string dllName, bool hasLimitedLifetime = true)
		{
			// on Windows, SetDllDirectoryW is used to adjust .dll searches
			// on Linux, LD_LIBRARY_PATH is set to adjust .so searches
			// on macOS, DYLD_LIBRARY_PATH is set to adjust .dylib searches
			if (dllName.IndexOfAny([ '/', '\\', '.' ]) < 0)
			{
				dllName = PlatformFileName(dllName);
			}
			else if (OSTailoredCode.CurrentOS is OSTailoredCode.DistinctOS.macOS)
			{
				if (dllName.EndsWith(".dll.so", StringComparison.Ordinal))
					dllName = string.Concat(dllName.AsSpan(0, dllName.Length - 7), ".dylib");
				else if (dllName.EndsWith(".so", StringComparison.Ordinal))
					dllName = string.Concat(dllName.AsSpan(0, dllName.Length - 3), ".dylib");
			}
			_p = OSTailoredCode.LinkedLibManager.LoadOrThrow(dllName);
			HasLimitedLifetime = hasLimitedLifetime;
			if (!hasLimitedLifetime) GC.SuppressFinalize(this);
		}

		public IntPtr GetProcAddrOrZero(string entryPoint) => OSTailoredCode.LinkedLibManager.GetProcAddrOrZero(_p, entryPoint);

		public IntPtr GetProcAddrOrThrow(string entryPoint) => OSTailoredCode.LinkedLibManager.GetProcAddrOrThrow(_p, entryPoint);

		private void DisposeHelper()
		{
			if (!HasLimitedLifetime || _p == IntPtr.Zero) return;
			OSTailoredCode.LinkedLibManager.FreeByPtr(_p);
			_p = IntPtr.Zero;
		}

		public void Dispose()
		{
			DisposeHelper();
			GC.SuppressFinalize(this);
		}

		~DynamicLibraryImportResolver()
		{
			DisposeHelper();
		}
	}
}
