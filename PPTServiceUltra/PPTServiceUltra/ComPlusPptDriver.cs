using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	/// <summary>
	/// COM 增强通道：分别尝试 WPS（KWpp.Application / Wpp.Application）和
	/// Office（PowerPoint.Application）的自动化对象，直接读取放映状态和页码。
	/// 与窗口态不同：窗口是否存在不是放映真相源，Application/Presentation 属性才是。
	/// </summary>
	internal sealed class ComPlusPptDriver : IPptDriver
	{
		private const int PollIntervalMs = 200;

		private static readonly string[] ApplicationProgIds =
		{
			"KWpp.Application", "Wpp.Application", "PowerPoint.Application"
		};

		// 注册表 COM 损坏时 ProgID 可能失效，但 CLSID 直连仍可能拿到已运行实例。
		private static readonly string[] KnownApplicationClsids =
		{
			"44720441-94BF-4940-926D-4F38FECF2A48", // KWpp.Application
			"44720441-94BF-4940-926D-4F38FECF2A47", // Wpp.Application
			"91493441-5A91-11CF-8700-00AA0060263B"  // PowerPoint.Application
		};


		private DispatcherTimer _pollTimer;
		private EventHandler _pollHandler;
		private object _app;
		private readonly List<object> _apps = new List<object>();
		private object _presentation;
		private object _slideShowWindow;
		private bool _started;
		private bool _isShowing;
		private int _slidesCount = 1;
		private int _currentPage = 1;
		private IntPtr _hwnd;
		private Color _pointerColor;
		private PpSlideShowPointerType _pointerType = PpSlideShowPointerType.ppSlideShowPointerArrow;

		public event EventHandler ShowBegin;
		public event EventHandler ShowEnd;
		public event EventHandler NextSlide;

		public bool IsShowing
		{
			get { return _isShowing; }
			set { _isShowing = value; }
		}

		public IntPtr SlideShowWindowIntPtr
		{
			get { return _hwnd; }
		}

		public int SlidesCount
		{
			get { return _slidesCount; }
		}

		public string PptFilePath
		{
			get { return GetStringProperty(_presentation, "FullName"); }
		}

		public List<Slide> Slides
		{
			get { return new List<Slide>(); }
		}

		public PpSlideShowRangeType ShowRangeType
		{
			get { return PpSlideShowRangeType.ppShowAll; }
		}

		public int StartingSlide
		{
			get { return 1; }
		}

		public int EndingSlide
		{
			get { return _slidesCount; }
		}

		public PpSlideShowType? PptShowType
		{
			get { return PpSlideShowType.ppShowTypeSpeaker; }
		}

		public int CurrentShowPosition
		{
			get { return _currentPage; }
		}

		public Color PointerColor
		{
			get { return _pointerColor; }
			set { _pointerColor = value; }
		}

		public PpSlideShowPointerType PointerType
		{
			get { return _pointerType; }
			set { _pointerType = value; }
		}

		public void Initialize()
		{
			if (_started)
			{
				return;
			}
			_started = true;
			_pollTimer = new DispatcherTimer();
			_pollTimer.Interval = TimeSpan.FromMilliseconds(PollIntervalMs);
			_pollHandler = delegate { PollOnce(); };
			_pollTimer.Tick += _pollHandler;
			_pollTimer.Start();
			PollOnce();
		}

		public void Stop()
		{
			if (!_started)
			{
				return;
			}
			_started = false;
			if (_pollTimer != null)
			{
				_pollTimer.Stop();
				if (_pollHandler != null)
				{
					_pollTimer.Tick -= _pollHandler;
					_pollHandler = null;
				}
				_pollTimer = null;
			}
			RaiseShowEndIfNeeded();
			ReleaseBinding();
		}

		private void PollOnce()
		{
			if (!_started)
			{
				return;
			}
			try
			{
				PollOnceCore();
			}
			catch (Exception ex)
			{
				// 轮询里的任何异常都不能打死定时器，否则整条通道再也不会更新状态。
				Log.WriteError("ComPlusPptDriver PollOnce failed: " + ex);
			}
		}

		private void PollOnceCore()
		{
			// 参照 Pinco：每次都重新取 Application，不长期持有缓存的 RCW。
			// 原因：本机 COM 损坏时，早先缓存的 RCW 会因共享身份计数被提前释放，
			// 后续再访问同一对象会报"COM 对象已分离"→ 放映窗口永远取不到、
			// 工具栏不显示。现取现用与 Pinco 行为一致，也不会被脏 RCW 拖累。
			_apps.Clear();
			BindApplications();

			// 参照 Pinco：Office 与 WPS 各自独立持有 dispatch，放映状态以
			// SlideShowWindows 为准。谁有放映窗口就用谁，避免绑错应用。
			object activeApp = null;
			object window = null;
			foreach (object candidate in _apps)
			{
				object candidateWindow = GetSlideShowWindow(candidate);
				if (candidateWindow != null)
				{
					activeApp = candidate;
					window = candidateWindow;
					break;
				}
			}
			if (activeApp == null || window == null)
			{
				// COM 拿不到放映窗口时（Pinco 同款兜底），用放映窗口检测兜住显示，
				// 页码仍是 1/1，但不会出现"COM增强通道完全没反应"的情况。
				// 标题判据本身按 ClassroomAnnotation 规则判定（多语言可用），
				// WPS 编辑窗口、Office 新建文件窗口、WPS logo 屏都不会被误判成放映。
				IntPtr fallbackHwnd = ProcessHelper.FindSlideShowWindow();
				if (fallbackHwnd == IntPtr.Zero)
				{
					RaiseShowEndIfNeeded();
					_slideShowWindow = null;
					return;
				}
				ProcessHelper.SetCurrentShowWindow(fallbackHwnd);
				if (!_isShowing)
				{
					_isShowing = true;
					_hwnd = fallbackHwnd;
					if (ShowBegin != null)
					{
						ShowBegin(this, EventArgs.Empty);
					}
				}
				return;
			}
			_app = activeApp;
			// 反射取到的 RCW 与 Application 的 RCW 共享身份，不能随手 Release，
			// 否则后续再取同一对象会报"COM 对象已分离"。这里只替换引用。
			_slideShowWindow = window;

			object presentation = GetProperty(window, "Presentation");
			if (presentation != null)
			{
				_presentation = presentation;
			}

			IntPtr hwnd = ToIntPtr(GetProperty(window, "HWND"));
			if (hwnd == IntPtr.Zero)
			{
				// 本机实测：Office 的 SlideShowWindow.HWND 属性返回 0，但放映窗口
				// 实际存在（类名 screenClass、标题「PowerPoint 幻灯片放映」）。
				// HWND 拿不到时用窗口检测兜底，并校验窗口所属软件与绑定的
				// Application 一致，避免装到另一个软件的窗口上。
				hwnd = ResolveShowWindowByDetection(activeApp);
			}
			if (hwnd != IntPtr.Zero)
			{
				_hwnd = hwnd;
				// 记录本场放映窗口：区分 Office / WPS 靠它的进程名。
				ProcessHelper.SetCurrentShowWindow(hwnd);
			}

			int total = GetSlidesCount(_presentation);
			if (total > 0)
			{
				_slidesCount = total;
			}
			int page = GetCurrentShowPosition(_slideShowWindow);
			if (page > 0)
			{
				if (_isShowing && page != _currentPage && NextSlide != null)
				{
					NextSlide(this, EventArgs.Empty);
				}
				_currentPage = page;
			}

			if (!_isShowing)
			{
				_currentPage = page > 0 ? page : 1;
				_isShowing = true;
				if (ShowBegin != null)
				{
					ShowBegin(this, EventArgs.Empty);
				}
			}
		}

		/// <summary>
		/// 参照 Pinco：逐个尝试 ProgID / CLSID 拿已运行的 Application，
		/// 全部保留而不是命中一个就停。
		/// </summary>
		private void BindApplications()
		{
			List<Guid> tried = new List<Guid>();
			foreach (string progId in ApplicationProgIds)
			{
				object app = null;
				try
				{
					app = Marshal.GetActiveObject(progId);
					AcceptApplication(app);
				}
				catch
				{
					SafeRelease(app);
				}

				Guid clsid;
				if (CLSIDFromProgID(progId, out clsid) == 0 && !tried.Contains(clsid))
				{
					tried.Add(clsid);
					app = GetActiveObjectByClsid(clsid);
					AcceptApplication(app);
				}
			}

			// ProgID 注册表损坏时仍可用固定 CLSID 直接找运行中的 Application。
			foreach (string text in KnownApplicationClsids)
			{
				Guid clsid;
				try
				{
					clsid = new Guid(text);
				}
				catch
				{
					continue;
				}
				if (tried.Contains(clsid))
				{
					continue;
				}
				tried.Add(clsid);
				object app = GetActiveObjectByClsid(clsid);
				AcceptApplication(app);
				// 参照 Pinco：只用 GetActiveObject 拿已运行的实例，
				// 从不 CoCreateInstance——凭空创建会拉起一个空的 WPS/PowerPoint 进程，
				// 既不解决本机 COM 事件不触发的问题，还会干扰进程判定。
			}
		}

		private void AcceptApplication(object app)
		{
			if (app == null)
			{
				return;
			}
			// 有效性校验：Path 为空说明这不是一个真正的演示程序对象。
			// 新版 WPS 同时注册了新旧两个 ProgID（KWPP.Application / WPP.Application，
			// 两者 LocalServer32 都指向同一个 wpp.exe），用旧 ProgID 绑出来的是
			// 不完整的壳：Path 空、Version 是假的 8.1、ActivePresentation 为空。
			// 这种壳会污染"谁在放映"的判断，必须丢弃。
			// 老版本 WPS 上 WPP.Application 绑出的是有真实 Path 的对象，仍可正常使用。
			string appPath = GetStringProperty(app, "Path");
			if (string.IsNullOrWhiteSpace(appPath))
			{
				Log.WriteDebug("ComPlus skipped application without path: name=" +
					GetStringProperty(app, "Name") + " version=" + GetStringProperty(app, "Version"));
				return;
			}
			// 参照 Pinco：Application 对象本身就要缓存下来，放映状态另外用
			// SlideShowWindows 判定。WPS 空壳对象里 ActivePresentation 可能为空，
			// 如果这里一并拒绝，就永远绑不上，表现为"COM增强通道完全没反应"。
			if (ContainsSameApp(app))
			{
				// 同一 COM 身份的 RCW 不能在这里 Release：会和缓存里的 RCW 共享计数，
				// 提前释放会导致后续访问报"COM 对象已分离"。直接丢弃即可。
				return;
			}
			_apps.Add(app);
			Log.WriteDebug("ComPlus bound application: " + GetStringProperty(app, "Name") +
				" path=" + appPath);

			object presentation = GetProperty(app, "ActivePresentation");
			if (presentation == null)
			{
				// WPS 空壳对象里 ActivePresentation 可能为空，但 SlideShowWindows 有计数时
				// 仍说明它在放映，取窗口里的 Presentation 顶上。
				object windows = GetProperty(app, "SlideShowWindows");
				int count = ToInt(GetProperty(windows, "Count"));
				if (count > 0)
				{
					object window = GetIndexedProperty(windows, "Item", 1);
					if (window != null)
					{
						presentation = GetProperty(window, "Presentation");
					}
				}
			}
			if (presentation != null)
			{
				_presentation = presentation;
			}
			ProcessHelper.UpdatePptVersionFromApplication(
				GetStringProperty(app, "Path"), GetStringProperty(app, "Version"));
		}

		private bool ContainsSameApp(object app)
		{
			foreach (object existing in _apps)
			{
				IntPtr left = IntPtr.Zero;
				IntPtr right = IntPtr.Zero;
				try
				{
					if (!Marshal.IsComObject(existing) || !Marshal.IsComObject(app))
					{
						continue;
					}
					left = Marshal.GetIUnknownForObject(existing);
					right = Marshal.GetIUnknownForObject(app);
					if (left == right)
					{
						return true;
					}
				}
				catch
				{
					// 比较失败按不同对象处理。
				}
				finally
				{
					if (left != IntPtr.Zero)
					{
						Marshal.Release(left);
					}
					if (right != IntPtr.Zero)
					{
						Marshal.Release(right);
					}
				}
			}
			return false;
		}

		private static object GetActiveObjectByClsid(Guid clsid)
		{
			try
			{
				object instance;
				// oleaut32 的导出名是 GetActiveObject；这里必须显式指定 EntryPoint，
				// 否则会按方法名去找入口点并抛 EntryPointNotFoundException。
				return GetActiveObjectByClsIdNative(ref clsid, IntPtr.Zero, out instance) == 0 ? instance : null;
			}
			catch
			{
				return null;
			}
		}

		[DllImport("ole32.dll", CharSet = CharSet.Unicode)]
		private static extern int CLSIDFromProgID(string progId, out Guid clsid);

		[DllImport("oleaut32.dll", EntryPoint = "GetActiveObject", PreserveSig = true)]
		private static extern int GetActiveObjectByClsIdNative(ref Guid clsid, IntPtr reserved,
			[MarshalAs(UnmanagedType.IUnknown)] out object instance);

		private object GetSlideShowWindow(object app)
		{
			object windows = GetProperty(app, "SlideShowWindows");
			int count = ToInt(GetProperty(windows, "Count"));
			if (count <= 0)
			{
				return null;
			}
			// 不释放中间 RCW：它们与 Application 的 RCW 共享 COM 身份，
			// 提前 Release 会出现"COM 对象已分离"。
			// 参照 Pinco 的 CheckOpenStatus：只认 SlideShowWindows.Count > 0，
			// 不再校验页码——本机 COM 损坏时 View/Presentation 都可能读不到，
			// 加了校验反而把真正的放映窗口判成无效，工具栏就不显示。
			return GetIndexedProperty(windows, "Item", 1);
		}

		private static int GetSlidesCount(object presentation)
		{
			object slides = GetProperty(presentation, "Slides");
			return ToInt(GetProperty(slides, "Count"));
		}

		private static int GetCurrentShowPosition(object window)
		{
			object view = GetProperty(window, "View");
			// 与 Pinco / ClassroomAnnotation 一致：优先 View.Slide.SlideIndex，
			// WPS 对 View.CurrentShowPosition 的支持并不稳定。
			object slide = GetProperty(view, "Slide");
			int page = ToInt(GetProperty(slide, "SlideIndex"));
			if (page == 0)
			{
				page = ToInt(GetProperty(view, "CurrentShowPosition"));
			}
			if (page == 0)
			{
				page = ToInt(GetProperty(window, "CurrentShowPosition"));
			}
			return page;
		}

		private void RaiseShowEndIfNeeded()
		{
			if (!_isShowing)
			{
				return;
			}
			_isShowing = false;
			_hwnd = IntPtr.Zero;
			ProcessHelper.ClearCurrentShowProcessPath();
			if (ShowEnd != null)
			{
				ShowEnd(this, EventArgs.Empty);
			}
		}

		public void NextPage()
		{
			InvokeView("Next");
		}

		public void PreviousPage()
		{
			InvokeView("Previous");
		}

		public void Exit()
		{
			InvokeView("Exit");
		}

		public void GotoSlide(int index)
		{
			object view = GetProperty(_slideShowWindow, "View");
			InvokeMember(view, "GotoSlide", new object[] { index, 0 });
		}

		/// <summary>
		/// COM 拿不到放映窗口句柄时，用窗口检测兜底找出放映窗口。
		/// 本机实测 Office 的 SlideShowWindow.HWND 返回 0，但窗口实际存在
		/// （类名 screenClass、标题「PowerPoint 幻灯片放映 - 文件名」）。
		/// 找到的窗口要按进程名校验归属，避免 Office/WPS 同开时装到另一个软件的窗口上。
		/// </summary>
		private static IntPtr ResolveShowWindowByDetection(object app)
		{
			IntPtr hwnd = ProcessHelper.FindSlideShowWindow();
			if (hwnd == IntPtr.Zero)
			{
				return IntPtr.Zero;
			}
			string appPath = GetStringProperty(app, "Path");
			if (string.IsNullOrWhiteSpace(appPath))
			{
				return hwnd;
			}
			string windowProcessName = ProcessHelper.GetProcessNameByWindow(hwnd);
			if (string.IsNullOrWhiteSpace(windowProcessName))
			{
				return hwnd;
			}
			// Application.Path 可能是目录（Office 是 …\Office16，WPS 是 …\office6），
			// 也可能是 exe 路径，所以按整串路径判断产品归属，不取文件名。
			string lowerPath = appPath.ToLowerInvariant();
			bool appIsOffice = lowerPath.Contains("powerpoint") || lowerPath.Contains("microsoft office");
			bool appIsWps = lowerPath.Contains("wpp") || lowerPath.Contains("wps") ||
				lowerPath.Contains("kingsoft");
			// 进程名一致（同为 Office 或同为 WPS）才认为是本场的放映窗口。
			bool sameProduct = appIsOffice == ProcessHelper.IsOfficeProcessName(windowProcessName);
			if (appIsWps && ProcessHelper.IsWpsProcessName(windowProcessName))
			{
				sameProduct = true;
			}
			if (!appIsOffice && !appIsWps)
			{
				// 判断不出归属时不做校验，直接采用检测到的窗口。
				return hwnd;
			}
			if (!sameProduct)
			{
				return IntPtr.Zero;
			}
			return hwnd;
		}

		private void InvokeView(string method)
		{
			object view = GetProperty(_slideShowWindow, "View");
			if (view != null && InvokeMember(view, method, null))
			{
				return;
			}
			InvokeMember(_slideShowWindow, method, null);
		}

		public void SetPointerColor(int color)
		{
		}

		public void UpdatePointerColor()
		{
		}

		public void ResetPointerColor()
		{
		}

		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			_hwnd = hwnd;
		}

		public bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			return false;
		}

		private void ReleaseBinding()
		{
			// 参照 Pinco：不释放这些反射取出的 RCW。
			// _slideShowWindow / _presentation / _apps 里的对象都是通过
			// Application 反射取出的，与 Application 的 RCW 共享 COM 身份计数。
			// 提前 Release 会让后续再取同一对象报"COM 对象已分离"，
			// 表现为放映窗口取不到、工具栏不显示。只清引用，由 GC 回收。
			_slideShowWindow = null;
			_presentation = null;
			_apps.Clear();
			_app = null;
		}

		private static object GetProperty(object target, string name)
		{
			if (target == null)
			{
				return null;
			}
			try
			{
				return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);
			}
			catch
			{
				return null;
			}
		}

		private static object GetIndexedProperty(object target, string name, int index)
		{
			if (target == null)
			{
				return null;
			}
			try
			{
				return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target,
					new object[] { index });
			}
			catch
			{
				return null;
			}
		}

		private static bool InvokeMember(object target, string name, object[] args)
		{
			if (target == null)
			{
				return false;
			}
			try
			{
				target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static string GetStringProperty(object target, string name)
		{
			object value = GetProperty(target, name);
			return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
		}

		private static int ToInt(object value)
		{
			if (value == null)
			{
				return 0;
			}
			try
			{
				return Convert.ToInt32(value, CultureInfo.InvariantCulture);
			}
			catch
			{
				return 0;
			}
		}

		private static IntPtr ToIntPtr(object value)
		{
			int raw = ToInt(value);
			return raw == 0 ? IntPtr.Zero : new IntPtr(raw);
		}

		private static void SafeRelease(object value)
		{
			try
			{
				if (value != null && Marshal.IsComObject(value))
				{
					Marshal.ReleaseComObject(value);
				}
			}
			catch
			{
				// 释放失败不影响下一次绑定。
			}
		}
	}
}
