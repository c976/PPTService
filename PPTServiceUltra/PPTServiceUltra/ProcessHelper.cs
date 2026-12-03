using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PPTServiceUltra.Collection;

namespace PPTServiceUltra
{
	internal static class ProcessHelper
	{
		[Flags]
		private enum SnapshotFlags : uint
		{
			HeapList = 1u,
			Process = 2u,
			Thread = 4u,
			Module = 8u,
			Module32 = 0x10u,
			Inherit = 0x80000000u,
			All = HeapList | Process | Thread | Module | Module32,
			NoHeaps = 0x40000000u
		}

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
		private struct PROCESSENTRY32
		{
			private const int MAX_PATH = 260;

			internal uint dwSize;

			internal uint cntUsage;

			internal uint th32ProcessID;

			internal IntPtr th32DefaultHeapID;

			internal uint th32ModuleID;

			internal uint cntThreads;

			internal uint th32ParentProcessID;

			internal int pcPriClassBase;

			internal uint dwFlags;

			[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
			internal string szExeFile;
		}

		private const string PptName = "powerpnt.exe";

		private const string WppName = "wpp.exe";

		// 新版 WPS 可能用 wps.exe 统一承载演示窗口，不能再只认 wpp.exe。
		private const string WpsName = "wps.exe";

		private const string WppSimplifyName = "wpp";

		private const string WpsSimplifyName = "wps";

		private const string PptSimplifyName = "powerpnt";

		public static bool HasPowerPointProcess()
		{
			bool result = false;
			IntPtr intPtr = IntPtr.Zero;
			try
			{
				PROCESSENTRY32 lppe = new PROCESSENTRY32
				{
					dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32))
				};
				intPtr = CreateToolhelp32Snapshot(2u, 0u);
				if (!Process32First(intPtr, ref lppe))
				{
					throw new ApplicationException($"Failed with win32 error code {Marshal.GetLastWin32Error()}");
				}
				do
				{
					string text = lppe.szExeFile.ToLower();
					if (text == "powerpnt.exe" || text == WppName || text == WpsName)
					{
						result = true;
						break;
					}
				}
				while (Process32Next(intPtr, ref lppe));
			}
			catch (Exception innerException)
			{
				throw new ApplicationException("Can't get the process.", innerException);
			}
			finally
			{
				CloseHandle(intPtr);
			}
			return result;
		}

		/// <summary>是否有 WPS 演示进程（wpp.exe / 新版统一进程 wps.exe）在运行。用于识别 Office 与 WPS 共存时绑错应用。</summary>
		public static bool HasWppProcess()
		{
			try
			{
				return Process.GetProcessesByName(WppSimplifyName).Length > 0 ||
					Process.GetProcessesByName(WpsSimplifyName).Length > 0;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// 是否存在 WPS 放映窗口。新版 WPS 可能用 wps.exe 统一承载演示，
		/// 也可能仍是 wpp.exe；放映窗口的 MainWindowHandle 常为 0，所以枚举所有顶层窗口。
		/// COM 通道收不到 WPS 放映事件时，这是回退到 ROT 的可靠判据。
		/// </summary>
		public static bool HasWpsSlideShowWindow()
		{
			return FindWpsSlideShowWindow() != IntPtr.Zero;
		}

		/// <summary>
		/// 返回 WPS 放映窗口句柄；没有时返回 IntPtr.Zero。
		/// 判据与通用检测一致（IsSlideShowTitle，参照 ClassroomAnnotation）：
		/// 英文系统靠 "WPS Presentation Slide Show" 前缀，中文系统靠
		/// 「放映/播放」+ WPS/PowerPoint 前缀。纯中文包含式在英文系统上会失效。
		/// </summary>
		public static IntPtr FindWpsSlideShowWindow()
		{
			try
			{
				HashSet<uint> wpsPids = new HashSet<uint>();
				foreach (string name in new[] { WppSimplifyName, WpsSimplifyName })
				{
					foreach (Process process in Process.GetProcessesByName(name))
					{
						using (process)
						{
							wpsPids.Add((uint)process.Id);
						}
					}
				}
				if (wpsPids.Count == 0)
				{
					return IntPtr.Zero;
				}

				IntPtr found = IntPtr.Zero;
				EnumWindows(delegate(IntPtr handle, IntPtr parameter)
				{
					if (found != IntPtr.Zero || !WindowsApi.IsWindowVisible(handle))
					{
						return true;
					}
					uint pid;
					GetWindowThreadProcessId(handle, out pid);
					if (!wpsPids.Contains(pid))
					{
						return true;
					}
					int length = GetWindowTextLength(handle);
					StringBuilder text = new StringBuilder(length + 1);
					GetWindowText(handle, text, text.Capacity);
					string title = text.ToString();
					StringBuilder className = new StringBuilder(256);
					GetClassName(handle, className, className.Capacity);
					// 与通用检测同一套判据：标题 / 窗口类 / 全屏。
					bool titleMatch = IsSlideShowTitle(title);
					bool classMatch = IsSlideShowClassName(className.ToString());
					// 全屏判据必须排除「编辑窗口」：WPS/Office 编辑窗口最大化后尺寸接近全屏，
					// 会被误判成放映窗口；而 EnumWindows 取的是 Z 序最前的匹配者，
					// 编辑窗口一旦被抬到前面就会被当成放映窗口 → 工具栏绑到编辑窗口、层级锁死。
					bool fullScreenMatch = IsFullScreenSlideShowWindow(handle) &&
					!LooksLikeEditorWindow(title) &&
					(GetWindow(handle, GwOwner) != IntPtr.Zero || title.Length == 0);
					if (titleMatch || classMatch || fullScreenMatch)
					{
					found = handle;
					}
					return true;
				}, IntPtr.Zero);
				return found;
			}
			catch
			{
				// 进程窗口枚举失败不影响其它判据。
			}
			return IntPtr.Zero;
		}

		/// <summary>
		/// 放映窗口标题判定：沿用 839 版的包含式判据，多语言都能命中。
		/// 英文系统放映窗口标题含 "Slide Show"，中文系统含「放映/播放」。
		/// 注意：本函数只回答「是不是在放映」。
		/// 「是 Office 还是 WPS」不能靠标题区分（不同语言标题完全不同），
		/// 要靠窗口所属进程的可执行文件路径，见 GetSlideShowProcessPathByWindow。
		/// </summary>
		private static bool IsSlideShowTitle(string title)
		{
			if (string.IsNullOrEmpty(title))
			{
				return false;
			}
			string text = title.Trim();
			// 英文：WPS / PowerPoint 放映窗口标题。
			if (text.StartsWith("WPS Presentation Slide Show", StringComparison.OrdinalIgnoreCase) ||
				text.StartsWith("PowerPoint Slide Show", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			// 其它语言：含放映/播放关键字，且以 WPS / PowerPoint 开头。
			// 要求前缀是为了排除 WPS 编辑窗口（「演示文稿1 - WPS 演示」）
			// 与 Office 新建文件窗口。
			bool hasSlideKeyword = text.IndexOf("放映", StringComparison.Ordinal) >= 0 ||
				text.IndexOf("播放", StringComparison.Ordinal) >= 0;
			bool hasAppPrefix = text.StartsWith("WPS", StringComparison.OrdinalIgnoreCase) ||
				text.StartsWith("PowerPoint", StringComparison.OrdinalIgnoreCase);
			return hasSlideKeyword && hasAppPrefix && !IsPresenterTitle(text);
		}

		/// <summary>
		/// 是否像「演示程序的编辑窗口」而不是放映窗口。
		/// WPS 编辑窗口标题形如「演示文稿1 - WPS 演示」，Office 编辑窗口形如
		/// 「Microsoft PowerPoint - 演示文稿1」，都不含放映/播放关键字。
		/// 编辑窗口最大化后尺寸接近全屏，会让「全屏」判据误判成放映窗口，
		/// 再叠加 EnumWindows 取 Z 序最前匹配者，就会把编辑窗口当成放映窗口，
		/// 导致工具栏被绑到编辑窗口、层级错乱且焦点锁死。
		/// </summary>
		private static bool LooksLikeEditorWindow(string title)
		{
			if (string.IsNullOrEmpty(title))
			{
				// 无标题的窗口可能是 Office 新建文件窗口，同样按编辑窗口处理。
				return true;
			}
			string text = title.Trim();
			bool hasSlideKeyword = text.IndexOf("放映", StringComparison.Ordinal) >= 0 ||
				text.IndexOf("播放", StringComparison.Ordinal) >= 0 ||
				text.IndexOf("Slide Show", StringComparison.OrdinalIgnoreCase) >= 0;
			return !hasSlideKeyword;
		}

		/// <summary>演讲者视图标题判定，参照 ClassroomAnnotation 的 Native.IsPresenter。</summary>
		private static bool IsPresenterTitle(string title)
		{
			if (string.IsNullOrEmpty(title))
			{
				return false;
			}
			return title.IndexOf("Presenter View", StringComparison.OrdinalIgnoreCase) >= 0 ||
				title.IndexOf("演讲者视图", StringComparison.Ordinal) >= 0 ||
				title.IndexOf("演示者视图", StringComparison.Ordinal) >= 0;
		}

		/// <summary>
		/// 放映窗口类名判定：只认 Office 放映窗口的 screenClass。
		/// 不能用宽泛的 slide/show 关键字——WPS 放映、编辑、logo 屏都用 Qt5QWindowIcon，
		/// 而 Office/WPS 的普通文档窗口也可能命中宽松关键字。
		/// </summary>
		private static bool IsSlideShowClassName(string className)
		{
			if (string.IsNullOrEmpty(className))
			{
				return false;
			}
			return className.IndexOf("screenClass", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		/// <summary>
		/// 按进程名判断窗口属于 Office 还是 WPS。
		/// Office 放映进程是 powerpnt；WPS 放映是 wpp，主程序是 wps / wpsoffice。
		/// 「是 Office 还是 WPS」只看进程名，与窗口标题语言无关——
		/// 标题在中文/英文系统下完全不同，靠标题区分必然出错。
		/// </summary>
		public static bool IsOfficeProcessName(string processName)
		{
			if (string.IsNullOrEmpty(processName))
			{
				return false;
			}
			return processName.Equals("powerpnt", StringComparison.OrdinalIgnoreCase);
		}

		public static bool IsWpsProcessName(string processName)
		{
			if (string.IsNullOrEmpty(processName))
			{
				return false;
			}
			string name = processName.ToLowerInvariant();
			return name == "wpp" || name == "wps" || name == "wpsoffice" || name == "wpscloud";
		}

		/// <summary>返回窗口所属进程的进程名；取不到时返回空串。</summary>
		public static string GetProcessNameByWindow(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero)
			{
				return string.Empty;
			}
			try
			{
				uint pid;
				GetWindowThreadProcessId(hwnd, out pid);
				if (pid == 0)
				{
					return string.Empty;
				}
				using (Process process = Process.GetProcessById((int)pid))
				{
					return process.ProcessName;
				}
			}
			catch
			{
				return string.Empty;
			}
		}

		/// <summary>
		/// 参考窗口检测方案：窗口矩形接近所在显示器全屏，或为有主窗口 Owner 的全屏弹出窗口。
		/// 用于放映窗口标题不含「放映」但占据整屏的情况。
		/// </summary>
		private static bool IsFullScreenSlideShowWindow(IntPtr handle)
		{
			try
			{
				Rect windowRect;
				if (!GetWindowRect(handle, out windowRect))
				{
					return false;
				}
				int width = windowRect.Right - windowRect.Left;
				int height = windowRect.Bottom - windowRect.Top;
				if (width <= 0 || height <= 0)
				{
					return false;
				}
				IntPtr monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
				if (monitor == IntPtr.Zero)
				{
					return false;
				}
				MonitorInfo info = new MonitorInfo();
				info.Size = Marshal.SizeOf(typeof(MonitorInfo));
				if (!GetMonitorInfo(monitor, ref info))
				{
					return false;
				}
				int monitorWidth = info.Monitor.Right - info.Monitor.Left;
				int monitorHeight = info.Monitor.Bottom - info.Monitor.Top;
				return monitorWidth > 0 && monitorHeight > 0 &&
					width >= monitorWidth * 0.9 && height >= monitorHeight * 0.9;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// 判断某个顶层窗口是否属于演示程序（PowerPoint / WPS / 统一 WPS 进程）。
		/// </summary>
		private static bool IsPresentationProcessId(uint pid)
		{
			if (pid == 0)
			{
				return false;
			}
			try
			{
				using (Process process = Process.GetProcessById((int)pid))
				{
					string name = process.ProcessName.ToLowerInvariant();
					return name == PptSimplifyName || name == WppSimplifyName || name == WpsSimplifyName;
				}
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// 判断某个顶层窗口是否是放映窗口（严格标题 / screenClass / 全屏）。
		/// </summary>
		private static bool IsSlideShowWindowHandle(IntPtr handle)
		{
			if (handle == IntPtr.Zero || !WindowsApi.IsWindowVisible(handle))
			{
				return false;
			}
			uint pid;
			GetWindowThreadProcessId(handle, out pid);
			if (!IsPresentationProcessId(pid))
			{
				return false;
			}
			int length = GetWindowTextLength(handle);
			StringBuilder text = new StringBuilder(Math.Max(1, length + 1));
			GetWindowText(handle, text, text.Capacity);
			string title = text.ToString();
			StringBuilder className = new StringBuilder(256);
			GetClassName(handle, className, className.Capacity);
				// 与通用检测同一套判据：标题 / 窗口类(screenClass) / 全屏(有 Owner 或空标题)。
				if (IsSlideShowTitle(title) || IsSlideShowClassName(className.ToString()))
				{
				return true;
				}
			return IsFullScreenSlideShowWindow(handle) &&
				(GetWindow(handle, GwOwner) != IntPtr.Zero || title.Length == 0);
		}

		/// <summary>
		/// 当前前台窗口所属演示程序的可执行文件路径；前台不是放映窗口时返回空串。
		/// WPS 与 Office 同时打开时，前台那个才是真正在放映的程序。
		/// </summary>
		public static string GetForegroundSlideShowProcessPath()
		{
			try
			{
				IntPtr foreground = WindowsApi.GetForegroundWindow();
				if (!IsSlideShowWindowHandle(foreground))
				{
					return string.Empty;
				}
				uint pid;
				GetWindowThreadProcessId(foreground, out pid);
				using (Process process = Process.GetProcessById((int)pid))
				{
					return process.MainModule.FileName;
				}
			}
			catch
			{
				return string.Empty;
			}
		}

		/// <summary>
		/// 返回任意演示程序（PowerPoint / WPS）的放映窗口句柄；没有时返回 IntPtr.Zero。
		/// 多软件共存时优先返回前台的那个放映窗口，避免取到另一个软件的窗口。
		/// </summary>
		public static IntPtr FindSlideShowWindow()
		{
			try
			{
				// 前台优先：WPS 与 Office 同时打开时，只有前台那个才是正在放映的。
				IntPtr foreground = WindowsApi.GetForegroundWindow();
				if (IsSlideShowWindowHandle(foreground))
				{
					return foreground;
				}

				HashSet<uint> pptPids = new HashSet<uint>();
				foreach (string name in new[] { PptSimplifyName, WppSimplifyName, WpsSimplifyName })
				{
					foreach (Process process in Process.GetProcessesByName(name))
					{
						using (process)
						{
							pptPids.Add((uint)process.Id);
						}
					}
				}
				if (pptPids.Count == 0)
				{
					return IntPtr.Zero;
				}

				IntPtr found = IntPtr.Zero;
				EnumWindows(delegate(IntPtr handle, IntPtr parameter)
				{
					if (found != IntPtr.Zero || !WindowsApi.IsWindowVisible(handle))
					{
						return true;
					}
					uint pid;
					GetWindowThreadProcessId(handle, out pid);
					if (!pptPids.Contains(pid))
					{
						return true;
					}
					int length = GetWindowTextLength(handle);
					StringBuilder text = new StringBuilder(length + 1);
					GetWindowText(handle, text, text.Capacity);
					string title = text.ToString();
					StringBuilder className = new StringBuilder(256);
					GetClassName(handle, className, className.Capacity);
					// 839 版的三判据：标题 / 窗口类(screenClass) / 全屏。
					// 类名只认 screenClass，避免 WPS 编辑窗口与 logo 屏（Qt5QWindowIcon）误判；
					// 全屏必须「有 Owner 或标题为空」，避免 Office 新建文件窗口误判；
					// 并且必须排除「编辑窗口」：WPS/Office 编辑窗口最大化后接近全屏，
					// 会被误判成放映窗口；EnumWindows 取 Z 序最前的匹配者，
					// 编辑窗口被抬到前面时就会被当成放映窗口 → 工具栏绑到编辑窗口、层级锁死。
					bool titleMatch = IsSlideShowTitle(title);
					bool classMatch = IsSlideShowClassName(className.ToString());
					bool fullScreenMatch = IsFullScreenSlideShowWindow(handle) &&
					!LooksLikeEditorWindow(title) &&
					(GetWindow(handle, GwOwner) != IntPtr.Zero || title.Length == 0);
					if (titleMatch || classMatch || fullScreenMatch)
					{
						found = handle;
					}
					return true;
				}, IntPtr.Zero);
				return found;
			}
			catch
			{
				// 进程窗口枚举失败不影响其它判据。
			}
			return IntPtr.Zero;
		}

		/// <summary>返回放映窗口所属进程的可执行文件路径；取不到时返回 null。</summary>
		public static string GetSlideShowProcessPath()
		{
			try
			{
				IntPtr hwnd = FindSlideShowWindow();
				if (hwnd == IntPtr.Zero)
				{
					return null;
				}
				uint pid;
				GetWindowThreadProcessId(hwnd, out pid);
				if (pid == 0)
				{
					return null;
				}
				using (Process process = Process.GetProcessById((int)pid))
				{
					return process.MainModule.FileName;
				}
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// 从可执行文件版本资源里提取 Office 版本信息（如 16.0 / 17.0）。
		/// ROT / 窗口检测通道拿不到 Application.Version 时用它补齐，避免 Office 被误判成未知程序。
		/// </summary>
		public static string GetPowerPointVersionInfo(string path)
		{
			try
			{
				if (string.IsNullOrWhiteSpace(path))
				{
					return string.Empty;
				}
				FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
				string version = info.FileVersion;
				if (string.IsNullOrWhiteSpace(version))
				{
					version = info.ProductVersion;
				}
				if (string.IsNullOrWhiteSpace(version))
				{
					return string.Empty;
				}
				System.Text.RegularExpressions.Match match =
					System.Text.RegularExpressions.Regex.Match(version, @"^(\d+\.\d+)");
				return match.Success ? match.Groups[1].Value : string.Empty;
			}
			catch
			{
				return string.Empty;
			}
		}

		/// <summary>返回放映窗口所属进程的版本信息（如 16.0 / 17.0）。</summary>
		public static string GetSlideShowProcessVersionInfo()
		{
			return GetPowerPointVersionInfo(GetSlideShowProcessPath());
		}

		/// <summary>
		/// ROT 通道使用的版本识别：优先 Application.Path/Version，缺失时从可执行文件版本补齐。
		/// </summary>
		public static void UpdatePptVersionFromApplication(string appPath, string appVersion)
		{
			if (string.IsNullOrWhiteSpace(appPath))
			{
				return;
			}
			if (string.IsNullOrWhiteSpace(appVersion))
			{
				appVersion = GetPowerPointVersionInfo(appPath);
			}
			if (string.IsNullOrWhiteSpace(appVersion))
			{
				appVersion = GetSlideShowProcessVersionInfo();
			}
			PptVersionManager.UpdatePptApplicationInfo(appPath, appVersion);
		}

		// 当前这场放映所属进程的可执行文件路径：由各驱动在命中放映窗口时写入，
		// 供翻页按钮布局判断使用（Office → 底部，WPS → 两侧）。
		private static string _currentShowProcessPath = string.Empty;
		// 当前这场放映的窗口句柄与进程名：区分 Office / WPS 靠进程名，与标题语言无关。
		private static IntPtr _currentShowWindow = IntPtr.Zero;
		private static string _currentShowProcessName = string.Empty;

		/// <summary>记录当前放映窗口，同时记下它的进程名与可执行文件路径。</summary>
		public static void SetCurrentShowWindow(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			_currentShowWindow = hwnd;
			_currentShowProcessName = GetProcessNameByWindow(hwnd);
			string path = GetSlideShowProcessPathByWindow(hwnd);
			if (!string.IsNullOrWhiteSpace(path))
			{
				_currentShowProcessPath = path;
			}
		}

		public static IntPtr GetCurrentShowWindow()
		{
			return _currentShowWindow;
		}

		public static void SetCurrentShowProcessPathByWindow(IntPtr hwnd)
		{
			SetCurrentShowWindow(hwnd);
		}

		/// <summary>返回指定窗口所属进程的可执行文件路径；取不到时返回空串。</summary>
		public static string GetSlideShowProcessPathByWindow(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero)
			{
				return string.Empty;
			}
			try
			{
				uint pid;
				GetWindowThreadProcessId(hwnd, out pid);
				if (pid == 0)
				{
					return string.Empty;
				}
				using (Process process = Process.GetProcessById((int)pid))
				{
					return process.MainModule.FileName;
				}
			}
			catch
			{
				// 取不到时返回空串。
			}
			return string.Empty;
		}

		public static void SetCurrentShowProcessPath(string path)
		{
			if (!string.IsNullOrWhiteSpace(path))
			{
				_currentShowProcessPath = path;
			}
		}

		public static string GetCurrentShowProcessPath()
		{
			return _currentShowProcessPath;
		}

		/// <summary>放映结束时清掉当前放映进程，避免影响下一场。</summary>
		public static void ClearCurrentShowProcessPath()
		{
			_currentShowProcessPath = string.Empty;
			_currentShowWindow = IntPtr.Zero;
			_currentShowProcessName = string.Empty;
		}

		/// <summary>
		/// 当前这场放映是否是 Office 2016 及以上（决定翻页按钮在底部还是两侧）。
		/// 「是 Office 还是 WPS」按**进程名**判定（powerpnt=Office，wpp/wps=WPS），
		/// 与窗口标题语言无关；标题只用来判断「是不是在放映」。
		/// </summary>
		public static bool IsShowOffice2016OrLater()
		{
			try
			{
				// 1) 已记录的放映窗口（各驱动在 ShowBegin 前写入）。
				string processName = _currentShowProcessName;
				string path = _currentShowProcessPath;
				if (string.IsNullOrWhiteSpace(processName))
				{
					// 2) 前台放映窗口：WPS 与 Office 同时打开时，前台那个才是正在放映的。
					IntPtr foreground = WindowsApi.GetForegroundWindow();
					processName = GetProcessNameByWindow(foreground);
					path = GetSlideShowProcessPathByWindow(foreground);
				}
				if (!string.IsNullOrWhiteSpace(processName))
				{
					if (IsWpsProcessName(processName))
					{
						return false;
					}
					if (IsOfficeProcessName(processName))
					{
						if (string.IsNullOrWhiteSpace(path))
						{
							path = GetSlideShowProcessPath();
						}
						string version = GetPowerPointVersionInfo(path);
						if (!string.IsNullOrWhiteSpace(version))
						{
							int major;
							if (int.TryParse(version.Split('.')[0], out major))
							{
								return major >= 16;
							}
							return true;
						}
						return true;
					}
					// 其它演示程序按两侧处理。
					return false;
				}
				if (!string.IsNullOrWhiteSpace(path))
				{
					// 进程名取不到时退回路径判断。
					string lower = path.ToLowerInvariant();
					if (lower.Contains("wpp") || lower.Contains("wps") || lower.Contains("kingsoft"))
					{
						return false;
					}
					if (lower.Contains("powerpoint") || lower.Contains("microsoft"))
					{
						string version = GetPowerPointVersionInfo(path);
						if (!string.IsNullOrWhiteSpace(version))
						{
							int major;
							if (int.TryParse(version.Split('.')[0], out major))
							{
								return major >= 16;
							}
							return true;
						}
						return true;
					}
					return false;
				}
			}
			catch
			{
				// 取不到进程时回退到全局状态。
			}
			return PptVersionManager.IsOffice2016OrLater;
		}

		/// <summary>
		/// ROT窗口检测 / 窗口事件检测共用的版本识别：以真实放映窗口进程为准。
		/// </summary>
		public static void UpdatePptVersionFromSlideShowProcess()
		{
			string path = GetSlideShowProcessPath();
			if (string.IsNullOrWhiteSpace(path))
			{
				return;
			}
			string version = GetPowerPointVersionInfo(path);
			if (string.IsNullOrWhiteSpace(version))
			{
				version = GetSlideShowProcessVersionInfo();
			}
			PptVersionManager.UpdatePptApplicationInfo(path, version);
		}

		/// <summary>
		/// 用驱动实际命中的放映窗口句柄识别版本，避免二次枚举时命中别的演示程序窗口
		/// （Office/WPS 共存时尤其容易把 Office 放映识别成 WPS 后台窗口）。
		/// </summary>
		public static void UpdatePptVersionFromSlideShowWindow(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			try
			{
				uint pid;
				GetWindowThreadProcessId(hwnd, out pid);
				if (pid == 0)
				{
					return;
				}
				using (Process process = Process.GetProcessById((int)pid))
				{
					string path = process.MainModule.FileName;
					string version = GetPowerPointVersionInfo(path);
					if (string.IsNullOrWhiteSpace(version))
					{
						version = GetSlideShowProcessVersionInfo();
					}
					PptVersionManager.UpdatePptApplicationInfo(path, version);
				}
			}
			catch
			{
				// 取进程路径失败时保留上次识别结果。
			}
		}

		/// <summary>返回 WPS 放映窗口所属进程的可执行文件路径；取不到时返回 null。</summary>
		public static string GetWpsSlideShowProcessPath()
		{
			try
			{
				IntPtr hwnd = FindWpsSlideShowWindow();
				if (hwnd == IntPtr.Zero)
				{
					return null;
				}
				uint pid;
				GetWindowThreadProcessId(hwnd, out pid);
				if (pid == 0)
				{
					return null;
				}
				using (Process process = Process.GetProcessById((int)pid))
				{
					return process.MainModule.FileName;
				}
			}
			catch
			{
				return null;
			}
		}

		/// <summary>前台窗口是否属于 WPS（wpp/wps）。比"进程存在"更精准，避免 WPS 后台常驻时误切通道。</summary>
		public static bool IsWppForeground()
		{
			try
			{
				IntPtr front = WindowsApi.GetForegroundWindow();
				if (front == IntPtr.Zero)
				{
					return false;
				}
				uint pid;
				GetWindowThreadProcessId(front, out pid);
				if (pid == 0)
				{
					return false;
				}
				using (Process proc = Process.GetProcessById((int)pid))
				{
					string name = proc.ProcessName.ToLowerInvariant();
					return name.StartsWith("wpp", StringComparison.Ordinal) ||
						name.StartsWith("wps", StringComparison.Ordinal);
				}
			}
			catch
			{
				return false;
			}
		}

		[DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

		private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

		[StructLayout(LayoutKind.Sequential)]
		private struct Rect
		{
			public int Left;
			public int Top;
			public int Right;
			public int Bottom;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct MonitorInfo
		{
			public int Size;
			public Rect Monitor;
			public Rect WorkArea;
			public uint Flags;
		}

		private const uint MonitorDefaultToNearest = 2;
		private const uint GwOwner = 4;

		[DllImport("user32.dll")]
		private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowTextLength(IntPtr handle);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maxCount);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetClassName(IntPtr handle, StringBuilder className, int maxCount);

		[DllImport("user32.dll")]
		private static extern IntPtr GetWindow(IntPtr handle, uint command);

		[DllImport("user32.dll")]
		private static extern bool GetWindowRect(IntPtr handle, out Rect rect);

		[DllImport("user32.dll")]
		private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

		public static void TryKillWppProcess()
		{
			Process[] processesByName = Process.GetProcessesByName("wpp");
			if (processesByName.Length == 1)
			{
				Process[] array = processesByName;
				for (int i = 0; i < array.Length; i++)
				{
					array[i].Kill();
				}
			}
		}

		[DllImport("kernel32", CharSet = CharSet.Auto, SetLastError = true)]
		private static extern IntPtr CreateToolhelp32Snapshot([In] uint dwFlags, [In] uint th32ProcessID);

		[DllImport("kernel32", CharSet = CharSet.Auto, SetLastError = true)]
		private static extern bool Process32First([In] IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

		[DllImport("kernel32", CharSet = CharSet.Auto, SetLastError = true)]
		private static extern bool Process32Next([In] IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

		[DllImport("kernel32", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CloseHandle([In] IntPtr hObject);
	}
}
