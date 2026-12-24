using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace PPTServiceUltra
{
	public class WindowsApi
	{
		public delegate bool EnumWindowProc(IntPtr hWnd, IntPtr parameter);

		[StructLayout(LayoutKind.Sequential)]
		public class SpDevinfoData
		{
			public int cbSize = Marshal.SizeOf(typeof(SpDevinfoData));

			public Guid classGuid = Guid.Empty;

			public int devInst;

			public int reserved;
		}

		public class Flagsandattributes
		{
			public const uint FileFlagWriteThrough = 2147483648u;

			public const uint FileFlagOverlapped = 1073741824u;

			public const uint FileFlagNoBuffering = 536870912u;

			public const uint FileFlagRandomAccess = 268435456u;

			public const uint FileFlagSequentialScan = 134217728u;

			public const uint FileFlagDeleteOnClose = 67108864u;

			public const uint FileFlagBackupSemantics = 33554432u;

			public const uint FileFlagPosixSemantics = 16777216u;

			public const uint FileFlagOpenReparsePoint = 2097152u;

			public const uint FileFlagOpenNoRecall = 1048576u;

			public const uint FileFlagFirstPipeInstance = 524288u;
		}

		public class SetWindowPosFlags
		{
			public const short SwpNomove = 2;

			public const short SwpNosize = 1;

			public const short SwpNozorder = 4;

			public const int SwpShowwindow = 64;
		}

		public class MouseFlages
		{
			public const int VkLbutton = 1;

			public const int MouseeventfLeftdown = 2;

			public const int MouseeventfLeftup = 4;

			public const int MouseeventfAbsolute = 32768;
		}

		[StructLayout(LayoutKind.Sequential, Pack = 2)]
		internal struct SpDeviceInterfaceDetailData
		{
			internal int cbSize;

			internal short devicePath;
		}

		internal struct SpDeviceInterfaceData
		{
			public int CbSize;

			public Guid InterfaceClassGuid;

			public int Flags;

			public int Reserved;
		}

		public class Creationdisposition
		{
			public const uint CreateNew = 1u;

			public const uint CreateAlways = 2u;

			public const uint OpenExisting = 3u;

			public const uint OpenAlways = 4u;

			public const uint TruncateExisting = 5u;
		}

		public class Desiredaccess
		{
			public const uint GenericRead = 2147483648u;

			public const uint GenericWrite = 1073741824u;

			public const uint GenericExecute = 536870912u;

			public const uint GenericAll = 268435456u;
		}

		public class WindowFlags
		{
			public const uint WsExLayered = 524288u;

			public const int WsExTransparent = 32;

			public const int GwlExstyle = -20;

			/// <summary>WS_EX_TOOLWINDOW：从 Alt+Tab / 任务栏中隐藏。</summary>
			public const uint WsExToolWindow = 128u;

			/// <summary>WS_EX_APPWINDOW：若存在会强制出现在 Alt+Tab，需清掉。</summary>
			public const uint WsExAppWindow = 262144u;

			/// <summary>WS_EX_TOPMOST：全局置顶。批注层不再使用，否则会盖住用户其它窗口。</summary>
			public const uint WsExTopmost = 8u;

			/// <summary>WS_EX_NOACTIVATE：窗口不通过鼠标点击获得前台激活态（不抢 PPT 焦点）。</summary>
			public const uint WsExNoActivate = 134217728u;

			/// <summary>WM_SYSCOMMAND 的关闭命令（系统菜单 / 标题栏关闭 / 任务栏）。</summary>
			public const int WmSysCommand = 274;

			public const int ScClose = 61536;

			/// <summary>WM_CLOSE：其它进程或任务管理器「结束任务」发的常规关闭。</summary>
			public const int WmClose = 16;

			/// <summary>系统注销 / 关机，此时必须放行，否则会卡住系统退出。</summary>
			public const int WmQueryEndSession = 17;

			public const int WmEndSession = 22;
		}

		[DllImport("hid.dll")]
		private static extern void HidD_GetHidGuid(ref Guid hidGuid);

		[DllImport("hid.dll")]
		private static extern bool HidD_GetAttributes(IntPtr hidDeviceObject, out HiddAttributes attributes);

		[DllImport("hid.dll")]
		private static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

		[DllImport("hid.dll")]
		private static extern uint HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

		[DllImport("hid.dll")]
		private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

		[DllImport("gdi32.dll")]
		public static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

		/// <summary>
		/// 取屏幕设备上下文（hWnd 传 IntPtr.Zero 表示整个虚拟桌面）。
		/// 配 GetDeviceCaps(DESKTOPHORZRES/DESKTOPVERTRES) 取**真实物理像素**分辨率：
		/// 该数值不受进程 DPI 虚拟化影响，DPI 不感知进程里 GetSystemMetrics 返回
		/// 的是虚拟化逻辑值（如 1920x1080@125% 报 1536x864），只有这里报 1920x1080。
		/// 用完必须 ReleaseDC(IntPtr.Zero, hdc)。
		/// </summary>
		[DllImport("user32.dll")]
		public static extern IntPtr GetDC(IntPtr hWnd);

		/// <summary>GetDeviceCaps 索引：整个虚拟桌面的物理宽/高（像素）。</summary>
		public const int DesktopHorzRes = 118;
		public const int DesktopVertRes = 117;

		[DllImport("setupapi.dll", SetLastError = true)]
		private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, uint enumerator, IntPtr hwndParent, Digcf flags);

		[DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
		private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

		[DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
		private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, int deviceInterfaceDetailDataSize, ref int requiredSize, SpDevinfoData deviceInfoData);

		[DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
		private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

		[DllImport("kernel32.dll", SetLastError = true)]
		internal static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, uint securityAttributes, uint creationDisposition, uint flagsAndAttributes, int hTemplateFile);

		[DllImport("Kernel32.dll")]
		internal static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, ref uint lpNumberOfBytesRead, IntPtr lpOverlapped);

		[DllImport("Kernel32.dll")]
		internal static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, ref uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

		[DllImport("kernel32.dll")]
		internal static extern bool CloseHandle(IntPtr hObject);

		[DllImport("user32.dll", CharSet = CharSet.Auto)]
		public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		internal static extern bool GetWindowRect(HandleRef hWnd, out WindowRect lpRect);

		/// <summary>层级重挂用：激活指定窗口。</summary>
		[DllImport("user32.dll")]
		public static extern IntPtr SetActiveWindow(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern IntPtr SetWindowPos(IntPtr hWnd, int hWndInsertAfter, int x, int y, int cx, int cy, int wFlags);

		/// <summary>hWndInsertAfter 传 HWND 句柄（如把本窗口插到 owner 之上）的版本。
		/// 与上一重载仅第 2 参数类型不同（IntPtr vs int），构成重载。</summary>
		[DllImport("user32.dll", EntryPoint = "SetWindowPos")]
		public static extern IntPtr SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, int wFlags);

		/// <summary>判断 HWND 是否仍有效（放映窗口关闭后要及时解除 Owner 关系）。</summary>
		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool IsWindow(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern IntPtr GetForegroundWindow();

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

		/// <summary>
		/// 精准判断当前是否有 Windows 标准弹出菜单（类名 #32768）处于可见状态。
		/// PowerPoint/WPS 放映时右键弹出的原生菜单就是这种窗口。
		/// 用于区分「右键菜单导致的假 ShowEnd」与「真正结束放映」：
		/// 菜单开着时不该清批注笔迹。
		/// </summary>
		public static bool IsPopupMenuOpen()
		{
			IntPtr fg = GetForegroundWindow();
			if (fg != IntPtr.Zero)
			{
				StringBuilder cls = new StringBuilder(64);
				GetClassName(fg, cls, cls.Capacity);
				if (string.Equals(cls.ToString(), "#32768", StringComparison.Ordinal))
				{
					return true;
				}
			}
			// 菜单窗口有时不是前台（例如子菜单/带拥有者），再枚举顶层窗口兜底。
			bool found = false;
			EnumWindows(delegate(IntPtr hWnd, IntPtr parameter)
			{
				if (!IsWindowVisible(hWnd))
				{
					return true;
				}
				StringBuilder cls = new StringBuilder(64);
				GetClassName(hWnd, cls, cls.Capacity);
				if (string.Equals(cls.ToString(), "#32768", StringComparison.Ordinal))
				{
					found = true;
					return false;
				}
				return true;
			}, IntPtr.Zero);
			return found;
		}

		[DllImport("user32.dll")]
		private static extern bool EnumWindows(EnumWindowProc lpEnumFunc, IntPtr lParam);

		/// <summary>
		/// GetSystemMetrics 的指标编号。放大镜用它取虚拟屏幕的**物理像素**矩形。
		/// </summary>
		public enum ScreenMetrics
		{
			SmCXScreen = 0,
			SmCYScreen = 1,
			SmXVirtualScreen = 76,
			SmYVirtualScreen = 77,
			SmCXVirtualScreen = 78,
			SmCYVirtualScreen = 79
		}

		/// <summary>
		/// 取系统指标。DPI 感知的进程里返回的是**物理像素**（不受 DPI 虚拟化影响），
		/// 可用于 BitBlt 这类需要真实像素坐标的场合。
		/// </summary>
		[DllImport("user32.dll")]
		public static extern int GetSystemMetrics(ScreenMetrics nIndex);

		/// <summary>
		/// 返回指定窗口链上最后一个活动的弹出窗口；该窗口没有弹出窗口时返回它自身。
		/// 用来判断演示程序是否弹了模态对话框（如 WPS 结束放映时问「是否保留笔迹」）。
		/// </summary>
		[DllImport("user32.dll")]
		public static extern IntPtr GetLastActivePopup(IntPtr hWnd);

		/// <summary>该窗口链上是否有活动的弹出窗口（模态对话框等）。</summary>
		public static bool HasActivePopup(IntPtr hWnd)
		{
			if (hWnd == IntPtr.Zero)
			{
				return false;
			}
			try
			{
				IntPtr popup = GetLastActivePopup(hWnd);
				return popup != IntPtr.Zero && popup != hWnd;
			}
			catch
			{
				return false;
			}
		}

		[DllImport("user32", EntryPoint = "mouse_event")]
		public static extern int Mouse_event(int dwFlags, int dx, int dy, int cButtons, int dwExtraInfo);

		[DllImport("user32.dll")]
		public static extern bool GetCursorPos(out MousePoint lpPoint);

		[DllImport("user32.dll")]
		public static extern bool SetCursorPos(int x, int y);

		[DllImport("user32.dll")]
		public static extern int GetKeyState(int nVirtKey);

		[DllImport("user32.dll")]
		public static extern bool SetForegroundWindow(IntPtr hWnd);

		[DllImport("user32.dll")]
		public static extern int IsIconic(IntPtr hwnd);

		[DllImport("user32.dll")]
		public static extern bool IsWindowVisible(IntPtr hwnd);

		[DllImport("user32.dll")]
		public static extern int WindowFromPoint(int xPoint, int yPoint);

		[DllImport("user32.Dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		public static extern bool EnumChildWindows(IntPtr parentHandle, EnumWindowProc callback, IntPtr lParam);

		[DllImport("user32.dll")]
		public static extern int SendMessage(IntPtr hwnd, int wMsg, int wParam, int lParam);

		[DllImport("user32.dll")]
		public static extern bool PostMessage(IntPtr hwnd, int msg, uint wParam, uint lParam);

		[DllImport("user32")]
		public static extern uint SetWindowLong(IntPtr hwnd, int nIndex, uint dwNewLong);

		[DllImport("user32")]
		public static extern uint GetWindowLong(IntPtr hwnd, int nIndex);

		[DllImport("gdi32.dll")]
		public static extern bool DeleteDC([In] IntPtr hdc);

		[DllImport("gdi32.dll")]
		public static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSource, int xSrc, int ySrc, CopyPixelOperation rop);

		[DllImport("gdi32.dll", SetLastError = true)]
		public static extern IntPtr SelectObject([In] IntPtr hdc, [In] IntPtr hgdiobj);

		[DllImport("gdi32.dll")]
		public static extern IntPtr CreateCompatibleBitmap([In] IntPtr hdc, int nWidth, int nHeight);

		[DllImport("gdi32.dll", SetLastError = true)]
		public static extern IntPtr CreateCompatibleDC([In] IntPtr hdc);

		[DllImport("user32.dll")]
		public static extern IntPtr GetWindowDC(IntPtr hWnd);

		[DllImport("User32.dll")]
		public static extern int SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll")]
		public static extern int SetWindowLong(IntPtr window, int index, int value);

		[DllImport("user32.dll", CharSet = CharSet.Auto)]
		public static extern bool GetCursorPos(out System.Windows.Point pt);

		[DllImport("User32.dll")]
		public static extern int FindWindow(string lpClassName, string lpWindowName);

		[DllImport("user32.dll")]
		public static extern bool ReleaseDC(IntPtr hWnd, IntPtr hDc);

		[DllImport("user32.dll")]
		public static extern bool ReleaseCapture();

		[DllImport("user32.dll")]
		public static extern IntPtr GetDesktopWindow();

		[DllImport("user32.dll")]
		public static extern IntPtr WindowFromPoint(MousePoint point);

		[DllImport("gdi32.dll")]
		public static extern bool DeleteObject(IntPtr ptr);

		[DllImport("user32.dll", SetLastError = true)]
		public static extern IntPtr GetWindow(IntPtr hWnd, GetWindowCmd uCmd);

		[DllImport("user32.dll", EntryPoint = "SystemParametersInfo", SetLastError = true)]
		public static extern bool SystemParametersInfoSet(uint action, uint uiParam, uint vparam, uint init);

		[DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
		public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

		internal static void GetDeviceGuid(ref Guid hidGuid)
		{
			HidD_GetHidGuid(ref hidGuid);
		}

		internal static IntPtr GetClassDevOfHandle(Guid hidGuid)
		{
			return SetupDiGetClassDevs(ref hidGuid, 0u, IntPtr.Zero, Digcf.DigcfPresent | Digcf.DigcfDeviceinterface);
		}

		internal static bool GetEnumDeviceInterfaces(IntPtr hidInfoSet, ref Guid hidGuid, uint index, ref SpDeviceInterfaceData interfaceInfo)
		{
			return SetupDiEnumDeviceInterfaces(hidInfoSet, IntPtr.Zero, ref hidGuid, index, ref interfaceInfo);
		}

		internal static bool GetDeviceInterfaceDetail(IntPtr hidInfoSet, ref SpDeviceInterfaceData interfaceInfo, IntPtr pDetail, ref int buffsize)
		{
			return SetupDiGetDeviceInterfaceDetail(hidInfoSet, ref interfaceInfo, pDetail, buffsize, ref buffsize, null);
		}

		internal static void DestroyDeviceInfoList(IntPtr hidInfoSet)
		{
			SetupDiDestroyDeviceInfoList(hidInfoSet);
		}

		internal static IntPtr CreateDeviceFile(string device)
		{
			return CreateFile(device, 3221225472u, 0u, 0u, 3u, 1073741824u, 0);
		}

		internal static void SetPopupParameter()
		{
			SystemParametersInfoSet(28u, 0u, 0u, 0u);
		}

		public static List<IntPtr> GetChildWindows(IntPtr parent)
		{
			List<IntPtr> list = new List<IntPtr>();
			GCHandle value = GCHandle.Alloc(list);
			try
			{
				EnumWindowProc callback = EnumWindow;
				EnumChildWindows(parent, callback, GCHandle.ToIntPtr(value));
			}
			finally
			{
				if (value.IsAllocated)
				{
					value.Free();
				}
			}
			list.Add(parent);
			return list;
		}

		private static bool EnumWindow(IntPtr handle, IntPtr pointer)
		{
			List<IntPtr> obj = GCHandle.FromIntPtr(pointer).Target as List<IntPtr>;
			if (obj == null)
			{
				throw new InvalidCastException("GCHandle Target could not be cast as List<IntPtr>");
			}
			obj.Add(handle);
			return true;
		}

		internal static void GetDeviceAttribute(IntPtr device, out HiddAttributes attributes)
		{
			HidD_GetAttributes(device, out attributes);
		}

		internal static void GetPreparseData(IntPtr device, out IntPtr preparseData)
		{
			HidD_GetPreparsedData(device, out preparseData);
		}

		internal static void GetCaps(IntPtr preparseData, out HidpCaps caps)
		{
			HidP_GetCaps(preparseData, out caps);
		}

		internal static void FreePreparseData(IntPtr preparseData)
		{
			HidD_FreePreparsedData(preparseData);
		}
	}

	/// <summary>
	/// 放映期输入法门控：放映时把 UI 线程键盘布局切到英文（00000409），
	/// 防止翻页笔偶发字母键触发中文输入法组合、弹出候选框卡住翻页；
	/// 进入保存框等需要打字的场景时临时恢复用户原输入法，关闭后再切回英文；
	/// 放映结束还原用户原布局。只作用于本进程 UI 线程，不改动系统全局输入法。
	/// </summary>
	public static class ImeController
	{
		// 放映期用 WPF 原生附加属性 InputMethod.SetIsInputMethodEnabled(element, false)
		// 对本程序窗口禁用 IME：不碰系统键盘布局（避免 Win8+ 切布局把系统钉死在美式键盘）、
		// 不碰 PPT/WPS 进程、不依赖美式键盘、不需要全局钩子或 HWND 枚举。
		// 保存框等需要输入文本的场景通过 EnterTyping/LeaveTyping 临时恢复。
		// 设置开关「放映时禁用输入法」，默认启用。
		private static bool _optionEnabled = true;
		private static bool _inShow;
		private static bool _enabled;
		private static int _typingDepth;
		// 被禁用元素 -> 禁用前的本地值（UnsetValue 表示原本未显式设置，恢复时 ClearValue）
		private static readonly Dictionary<DependencyObject, object> _savedLocalValues = new Dictionary<DependencyObject, object>();

		/// <summary>本程序需要禁用 IME 的 WPF 窗口（工具栏 + 独立批注窗口）；动态获取，不缓存。</summary>
		private static IEnumerable<DependencyObject> GetSelfElements()
		{
			MainWindow main = ViewHelper.MainWindow;
			if (main != null)
			{
				yield return main;
			}
			PptAnnotationWindow board = AnnotationController.AnnotationWindow;
			if (board != null)
			{
				yield return board;
			}
		}

		private static void DisableSelf()
		{
			foreach (DependencyObject el in GetSelfElements())
			{
				if (_savedLocalValues.ContainsKey(el)) continue;
				try
				{
					object local = el.ReadLocalValue(InputMethod.IsInputMethodEnabledProperty);
					_savedLocalValues[el] = local;
					InputMethod.SetIsInputMethodEnabled(el, false);
				}
				catch { }
			}
		}

		private static void RestoreSelf()
		{
			try
			{
				foreach (KeyValuePair<DependencyObject, object> kv in _savedLocalValues)
				{
					try
					{
						if (kv.Value == DependencyProperty.UnsetValue)
						{
							kv.Key.ClearValue(InputMethod.IsInputMethodEnabledProperty);
						}
						else
						{
							kv.Key.SetValue(InputMethod.IsInputMethodEnabledProperty, kv.Value);
						}
					}
					catch { }
				}
			}
			catch { }
			finally
			{
				_savedLocalValues.Clear();
			}
		}

		/// <summary>放映中被 UpdateTimer 周期调用：补挂新创建的批注窗口（ShowBegin 时尚未创建）。</summary>
		public static void EnsureDisabled()
		{
			if (!_enabled || _typingDepth > 0) return;
			DisableSelf();
		}

		/// <summary>设置开关变更：放映中即时生效（关→恢复，开→禁用），支持反复切换。</summary>
		public static void SetOptionEnabled(bool enabled)
		{
			_optionEnabled = enabled;
			if (!_inShow) return;
			if (!enabled && _enabled)
			{
				RestoreSelf();
				_enabled = false;
			}
			else if (enabled && !_enabled)
			{
				_enabled = true;
				DisableSelf();
			}
		}

		/// <summary>放映开始：对本程序窗口禁用 IME（幂等，ShowBegin 可能触发两次）。</summary>
		public static void EnableForShow()
		{
			_inShow = true;
			if (!_optionEnabled || _enabled) return;
			_enabled = true;
			DisableSelf();
		}

		/// <summary>放映结束：恢复本程序窗口原 IME 状态。</summary>
		public static void DisableAfterShow()
		{
			_inShow = false;
			if (!_enabled) return;
			RestoreSelf();
			_enabled = false;
		}

		/// <summary>进入需输入文本的场景（保存框等）：临时恢复 IME；支持嵌套。</summary>
		public static void EnterTyping()
		{
			if (!_enabled) return;
			_typingDepth++;
			if (_typingDepth == 1)
			{
				RestoreSelf();
			}
		}

		/// <summary>离开输入文本场景：重新禁用 IME；与 EnterTyping 配对使用。</summary>
		public static void LeaveTyping()
		{
			if (!_enabled || _typingDepth <= 0) return;
			_typingDepth--;
			if (_typingDepth == 0)
			{
				DisableSelf();
			}
		}
	}
}
