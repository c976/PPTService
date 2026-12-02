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

		private const uint ClsctxLocalServer = 4;
		private static readonly Guid IidUnknown = new Guid("00000000-0000-0000-C000-000000000046");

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

		private DateTime _lastBindTime = DateTime.MinValue;

		/// <summary>
		/// 已经绑到对象、但一段时间内看不到任何放映窗口时重新绑定：
		/// 处理「先 Office 后 WPS」这类应用切换场景。
		/// </summary>
		private bool ShouldRebind()
		{
			if (_apps.Count == 0)
			{
				return false;
			}
			if ((DateTime.Now - _lastBindTime).TotalSeconds < 3.0)
			{
				return false;
			}
			foreach (object candidate in _apps)
			{
				// 这里只判断有没有放映窗口，不释放返回对象（RCW 可能被后续逻辑复用）。
				if (GetSlideShowWindow(candidate) != null)
				{
					return false;
				}
			}
			return ProcessHelper.HasPowerPointProcess() || ProcessHelper.HasWppProcess();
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
			if (_apps.Count == 0 || ShouldRebind())
			{
				// 重新绑定只追加新对象，不释放旧 RCW（同一 COM 身份共享计数，
				// 提前 Release 会导致后续访问报"COM 对象已分离"）。
				BindApplications();
				_lastBindTime = DateTime.Now;
			}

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
		/// 参照 Pinco：Office 与 WPS 各自绑定一个 Application 缓存，
		/// 逐个尝试 ProgID / CLSID / CoCreateInstance，全部保留而不是命中一个就停。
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

				// Pinco 同款兜底：不把 LocalServer32 读取当作 CoCreateInstance 前置条件。
				// 只在对应软件的进程确实在跑时才创建，避免凭空拉起 PowerPoint / WPS。
				if (IsSoftwareRunning(clsid))
				{
					app = CreateInstanceByClsid(clsid);
					AcceptApplication(app);
				}
			}
		}

		private static bool IsSoftwareRunning(Guid clsid)
		{
			string text = clsid.ToString("B");
			if (text.Equals("{91493441-5A91-11CF-8700-00AA0060263B}", StringComparison.OrdinalIgnoreCase))
			{
				return ProcessHelper.HasPowerPointProcess();
			}
			return ProcessHelper.HasWppProcess();
		}

		private void AcceptApplication(object app)
		{
			if (app == null)
			{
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
				" path=" + GetStringProperty(app, "Path"));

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

		[DllImport("ole32.dll", PreserveSig = true)]
		private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
			ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);

		private static object CreateInstanceByClsid(Guid clsid)
		{
			object instance;
			Guid iid = IidUnknown;
			return CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxLocalServer, ref iid, out instance) == 0
				? instance : null;
		}

		private static string ReadLocalServer32(Guid clsid)
		{
			string suffix = @"CLSID\" + clsid.ToString("B") + @"\LocalServer32";
			try
			{
				using (RegistryKey key = Registry.ClassesRoot.OpenSubKey(suffix))
				{
					if (key != null)
					{
						return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
					}
				}
			}
			catch
			{
				// 继续查 32/64 位视图。
			}
			foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
			{
				try
				{
					using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
					{
						using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\Classes\" + suffix))
						{
							if (key != null)
							{
								return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
							}
						}
						using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\" + suffix))
						{
							if (key != null)
							{
								return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
							}
						}
						using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\WOW6432Node\" + suffix))
						{
							if (key != null)
							{
								return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
							}
						}
					}
				}
				catch
				{
					// 另一个视图继续尝试。
				}
			}
			return string.Empty;
		}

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
			object window = GetIndexedProperty(windows, "Item", 1);
			if (window == null)
			{
				return null;
			}
			// SlideShowWindows 在放映结束后可能仍残留窗口对象，
			// 此时读不到页码，会被误判成"正在放映"。
			// 但也不能只靠页码判断——WPS 的 View.CurrentShowPosition 可能为 0，
			// 所以页码与 Presentation 任一有效即认为确实是放映窗口。
			object view = GetProperty(window, "View");
			object presentation = GetProperty(window, "Presentation");
			if (presentation == null)
			{
				return null;
			}
			int position = 0;
			if (view != null)
			{
				position = ToInt(GetProperty(view, "CurrentShowPosition"));
				if (position <= 0)
				{
					object slide = GetProperty(view, "Slide");
					position = ToInt(GetProperty(slide, "SlideIndex"));
				}
			}
			if (position <= 0)
			{
				// 放映窗口既没有有效页码也没有 Presentation：不是真正的放映。
				return null;
			}
			return window;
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
			if (_slideShowWindow != null)
			{
				SafeRelease(_slideShowWindow);
				_slideShowWindow = null;
			}
			if (_presentation != null)
			{
				SafeRelease(_presentation);
				_presentation = null;
			}
			foreach (object app in _apps)
			{
				SafeRelease(app);
			}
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
